using RenzoBackend.Data;
using RenzoBackend.Extensions;
using RenzoBackend.Models;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Bridge;
using RenzoBackend.Services.Downloads;
using RenzoBackend.Services.Helpers;
using RenzoBackend.Services.Images;
using RenzoBackend.Services.Jobs;
using RenzoBackend.Services.Jobs.Models;
using RenzoBackend.Services.Opds;
using RenzoBackend.Services.Settings;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Mihon.ExtensionsBridge.Models.Abstractions;
using Mihon.ExtensionsBridge.Models.Extensions;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using ExtensionChapter = Mihon.ExtensionsBridge.Models.Extensions.Chapter;
using ExtensionManga = Mihon.ExtensionsBridge.Models.Extensions.Manga;

namespace RenzoBackend.Services.Series
{
    /// <summary>
    /// Service responsible for series command operations (Create, Update, Delete)
    /// </summary>
    public class SeriesCommandService
    {
    /// <summary>How long a catalogue refresh pages before it saves; half the 20-minute job deadline.</summary>
    internal static readonly TimeSpan PagingBudget = TimeSpan.FromMinutes(10);

        private readonly AppDbContext _db;
        private readonly SettingsService _settings;
        private readonly UserContentPreferencesService _contentPrefs;
        private readonly ArchiveHelperService _archiveHelper;        private readonly SeriesProviderService _providerService;

        private readonly ILogger<SeriesCommandService> _logger;
        private readonly DownloadCommandService _downloadCommand;
        private readonly MihonBridgeService _mihon;
        private readonly ThumbCacheService _cache;
        private readonly JobManagementService _jobManagement;
        private readonly CadenceCalculationService _cadenceService;
        private readonly SeriesStateService _stateService;
        private readonly HashCacheService _hashCache;
        private readonly LockedChapterSupplementService _lockedSupplement;
        private readonly IServiceScopeFactory _scopeFactory;

        private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _memoryCache;
        private readonly SourceHealthService _health;

        public SeriesCommandService(AppDbContext db, SettingsService settings, ArchiveHelperService archiveHelper,
            SeriesProviderService providerService, ILogger<SeriesCommandService> logger,
            DownloadCommandService downloadCommand, MihonBridgeService mihon, ThumbCacheService cache,
            JobManagementService jobManagement,
            CadenceCalculationService cadenceService,
            SeriesStateService stateService,
            HashCacheService hashCache,
            LockedChapterSupplementService lockedSupplement,
            IServiceScopeFactory scopeFactory,
            Microsoft.Extensions.Caching.Memory.IMemoryCache memoryCache,
            UserContentPreferencesService contentPrefs,
            SourceHealthService health)
        {
            _health = health;
            _scopeFactory = scopeFactory;
            _db = db;
            _settings = settings;
            _contentPrefs = contentPrefs;
            _archiveHelper = archiveHelper;
            _providerService = providerService;
            _logger = logger;
            _downloadCommand = downloadCommand;
            _mihon = mihon;
            _cache = cache;
            _jobManagement = jobManagement;
            _cadenceService = cadenceService;
            _stateService = stateService;
            _hashCache = hashCache;
            _lockedSupplement = lockedSupplement;
            _memoryCache = memoryCache;
          }

        // "Download all" button intent: while set, the GetChapters job for this
        // series queues EVERY missing chapter, ignoring the continue-after cutoff
        // and the global DownloadAllChapters setting. Kept long enough to cover
        // queue latency for all of the series' provider jobs.
        private static string DownloadAllFlagKey(Guid seriesId) => $"dlall:{seriesId}";

        /// <summary>
        /// Adds a new series to the database
        /// </summary>
        /// <param name="ProviderSeriesDetails">Full series information to add</param>
        /// <param name="token">Cancellation token</param>
        /// <returns>The ID of the created series</returns>
        public async Task<Guid> AddSeriesAsync(AugmentedResponseDto ProviderSeriesDetails, Guid ownerId, CancellationToken token = default)
        {
            SettingsDto settings = await _settings.GetSettingsAsync(token).ConfigureAwait(false);
            if (ProviderSeriesDetails == null || ProviderSeriesDetails.Series.Count == 0)
            {
                throw new ArgumentException("No series provided to add");
            }
            ValidateAddPaths(ProviderSeriesDetails);
            SanitizeAddThumbnails(ProviderSeriesDetails);

            string? ownerUsername = ownerId == Guid.Empty
                ? null
                : await _db.Users.Where(u => u.Id == ownerId).Select(u => u.Username).FirstOrDefaultAsync(token).ConfigureAwait(false);

            using var transaction = await _db.Database.BeginTransactionAsync(token);
            try
            {
                var paths = await _db.GetPathsAsync(token).ConfigureAwait(false);
                string? existingThumb = null;
                List<SeriesProviderEntity> existingProviders = [];
                Models.Database.SeriesEntity? dbSeries = null;
                bool isNewSeries;

                if (ProviderSeriesDetails.ExistingSeriesId.HasValue)
                {
                    dbSeries = await _db.Series.FirstAsync(s => s.Id == ProviderSeriesDetails.ExistingSeriesId, token)
                        .ConfigureAwait(false);
                    if (!SeriesQueryService.CanAccessSeries(dbSeries.OwnerId, ownerId, false))
                        throw new UnauthorizedAccessException("This series belongs to another user's library.");
                    ProviderSeriesDetails.StorageFolderPath = dbSeries.StoragePath;
                    isNewSeries = false;
                }
                else
                {
                    dbSeries = await FindExistingSeriesAsync(ProviderSeriesDetails, settings, paths, ownerId, ownerUsername, token);
                    isNewSeries = dbSeries == null;
                    if (dbSeries != null)
                    {
                        existingThumb = dbSeries.ThumbnailUrl;
                        // The caller asked to ADD and is instead about to have an
                        // existing record rewritten. That is the step that turns a
                        // bad title match into data loss — foreign sources written
                        // onto a real series, with nothing created and no error —
                        // so it is never allowed to pass silently.
                        _logger.LogWarning(
                            "Add series resolved to an EXISTING series '{Existing}' ({Id}); its sources will be updated rather than a new series created. Incoming: {Incoming}.",
                            dbSeries.Title, dbSeries.Id,
                            string.Join(", ", ProviderSeriesDetails.Series.Select(s => s.Title).Distinct()));
                        // Report the outcome back through the fields that already
                        // carry this meaning, so the caller can tell the user their
                        // "add" was actually a merge instead of finding out from
                        // the database later.
                        ProviderSeriesDetails.ExistingSeries = true;
                        ProviderSeriesDetails.ExistingSeriesId = dbSeries.Id;
                    }
                }

                // Checked again on the FINAL path: the owner prefix, the case fix-up
                // and the title-derived fallback all run after the input check.
                if (dbSeries == null && !IsSafeSeriesStoragePath(settings, ProviderSeriesDetails.StorageFolderPath))
                    throw new ArgumentException("The storage folder must be inside the library.");
                // Containment alone is not ownership: a NEW series pointed at another
                // user's folder (a legacy case-only username twin, or a name with "/")
                // would pass every path check and then read or "delete downloads" on
                // that user's real files under its own row.
                if (dbSeries == null && await FolderBelongsToAnotherUserAsync(_db, ProviderSeriesDetails.StorageFolderPath, ownerId, token).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("That folder belongs to another user's library.");
                // Rows are not the whole library: folders nobody has a row for (an
                // old "Manga/" tree, a username twin of one) would pass the check
                // above. A NEW series whose folder already holds files written before
                // the caller's account existed is not the caller's.
                if (dbSeries == null && await FolderPredatesOwnerAsync(_db, settings, ProviderSeriesDetails.StorageFolderPath, ownerId, token).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("That folder already holds files that aren't from your library.");

                if (dbSeries != null)
                {
                    existingProviders = await _db.SeriesProviders.Where(a => a.SeriesId == dbSeries.Id)
                        .ToListAsync(token).ConfigureAwait(false);
                }

                existingProviders = await ProcessSeriesProvidersAsync(ProviderSeriesDetails, existingProviders, token).ConfigureAwait(false);

                // The status source is single-select and must resolve to exactly one
                // provider. Honor an explicit designation from the add UI; otherwise
                // fall back to the permanent (storage) source, then cover, then any —
                // so a newly added series always has a definite status authority.
                NormalizeStatusSource(existingProviders);

                // Seed source priority from the ADDING USER's configured default
                // (Sources page → "Default priority order" — per-user, see
                // UserPriorityPrefsExtensions) on a brand-new series only — an
                // empty default means the feature isn't set up for this user, so
                // this is a no-op and priorities fall back to whatever
                // ProcessSeriesProvidersAsync / the storage-first backfill assigned.
                if (isNewSeries && ownerId != Guid.Empty)
                {
                    UserEntity? owner = await _db.Users.FirstOrDefaultAsync(u => u.Id == ownerId, token).ConfigureAwait(false);
                    string[] defaultOrder = owner?.GetDefaultSourcePriorityOrder() ?? [];
                    if (defaultOrder.Length > 0)
                        ApplyDefaultPriorityOrder(existingProviders, defaultOrder);
                }

                dbSeries = await ConsolidateDBSeriesFromProvidersAsync(dbSeries, existingProviders,
                    ProviderSeriesDetails.StorageFolderPath, ProviderSeriesDetails.DisableJobs, ProviderSeriesDetails.StartChapter, token).ConfigureAwait(false);

                if (isNewSeries)
                    dbSeries.OwnerId = ownerId;

                existingProviders.ForEach(a => a.SeriesId = dbSeries.Id);
                existingProviders.CalculateContinueAfterChapter(ProviderSeriesDetails.StartChapter);
                
                // Populate Pages and PageCount for all chapters from physical archive files
                string? seriesBasePath = settings.ResolveSeriesAbsolutePath(dbSeries.StoragePath);
                if (seriesBasePath != null)
                {
                    foreach (var provider in existingProviders)
                        provider.PopulateChapterPageCounts(seriesBasePath);
                }
                
                await _providerService.CheckIfTheStorageFlagsChangedTheInLibraryStatusOfLastSeriesAsync(
                    existingProviders, [], token).ConfigureAwait(false);
                
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                await transaction.CommitAsync(token).ConfigureAwait(false);
                
                await _providerService.RescheduleIfNeededAsync(existingProviders, true, dbSeries.PauseDownloads, token)
                    .ConfigureAwait(false);
                
                await _stateService.SyncToRenzoJsonAsync(dbSeries.Id, token).ConfigureAwait(false);
                
                if (existingThumb != dbSeries.ThumbnailUrl)
                {
                    await _archiveHelper.WriteComicThumbnailAsync(dbSeries, token).ConfigureAwait(false);
                }

                // Auto-categorize newly added series in the background (MangaDex
                // country-of-origin lookup + relocate if confidently a different
                // bucket). Fire-and-forget with its own scope so it never blocks or
                // fails the add; existing series are handled by the full sweep.
                if (isNewSeries)
                {
                    Guid newId = dbSeries.Id;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var scope = _scopeFactory.CreateScope();
                            var maint = scope.ServiceProvider.GetRequiredService<CategoryMaintenanceService>();
                            await maint.RecategorizeOneAsync(newId, dryRun: false, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex) { _logger.LogDebug(ex, "Auto-categorize of new series {Id} failed", newId); }
                    });
                }
                else
                {
                    // A source was (re)added to an EXISTING series. If its chapter
                    // list came in with the add and it outranks the source holding
                    // the downloaded files, queue replacements now (no-ops unless
                    // the priority-upgrade setting is on). A source whose chapters
                    // aren't known yet is covered instead by the newly-gained path
                    // in its first scan, which RescheduleIfNeededAsync above
                    // already queued with runNow. Implicit, so it follows the
                    // server's "Auto-download new chapters" switch.
                    if ((await _settings.GetSettingsAsync(token).ConfigureAwait(false)).AutoDownloadNewChapters)
                        await QueuePriorityUpgradesAsync(dbSeries.Id, token).ConfigureAwait(false);
                }

                return dbSeries.Id;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in AddSeries: {Message}", ex.Message);
                throw;
            }
        }

        /// <summary>
        /// Updates an existing series
        /// </summary>
        /// <param name="series">Series information to update</param>
        /// <param name="token">Cancellation token</param>
        /// <returns>Updated series extended information</returns>
        public async Task<SeriesExtendedDto> UpdateSeriesAsync(SeriesExtendedDto series, CancellationToken token = default)
        {
            if (series == null || series.Id == Guid.Empty)
            {
                throw new ArgumentException("Invalid series data provided for update");
            }

            Models.Database.SeriesEntity? dbSeries = await _db.Series.Include(s => s.Sources)
                .FirstOrDefaultAsync(s => s.Id == series.Id, token).ConfigureAwait(false);
            if (dbSeries == null)
            {
                throw new KeyNotFoundException($"Series with ID {series.Id} not found");
            }

            SettingsDto settings = await _settings.GetSettingsAsync(token).ConfigureAwait(false);
            string existingThumb = dbSeries.ThumbnailUrl;

            // Update provider settings
            bool priorityChanged = UpdateProviderSettings(series, dbSeries);

            List<string> deletedSources = await _providerService.DeleteSourcesIfNeededAsync(series, dbSeries, token)
                .ConfigureAwait(false);
            
            dbSeries = await ConsolidateDBSeriesFromProvidersAsync(dbSeries, dbSeries.Sources.ToList(),
                dbSeries.StoragePath, dbSeries.PauseDownloads, series.StartFromChapter, token);
            
            dbSeries.Sources.CalculateContinueAfterChapter(series.StartFromChapter);
            bool wasPaused = dbSeries.PauseDownloads;
            dbSeries.PauseDownloads = series.PausedDownloads;
            dbSeries.Nsfw = series.Nsfw;
            dbSeries.HideDecimalChapters = series.HideDecimalChapters;
            dbSeries.PrioritizeFreeChapters = series.PrioritizeFreeChapters;
            
            // When series gets paused, clear any queued waiting downloads so they're recalculated on resume
            if (series.PausedDownloads && !wasPaused)
            {
                await _jobManagement.ClearWaitingDownloadsForSeriesAsync(series.Id, token)
                    .ConfigureAwait(false);
            }
            
            _db.Series.Update(dbSeries);
            
            await _providerService.CheckIfTheStorageFlagsChangedTheInLibraryStatusOfLastSeriesAsync(
                dbSeries.Sources, deletedSources, token).ConfigureAwait(false);
            
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            
            await _providerService.RescheduleIfNeededAsync(dbSeries.Sources, true, series.PausedDownloads, token)
                .ConfigureAwait(false);
            
            await _stateService.SyncToRenzoJsonAsync(dbSeries.Id, token).ConfigureAwait(false);

            if (existingThumb != dbSeries.ThumbnailUrl)
            {
                await _archiveHelper.WriteComicThumbnailAsync(dbSeries, token).ConfigureAwait(false);
            }

            // A reorder means some downloaded chapters may now be held by a source
            // the user ranked below another that also has them — queue replacements
            // from the better source (no-ops unless the priority-upgrade setting is on).
            // Implicit, so it follows the "Auto-download new chapters" switch.
            if (priorityChanged && settings.AutoDownloadNewChapters)
                await QueuePriorityUpgradesAsync(dbSeries.Id, token).ConfigureAwait(false);

            return dbSeries.ToSeriesExtendedInfo(settings);
        }

        /// <summary>
        /// Deletes a series from the database
        /// </summary>
        /// <param name="id">Series ID to delete</param>
        /// <param name="alsoPhysical">Whether to also delete physical files</param>
        /// <param name="token">Cancellation token</param>
        public async Task DeleteSeriesAsync(Guid id, bool alsoPhysical, CancellationToken token = default)
        {
            SettingsDto settings = await _settings.GetSettingsAsync(token).ConfigureAwait(false);
            if (id == Guid.Empty)
            {
                throw new ArgumentException("Invalid Series Guid provided for delete");
            }

            Models.Database.SeriesEntity? dbSeries = await _db.Series.Include(s => s.Sources)
                .FirstOrDefaultAsync(s => s.Id == id, token).ConfigureAwait(false);
            if (dbSeries == null)
            {
                throw new KeyNotFoundException($"Series with ID {id} not found");
            }

            List<string> deletedSeries = dbSeries.Sources
                .Select(a => a.MihonId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList();
            
            if (alsoPhysical)
                dbSeries.DeletePhysicalSeries(settings, _logger);
            
            foreach (SeriesProviderEntity p in dbSeries.Sources)
            {
                await _providerService.RescheduleIfNeededAsync([p], false, true, token).ConfigureAwait(false);
            }

            _db.Series.Remove(dbSeries);
            
            await _providerService.CheckIfTheStorageFlagsChangedTheInLibraryStatusOfLastSeriesAsync(
                [], deletedSeries, token).ConfigureAwait(false);
            
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
        }

        


        /// <summary>
        /// Updates a source with latest series information (moved from SeriesUpdateService)
        /// </summary>
        /// <summary>
        /// The newest chapter in a source's chapter list.
        ///
        /// This used to be <c>OrderByDescending(a =&gt; a.Index).First()</c>, which
        /// assumes Index rises with the chapter number. That only holds for
        /// sources whose list arrives oldest-first. Plenty return it newest-first
        /// — EZmanga and Manga Ball among them — and there the HIGHEST Index is
        /// the OLDEST chapter, so a 67-chapter series recorded "Chapter 1" as its
        /// latest and Browse showed that as the series' chapter number.
        ///
        /// ParsedNumber is the actual chapter number, so it does not care which
        /// way round the source hands the list over. DateUpload breaks ties
        /// between chapters sharing a number (re-releases, split uploads).
        /// </summary>
        private static ParsedChapter? LatestChapterOf(IEnumerable<ParsedChapter> chapters) =>
            chapters
                .OrderByDescending(a => a.ParsedNumber)
                .ThenByDescending(a => a.DateUpload)
                .FirstOrDefault();

        public async Task<JobResult> UpdateSourceAsync(string mihonProviderId, CancellationToken token)
        {
            try
            {
                // AsNoTracking: this snapshot is read-only (it is only ever
                // compared against — see the TryGetValue reads below) but it loads
                // EVERY cached row for the provider and materializes each one's
                // deserialized chapter list. Tracked, EF's ChangeTracker pins all
                // of that for the lifetime of the job's scope, which is a large
                // part of why the catalogue sweep grew the heap by gigabytes.
                // Also pick the latest chapter by ParsedNumber rather than Index:
                // Index is the source's own list position, and sources that return
                // newest-first make the highest Index the OLDEST chapter (same bug
                // fixed in the write path — see LatestChapterOf).
                //
                // Looked up per PAGE, for the 20-50 series that page lists, not
                // preloaded for the whole provider: MangaFire alone caches ~78,000
                // rows per language with up to 137 MB of chapter JSON, and every
                // 30-minute run deserialized all of it to consult a handful. That
                // load is what froze the job dispatcher for minutes at a time.
                Dictionary<string, (DateTime, Manga?, ParsedChapter?)> latestDates = new();
                ConcurrentDictionary<string, ComboSeries> newChaps = [];
                int page = 1;
                bool upToDate = false;
                bool neverDone = !await _db.LatestSeries.AsNoTracking()
                    .AnyAsync(a => a.MihonProviderId == mihonProviderId, token).ConfigureAwait(false);
                ISourceInterop src;
                try
                {
                    src = await _mihon.SourceFromProviderIdAsync(mihonProviderId, token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Unable to get Latest Series from {mihonProviderId}", mihonProviderId);
                    return JobResult.Failed;
                }
                string provider = src.Name + " (" + src.Language + ")";
                // Sources without a "latest updates" listing fall back to the
                // popular listing so their catalog still reaches Browse.
                bool useLatest = src.SupportsLatest;
                // First run for a source: walk a few pages so a freshly added
                // source doesn't sit nearly empty until the next scheduled runs.
                const int FirstRunPages = 3;
                bool hasNext = true;
                // Stop paging with time left to save. The job is cancelled at
                // MaxJobDuration (20 min) and saves only after the loop, so a
                // source that fell behind used to be cut off with nothing stored
                // and start again at page 1 every run, forever (Manga Ball,
                // AllManga, Lunar Manga: ~600 starts, 0 completes in 14 days;
                // review finding 90). Saving what was walked lets the next run
                // meet it and stop.
                DateTime stopPagingAt = DateTime.UtcNow + PagingBudget;
                _logger.LogInformation("Updating {listing} Series from Provider {provider}...", useLatest ? "Latest" : "Popular", provider);
                do
                {
                    MangaList? res;
                    res = await _mihon.MihonErrorWrapperAsync(
                        () => useLatest ? src.GetLatestAsync(page, token) : src.GetPopularAsync(page, token),
                        "Unable to get Latest Series from {provider}", provider).ConfigureAwait(false);
                    if (res==null)
                        return JobResult.Failed;
                    hasNext = res.HasNextPage;

                    List<string> unseen = res.Mangas
                        .Select(m => mihonProviderId + "|" + m.Url)
                        .Where(id => !latestDates.ContainsKey(id))
                        .Distinct()
                        .ToList();
                    if (unseen.Count > 0)
                    {
                        List<LatestSerieEntity> known = await _db.LatestSeries.AsNoTracking()
                            .Where(a => unseen.Contains(a.MihonId))
                            .ToListAsync(token).ConfigureAwait(false);
                        foreach (LatestSerieEntity a in known)
                            latestDates[a.MihonId] = (a.FetchDate, a.ToManga(), LatestChapterOf(a.Chapters));
                    }

                    SettingsDto s = await _settings.GetSettingsAsync(token).ConfigureAwait(false);
                    await Parallel.ForEachAsync(res.Mangas, new ParallelOptions
                    {
                        CancellationToken = token,
                        MaxDegreeOfParallelism = s.NumberOfSimultaneousDownloadsPerProvider
                    },
                        async (ss, b) =>
                        {
                            if (upToDate)
                                return;
                            ComboSeries s = new ComboSeries();
                            string mihonId = mihonProviderId + "|" + ss.Url;
                            s.MihonId= mihonId;
                            if (!latestDates.TryGetValue(mihonId, out (DateTime, Manga?, ParsedChapter?) value) ||
                                (value.Item1.AddDays(7) < DateTime.UtcNow))
                            {
                                s.Series = await _mihon.MihonErrorWrapperAsync(
                                    () => src.GetDetailsAsync(ss, token),
                                    "Unable to get Series {Title} from {provider}", ss.Title, provider).ConfigureAwait(false);
                                if (s.Series == null)
                                    return;
                                newChaps[mihonId] = s;
                            }

                            List<ParsedChapter>? chaps = await _mihon.MihonErrorWrapperAsync(
                                () => src.GetChaptersAsync(ss, token),
                                "Unable to get Series {Title} Chapters from {provider}", ss.Title, provider).ConfigureAwait(false);
                            if (chaps == null)
                            {
                                newChaps.Remove(mihonId, out _);
                                return;
                            }

                            s.Chapters = chaps;
                            ParsedChapter? latest_online = LatestChapterOf(chaps);
                            if (latest_online != null && latestDates.TryGetValue(mihonId, out (DateTime, Manga?, ParsedChapter?) value2) && value2.Item2 != null && value2.Item3!=null)
                            {
                                // Compare by chapter number for the same reason:
                                // "we already know something at least this new" is a
                                // statement about the chapter, not its position in
                                // whatever order the source happened to return.
                                if ((latestDates[mihonId].Item3!.ParsedNumber >= latest_online.ParsedNumber) &&
                                    (latestDates[mihonId].Item3!.DateUpload >= latest_online.DateUpload))
                                {
                                    upToDate = true;
                                }
                            }
                        }).ConfigureAwait(false);
                    if (upToDate)
                        break;
                    page++;
                    // Established latest-capable sources page until they hit known
                    // territory; popular-fallback sources take one page per run;
                    // a source's very first run walks up to FirstRunPages pages.
                } while (!upToDate && hasNext && (neverDone ? page <= FirstRunPages : useLatest) && DateTime.UtcNow < stopPagingAt);
                if (!upToDate && hasNext && DateTime.UtcNow >= stopPagingAt)
                    _logger.LogInformation("Latest Series from {provider}: stopped after {Pages} page(s) to save within the job deadline.", provider, page - 1);

                List<string> ids = newChaps.Keys.ToList();
                List<LatestSerieEntity> toUpdate = await _db.LatestSeries.Where(a => ids.Contains(a.MihonId)).ToListAsync(token).ConfigureAwait(false);
                List<(LatestSerieEntity, SeriesProviderEntity)> toCheck = [];

                foreach (ComboSeries c in newChaps.Values)
                {
                    LatestSerieEntity? s = toUpdate.FirstOrDefault(a => a.MihonId == c.MihonId);
                    if (s == null)
                    {
                        s = new LatestSerieEntity();
                        s.MihonId = c.MihonId;
                        s.MihonProviderId = mihonProviderId;
                        _db.LatestSeries.Add(s);
                    }
                    if (c.Series != null)
                    {
                        await s.PopulateSeriesAsync(src, c.Series, _cache).ConfigureAwait(false);
                    }
                    s.Chapters = c.Chapters;
                    ParsedChapter? latest_online = LatestChapterOf(s.Chapters);
                    DateTime latestUTC = latest_online?.DateUpload.DateTime ?? DateTime.MinValue;

                    if (latestUTC > DateTime.UtcNow || latestUTC.AddMonths(1) < DateTime.UtcNow)
                    {
                        latestUTC = DateTime.UtcNow;
                    }
                    s.FetchDate = latestUTC;
                    s.LatestChapter = latest_online?.ParsedNumber ?? -1.0m;
                    s.ChapterCount = s.Chapters.Count;
                    s.LatestChapterTitle = latest_online?.Name ?? "";
                    SeriesProviderEntity? serie = await _db.SeriesProviders
                        .Where(a => a.MihonId == s.MihonId).AsNoTracking()
                        .FirstOrDefaultAsync(token).ConfigureAwait(false);
                    s.InLibrary = InLibraryStatus.NotInLibrary;
                    if (serie != null)
                    {
                        s.SeriesId = serie.SeriesId;
                        if (serie.IsDisabled || serie.IsUninstalled)
                            s.InLibrary = InLibraryStatus.InLibraryButDisabled;
                        else
                        {
                            toCheck.Add((s, serie));
                            s.InLibrary = InLibraryStatus.InLibrary;
                        }
                    }
                }
                await _db.SaveChangesAsync(token).ConfigureAwait(false);

                // "Download all chapters" is the OWNER's preference now, so it is
                // read per series rather than once for the whole sweep. Memoized
                // per owner: this loop can cover thousands of series and they
                // mostly share a handful of owners.
                Dictionary<Guid, bool> downloadAllByOwner = [];
                // Server-wide "Auto-download new chapters" (off on metered links):
                // the chapter lists above still update, nothing is queued.
                bool autoDownload = (await _settings.GetSettingsAsync(token).ConfigureAwait(false)).AutoDownloadNewChapters;
                foreach (var u in toCheck)
                {
                    Models.Database.SeriesEntity series = await _db.Series.Include(a => a.Sources)
                        .Where(a => a.Id == u.Item2.SeriesId).AsNoTracking().FirstAsync(token).ConfigureAwait(false);
                    if (!series.PauseDownloads && autoDownload)
                    {
                        if (!downloadAllByOwner.TryGetValue(series.OwnerId, out bool downloadAllLatest))
                        {
                            downloadAllLatest = (await _contentPrefs.ForUserAsync(series.OwnerId, token).ConfigureAwait(false))
                                .DownloadAllChapters;
                            downloadAllByOwner[series.OwnerId] = downloadAllLatest;
                        }
                        List<ChapterDownload> chaps = series.GenerateDownloadsFromChapterData(u.Item2, u.Item1.Chapters, downloadAllLatest, steppedDown: _health.IsSteppedDown);
                        if (chaps.Count > 0)
                        {
                            await _downloadCommand.QueueChapterDownloadsAsync(u.Item2, chaps, token).ConfigureAwait(false);
                        }
                    }
                }
                _logger.LogInformation("Latest Series update from Provider {provider} complete.", provider);

                return JobResult.Success;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error Updating Source : {Message}", e.Message);
                return JobResult.Failed;
            }
        }


        /// <summary>
        /// Downloads/updates a specific series provider (moved from SeriesUpdateService)
        /// </summary>
        public async Task<JobResult> GetChaptersAsync(Guid seriesProvider, CancellationToken token = default)
        {
            // Load TRACKING entities (no AsNoTracking) so we can save error/refresh data
            SeriesProviderEntity? serie = await _db.SeriesProviders.FirstOrDefaultAsync(s => s.Id == seriesProvider, token).ConfigureAwait(false);
            if (serie == null)
            {
                _logger.LogWarning("Series Provider {SeriesProvider} no longer exists", seriesProvider);
                return JobResult.Delete;
            }
            if (serie.IsDisabled || serie.IsUninstalled)
            {
                _logger.LogWarning("Series Provider {SeriesProvider} is disabled or uninstalled", seriesProvider);
                return JobResult.Failed;
            }
            if (string.IsNullOrEmpty(serie.MihonProviderId))
            {
                _logger.LogWarning("Series Provider {SeriesProvider} has no longer valid Mihon Id; deleting job", seriesProvider);
                return JobResult.Delete;
            }

            Models.Database.SeriesEntity? series = await _db.Series.Include(a => a.Sources)
                .FirstOrDefaultAsync(s => s.Id == serie.SeriesId, token).ConfigureAwait(false);
            if (series == null)
            {
                _logger.LogWarning("Series {SeriesId} for Provider {SeriesProvider} not found", serie.SeriesId, seriesProvider);
                return JobResult.Delete;
            }

            ISourceInterop src;
            try
            {
                src = await _mihon.SourceFromProviderIdAsync(serie.MihonProviderId!, series.OwnerId, token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to get Chapter from {mihonProviderId}", serie.MihonProviderId);
                // Track the error on the provider
                serie.LastErrorDate = DateTime.UtcNow;
                serie.ConsecutiveErrorCount++;
                _db.Touch(serie, a => a.LastErrorDate);
                _db.Touch(serie, a => a.ConsecutiveErrorCount);
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                return JobResult.Failed;
            }
            
            string provider = src.Name + " (" + src.Language + ")";
            _logger.LogInformation("Getting chapters from Series {series} Provider {provider}", serie.Title, provider);
            List<ParsedChapter>? chapterData;
            try
            {
                chapterData = await _mihon.MihonErrorWrapperAsync(
                    () => src.GetChaptersAsync(serie.ToManga()!, token),
                    "Unable to get Chapters from {series} from {provider}", serie.Title, provider).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Track the error on the provider
                serie.LastErrorDate = DateTime.UtcNow;
                serie.ConsecutiveErrorCount++;
                _db.Touch(serie, a => a.LastErrorDate);
                _db.Touch(serie, a => a.ConsecutiveErrorCount);
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                return JobResult.Failed;
            }

            // The site answered with a chapter list: it is up, whatever its
            // downloads are doing. Health never calls such a source "not working".
            if (chapterData is { Count: > 0 })
                _health.NoteAlive(serie.Provider);

            if (chapterData == null || chapterData.Count == 0)
            {
                _logger.LogWarning("Series {series} from Provider {provider} has no chapters.", serie.Title, provider);
                // If chapters returned empty, it might still be a valid state but we shouldn't flag as error
                // Only track as error if it was a connection/parsing failure, not empty results
                return JobResult.Failed;
            }

            // Success — reset error tracking
            serie.ConsecutiveErrorCount = 0;
            serie.LastSuccessfulFetchDate = DateTime.UtcNow;
            _db.Touch(serie, a => a.ConsecutiveErrorCount);
            _db.Touch(serie, a => a.LastSuccessfulFetchDate);

            // Refresh series metadata (status, description, etc.) from the extension
            try
            {
                var extensionManga = await _mihon.MihonErrorWrapperAsync(
                    () => src.GetDetailsAsync(serie.ToManga()!, token),
                    "Unable to get Details from {series} from {provider}", serie.Title, provider).ConfigureAwait(false);

                if (extensionManga != null)
                {
                    SeriesStatus newStatus = (SeriesStatus)(int)extensionManga.Status;
                    bool statusChanged = newStatus != serie.LastKnownStatus;

                    // Only the designated status authority drives the SERIES-level
                    // status, so one source flipping to "completed" (or a scanlator
                    // marking "cancelled") doesn't overwrite it. Authority order:
                    // the explicit status source, else the permanent (storage)
                    // source, else — if nothing is designated — any source.
                    bool anyStatusSource = series.Sources.Any(a => a.IsStatus);
                    bool anyPermanent = series.Sources.Any(a => a.IsStorage);
                    bool isStatusAuthority = serie.IsStatus
                        || (!anyStatusSource && serie.IsStorage)
                        || (!anyStatusSource && !anyPermanent);

                    // Update the series-level metadata
                    // One source names the series, as one sets its status: the title
                    // source (the best placed when several are marked), else the
                    // storage source, else the best placed one. Every source's scan
                    // used to rename it, so the library title drifted to whichever
                    // source scanned last (63 series on 2026-11-04), and a source
                    // added by migration under another name renamed the series to it.
                    SeriesProviderEntity? titleAuthority =
                        series.Sources.Where(a => a.IsTitle && !a.IsDisabled && !a.IsUninstalled).OrderBy(a => a.Priority).FirstOrDefault()
                        ?? series.Sources.Where(a => a.IsStorage && !a.IsUninstalled).OrderBy(a => a.Priority).FirstOrDefault()
                        ?? series.Sources.Where(a => !a.IsDisabled && !a.IsUninstalled).OrderBy(a => a.Priority).FirstOrDefault();
                    if (!string.IsNullOrEmpty(extensionManga.Title) && (titleAuthority == null || titleAuthority.Id == serie.Id))
                        series.Title = extensionManga.Title;
                    if (!string.IsNullOrEmpty(extensionManga.Artist))
                        series.Artist = extensionManga.Artist;
                    if (!string.IsNullOrEmpty(extensionManga.Author))
                        series.Author = extensionManga.Author;
                    if (!string.IsNullOrEmpty(extensionManga.Description))
                        series.Description = extensionManga.Description;
                    if (!string.IsNullOrEmpty(extensionManga.Genre))
                        series.Genre = extensionManga.Genre.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    if (isStatusAuthority)
                        series.Status = newStatus;

                    // Some sources sign their cover links with an expiry (Philia).
                    // A link stored at add time that never got its image cached is
                    // dead weight; take the source's current one. A cached cover is
                    // left alone, so its key (and every client's cache) holds.
                    string? newThumb = extensionManga.ThumbnailUrl;
                    if (!string.IsNullOrWhiteSpace(newThumb) && newThumb != serie.ThumbnailUrl
                        && (string.IsNullOrEmpty(serie.ThumbnailUrl) || !await _cache.IsCachedAsync(serie.ThumbnailUrl, token).ConfigureAwait(false)))
                    {
                        string? old = serie.ThumbnailUrl;
                        await _cache.AddUrlAsync(newThumb, serie.MihonProviderId, token).ConfigureAwait(false);
                        serie.ThumbnailUrl = newThumb;
                        _db.Touch(serie, a => a.ThumbnailUrl);
                        if (string.IsNullOrEmpty(series.ThumbnailUrl) || series.ThumbnailUrl == old)
                            series.ThumbnailUrl = newThumb;
                    }

                    // Update provider-level metadata
                    serie.Status = newStatus;
                    serie.LastKnownStatus = newStatus;
                    serie.LastSeriesInfoRefreshDate = DateTime.UtcNow;
                    _db.Touch(serie, a => a.Status);
                    _db.Touch(serie, a => a.LastKnownStatus);
                    _db.Touch(serie, a => a.LastSeriesInfoRefreshDate);

                    // If the series was completed/cancelled/hiatus, clear any active health alert
                    if (newStatus == SeriesStatus.COMPLETED ||
                        newStatus == SeriesStatus.CANCELLED ||
                        newStatus == SeriesStatus.ON_HIATUS ||
                        newStatus == SeriesStatus.PUBLISHING_FINISHED)
                    {
                        var existingAlert = await _db.HealthStatuses
                            .FirstOrDefaultAsync(h => h.TargetType == HealthStatusTargetType.Series
                                && h.TargetId == series.Id && h.IsActive, token).ConfigureAwait(false);
                        if (existingAlert != null)
                        {
                            existingAlert.IsActive = false;
                            existingAlert.ResolvedAt = DateTime.UtcNow;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Metadata refresh is best-effort; don't fail the entire chapter fetch
                _logger.LogWarning(ex, "Failed to refresh metadata for {series} from {provider}", serie.Title, provider);
            }

            // Update LastChapterDate on the series entity
            if (chapterData.Count > 0)
            {
                DateTime? latestChapterDate = chapterData
                    .Where(c => c.DateUpload != default)
                    .Max(c => c.DateUpload.DateTime);

                if (latestChapterDate.HasValue)
                {
                    if (series.LastChapterDate == null || latestChapterDate > series.LastChapterDate)
                    {
                        series.LastChapterDate = latestChapterDate;
                    }
                }
            }

            // Chapters whose DB row is created by THIS scan (see the merge below).
            // Only these can trigger a priority-upgrade re-download, which is what
            // makes the upgrade fire exactly once per (source, chapter): on every
            // later refresh the row already exists, so it can't retrigger.
            List<ParsedChapter> newlyGained = [];

            // Merge discovered chapters into the DB AT SCAN TIME. Previously a
            // chapter only entered the DB when its download completed, so anything
            // that didn't download (locked/paid early-access, paused series, failed
            // fetches) was invisible — chapter counts never refreshed and locked
            // chapters couldn't show their lock. Now every scan makes discoveries
            // visible immediately (as "missing" until downloaded), with the found
            // time stamped for the Updates feed.
            {
                // Same scanlator scoping the download path uses.
                IEnumerable<ParsedChapter> pool = chapterData;
                chapterData.ForEach(a => { if (string.IsNullOrEmpty(a.Scanlator)) a.Scanlator = serie.Provider; });
                if (serie.Scanlator == serie.Provider || string.IsNullOrEmpty(serie.Scanlator))
                    pool = pool.Where(a => string.IsNullOrEmpty(a.Scanlator) || a.Scanlator == serie.Provider);
                else
                    pool = pool.Where(a => a.Scanlator == serie.Scanlator);

                bool established = serie.Chapters.Count > 0;
                DateTime foundNow = DateTime.UtcNow;
                bool chaptersChanged = false;
                foreach (ParsedChapter pc in pool)
                {
                    Models.Chapter? existing = serie.Chapters.FirstOrDefault(a => a.Number == pc.ParsedNumber);
                    if (existing == null)
                    {
                        Models.Chapter nc = pc.ToChapter();
                        nc.DateFetched = established
                            ? foundNow
                            : (RenzoBackend.Extensions.ModelExtensions.HasRealUploadDate(nc.ProviderUploadDate) ? nc.ProviderUploadDate : null);
                        nc.ShouldDownload = serie.ContinueAfterChapter < nc.Number || serie.ContinueAfterChapter == null;
                        serie.Chapters.Add(nc);
                        newlyGained.Add(pc);
                        chaptersChanged = true;
                    }
                    else if (string.IsNullOrEmpty(existing.Url) && !string.IsNullOrEmpty(pc.RealUrl))
                    {
                        existing.Url = pc.RealUrl; // backfill the purchase/source link
                        chaptersChanged = true;
                    }
                }
                // Supplement with coin-gated chapters the extension can't see, for
                // EVERY source: it used to need a saved site login, so a paid site
                // the owner hadn't signed in to (Sana Scans) never showed its paid
                // chapters at all. The service remembers each host's platform, so a
                // site without one costs a probe a day. Without a login a paid
                // chapter only shows as locked: allowLocked below still keeps it
                // out of the queue. With a login, "none" is re-checked every scan.
                bool hasSiteLogin = await OwnerHasSiteLoginAsync(series.OwnerId, serie.Provider, token).ConfigureAwait(false);
                {
                    // Any chapter-looking URL will do — the supplement service
                    // fingerprints the platform itself and safely returns nothing
                    // for a shape it doesn't handle. Requiring the WordPress
                    // "{slug}-chapter-N" form here meant sites that put the
                    // chapter in its own path segment ("/series/{slug}/chapter-N",
                    // e.g. Magus Manga) never even reached the supplement, so
                    // their paid chapters silently never appeared.
                    string? sampleUrl = serie.Chapters
                        .Select(c => c.Url)
                        .FirstOrDefault(u => !string.IsNullOrEmpty(u) && u!.Contains("chapter", StringComparison.OrdinalIgnoreCase));
                    if (sampleUrl != null)
                    {
                        // Platforms that report lock state as data (rather than as a
                        // marker in the title) can be re-read authoritatively on every
                        // scan. That matters because these sites publish a chapter paid
                        // and flip it free once the next one lands: discovering it once
                        // isn't enough, its state has to be refreshed or it stays
                        // "locked" forever and is never downloaded.
                        List<LockedChapterSupplementService.ChapterState> states = await _lockedSupplement
                            .FetchChapterStatesAsync(sampleUrl, hasSiteLogin, token).ConfigureAwait(false);
                        if (states.Count > 0)
                        {
                            foreach (LockedChapterSupplementService.ChapterState st in states)
                            {
                                Models.Chapter? existing = serie.Chapters.FirstOrDefault(c => c.Number == st.Number);
                                if (existing == null)
                                {
                                    serie.Chapters.Add(new Models.Chapter
                                    {
                                        Number = st.Number,
                                        Name = st.Name,
                                        Url = st.Url,
                                        ProviderUploadDate = st.Uploaded,
                                        DateFetched = DateTime.UtcNow,
                                        IsLocked = st.IsLocked,
                                        // A chapter that is already free is a normal new
                                        // chapter and should download like any other,
                                        // within the series' download cutoff.
                                        ShouldDownload = !st.IsLocked && AfterCutoff(serie, st.Number),
                                        IsDeleted = false,
                                    });
                                    chaptersChanged = true;
                                }
                                else
                                {
                                    bool changed = false;
                                    // Only ever UNLOCK here. These APIs are read without
                                    // the owner's session, so a chapter they bought still
                                    // reads "paid", and copying that back re-locked every
                                    // purchase the reader had just unlocked (Vortex ch 48,
                                    // EZmanga). Sites don't re-lock a chapter, so an
                                    // unlocked one stays unlocked.
                                    if (existing.IsLocked && !st.IsLocked)
                                    {
                                        existing.IsLocked = false;
                                        // Going free ends the paywall backoff: the
                                        // chapter should queue on this scan, not wait
                                        // out the remainder of an interval that exists
                                        // only to pace retries against a paywall.
                                        existing.LockedCheckedAt = null;
                                        changed = true;
                                        // New to this source as far as downloads go: it may
                                        // now replace a copy taken from a lower source.
                                        if (pool.FirstOrDefault(p => p.ParsedNumber == st.Number) is { } freed
                                            && !newlyGained.Contains(freed))
                                            newlyGained.Add(freed);
                                    }
                                    // The title captured at discovery keeps whatever lock
                                    // marker the source used ("🔒 Chapter 35") even after
                                    // the chapter goes free. That marker is not cosmetic:
                                    // both the download filter and the UI's lock badge read
                                    // the NAME, so a stale one keeps a long-since-free
                                    // chapter looking and behaving as paid forever. Note
                                    // this is checked independently of IsLocked — the two
                                    // drift apart precisely in this case.
                                    if (!st.IsLocked &&
                                        RenzoBackend.Extensions.ModelExtensions.IsLockedChapterName(existing.Name))
                                    {
                                        existing.Name = st.Name;
                                        changed = true;
                                    }
                                    if (!st.IsLocked && string.IsNullOrEmpty(existing.Filename) && !existing.ShouldDownload
                                        && AfterCutoff(serie, st.Number))
                                    {
                                        existing.ShouldDownload = true;
                                        changed = true;
                                    }
                                    if (changed)
                                        chaptersChanged = true;
                                }
                            }
                        }
                        else
                        {
                            var existingNums = serie.Chapters.Where(c => c.Number != null).Select(c => c.Number!.Value).ToList();
                            List<Models.Chapter> locked = await _lockedSupplement
                                .FetchLockedChaptersAsync(sampleUrl, existingNums, hasSiteLogin, token).ConfigureAwait(false);
                            foreach (Models.Chapter lc in locked)
                            {
                                serie.Chapters.Add(lc);
                                chaptersChanged = true;
                            }
                        }
                    }
                }

                if (chaptersChanged)
                {
                    serie.ChapterCount = serie.Chapters.Count;
                    _db.Touch(serie, a => a.Chapters);
                }
            }

            // The chapter list is one JSON column written whole, and this copy was
            // read before the source calls above. Saving it as is erased whatever a
            // download, a step-down, a paywall hit or a give-up wrote meanwhile (a
            // file name, a lock, a give-up stamp). So, under the series lock the
            // download path takes, merge: what this scan changed is the scan's,
            // everything else comes from the stored row as it is now.
            _db.ChangeTracker.DetectChanges();
            if (_db.Entry(serie).Property(a => a.Chapters).IsModified)
            {
                List<Models.Chapter> original = _db.Entry(serie).Property(a => a.Chapters).OriginalValue ?? [];
                using (await DownloadCommandService.SeriesLock.LockAsync(serie.SeriesId.ToString(), token).ConfigureAwait(false))
                {
                    List<Models.Chapter>? stored = await _db.SeriesProviders.AsNoTracking()
                        .Where(a => a.Id == serie.Id).Select(a => a.Chapters)
                        .FirstOrDefaultAsync(token).ConfigureAwait(false);
                    if (stored != null)
                    {
                        serie.Chapters = MergeScan(serie.Chapters, original, stored);
                        serie.ChapterCount = serie.Chapters.Count;
                        _db.Touch(serie, a => a.Chapters);
                    }
                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
                }
            }
            else
                await _db.SaveChangesAsync(token).ConfigureAwait(false);

            // Recalculate release cadence after fetching new chapters
            await _cadenceService.RecalculateCadenceAsync(series.Id, token).ConfigureAwait(false);

            // Sync renzo.json after metadata refresh (series.Title, Artist, etc. may have changed)
            await _stateService.SyncToRenzoJsonAsync(series.Id, token).ConfigureAwait(false);

            // Respect the series-level pause as the source of truth for downloads.
            // Metadata above is always refreshed (status drives alerts), but no chapters are
            // queued while paused. Pause is normally enforced by disabling the recurring job,
            // however some paths re-run this job with the job enabled (e.g. extension
            // (re)install/update reschedules providers with forceDisable=false), which would
            // otherwise bypass the pause flag — guarding here closes every such path.
            if (series.PauseDownloads)
            {
                _logger.LogInformation("Series {series} is paused; metadata refreshed but skipping chapter downloads", serie.Title);
                return JobResult.Success;
            }

            // The series OWNER's preference — this runs as a background job with
            // no requesting user, and OwnerHasSiteLoginAsync below already asks
            // the same question of the same person.
            bool downloadAll = (await _contentPrefs.ForUserAsync(series.OwnerId, token).ConfigureAwait(false)).DownloadAllChapters
                || _memoryCache.TryGetValue(DownloadAllFlagKey(series.Id), out _);
            bool allowLocked = await OwnerHasSiteLoginAsync(series.OwnerId, serie.Provider, token).ConfigureAwait(false);
            // Every source's chapter list as it is NOW, not as loaded before the
            // source calls: a chapter that finished downloading or was given up
            // on meanwhile must not be queued again. Everything is saved by here,
            // so the reload loses nothing of this scan's.
            foreach (SeriesProviderEntity p in series.Sources)
                await _db.Entry(p).ReloadAsync(token).ConfigureAwait(false);
            List<ChapterDownload> chaps = series.GenerateDownloadsFromChapterData(serie, chapterData, downloadAll, allowLocked, _health.IsSteppedDown);

            // Priority upgrades (per-user, off until the owner sets it up): this
            // source just gained chapters that are already downloaded from a
            // lower-priority source — queue a replacement download from this
            // better source, bypassing the "already downloaded" filter above. The
            // old file is deliberately left in place: when the new download
            // completes, the post-download dedup (gated on the same
            // setting) keeps the highest-priority copy and deletes the rest, so
            // the chapter never has a readable gap while the replacement waits.
            bool redownloadEnabled = await UserPriorityPrefsExtensions.RedownloadFromTopSourceAsync(_db, _settings, series.OwnerId, token).ConfigureAwait(false);
            bool replacePermanent = redownloadEnabled
                && await UserPriorityPrefsExtensions.ReplacePermanentCopiesAsync(_db, _settings, series.OwnerId, token).ConfigureAwait(false);
            // Queued even from a source that has just failed: the download job
            // keeps an upgrade waiting on it until its re-check (it is not handed
            // on, since another source has the chapter already), and nothing
            // would ever queue these chapters again once this scan has passed.
            if (redownloadEnabled && newlyGained.Count > 0)
            {
                HashSet<decimal> alreadyQueued = chaps.Select(c => c.Chapter.ParsedNumber).ToHashSet();
                List<ParsedChapter> upgrades = [];
                foreach (ParsedChapter pc in newlyGained)
                {
                    if (alreadyQueued.Contains(pc.ParsedNumber))
                        continue;
                    // Same locked-chapter rule as the bulk path — without a site
                    // login the download would only fail and burn a queue slot.
                    if (!allowLocked && (RenzoBackend.Extensions.ModelExtensions.IsLockedChapterName(pc.ParsedName)
                        || RenzoBackend.Extensions.ModelExtensions.IsLockedChapterName(pc.Name)))
                        continue;
                    // Best (lowest-value) Priority among sources holding this chapter's file.
                    int? holderPriority = series.Sources
                        .Where(sp => sp.Id != serie.Id && !sp.IsUninstalled)
                        .Where(sp => sp.Chapters.Any(c => c.Number == pc.ParsedNumber && !c.IsDeleted && !string.IsNullOrEmpty(c.Filename)))
                        .Select(sp => (int?)sp.Priority)
                        .Min();
                    if (holderPriority == null || holderPriority.Value <= serie.Priority)
                        continue; // not downloaded anywhere, or an equal/better copy already exists
                    // A permanent source's copy is not replaced by a temporary one
                    // unless the server and the owner both allow it (see QueuePriorityUpgradesAsync).
                    if (!replacePermanent && !serie.IsStorage && series.Sources.Any(sp => sp.IsStorage && !sp.IsUninstalled
                            && sp.Chapters.Any(c => c.Number == pc.ParsedNumber && !c.IsDeleted && !string.IsNullOrEmpty(c.Filename))))
                        continue;
                    upgrades.Add(pc);
                }
                if (upgrades.Count > 0)
                {
                    chaps.AddRange(series.ToDownloads(serie, upgrades, series.StoragePath));
                    _logger.LogInformation("Priority upgrade: queuing {Count} chapter(s) of '{Series}' for re-download from higher-priority source {Provider}.",
                        upgrades.Count, series.Title, serie.Provider);
                }
            }

            // Respect the series pause flag — don't queue downloads when paused —
            // and the server-wide "Auto-download new chapters" switch, which also
            // covers the priority-upgrade re-downloads gathered above.
            bool autoDownload = (await _settings.GetSettingsAsync(token).ConfigureAwait(false)).AutoDownloadNewChapters;
            if (!series.PauseDownloads && autoDownload)
            {
                return await _downloadCommand.QueueChapterDownloadsAsync(serie, chaps, token).ConfigureAwait(false);
            }
            if (!autoDownload && chaps.Count > 0)
            {
                _logger.LogInformation("Auto-download is off: not queuing {Count} chapter(s) of '{Series}' from {Provider}.",
                    chaps.Count, series.Title, serie.Provider);
            }

            return JobResult.Success;
        }

        /// <summary>
        /// Triggers an immediate refresh for a single series: re-fetches metadata (status, title,
        /// cover, description, etc.) and checks for new chapters by enqueuing the GetChapters job
        /// for each active provider. Honors the series pause flag (paused series refresh metadata
        /// but do not download — enforced inside <see cref="GetChaptersAsync"/>).
        /// </summary>
        /// <param name="seriesId">The series to refresh.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The number of providers queued for refresh.</returns>
        public async Task<int> RefreshSeriesMetadataAsync(Guid seriesId, CancellationToken token = default)
            => await RefreshSeriesMetadataAsync(seriesId, null, token).ConfigureAwait(false);

        /// <summary>
        /// Same as <see cref="RefreshSeriesMetadataAsync(Guid, CancellationToken)"/> but,
        /// when <paramref name="onlyIfOlderThan"/> is given, providers fetched more
        /// recently than that are skipped. Used by the open-a-series auto-refresh so
        /// clicking around the library doesn't hammer sources.
        /// </summary>
        public async Task<int> RefreshSeriesMetadataAsync(Guid seriesId, TimeSpan? onlyIfOlderThan, CancellationToken token = default)
        {
            List<SeriesProviderEntity> providers = await _db.SeriesProviders
                .Where(p => p.SeriesId == seriesId && !p.IsUnknown && !p.IsLocal
                    && !p.IsDisabled && !p.IsUninstalled)
                .ToListAsync(token).ConfigureAwait(false);

            DateTime? staleBefore = onlyIfOlderThan == null ? null : DateTime.UtcNow - onlyIfOlderThan.Value;
            int queued = 0;
            foreach (SeriesProviderEntity p in providers)
            {
                if (string.IsNullOrEmpty(p.MihonProviderId))
                    continue;
                if (staleBefore != null && p.LastSuccessfulFetchDate != null && p.LastSuccessfulFetchDate > staleBefore)
                    continue; // fresh enough — don't re-hit the source
                await _jobManagement.EnqueueJobAsync(JobType.GetChapters, p.Id, Priority.High,
                    key: p.Id.ToString(), token: token).ConfigureAwait(false);
                queued++;
            }

            if (queued > 0)
                _logger.LogInformation("Queued metadata refresh for {count} provider(s) of series {seriesId}",
                    queued, seriesId);
            return queued;
        }

        /// <summary>
        /// Prunes stale "missing" chapter entries left behind by a source the user
        /// has since disabled or uninstalled for this series — chapters that source
        /// still lists but never downloaded (no Filename), which otherwise linger
        /// in the merged chapter list forever since a disabled source is never
        /// touched again by <see cref="RefreshSeriesMetadataAsync"/>. Only called
        /// from the explicit "Scan for new chapters" action — not the passive
        /// open-a-series auto-refresh — so this cleanup only happens when the user
        /// deliberately asks for it.
        ///
        /// A chapter that's actually downloaded is left alone even on a disabled
        /// source: disabling a source going forward doesn't mean discarding what
        /// you already have from it. An already-removed source doesn't need this —
        /// <see cref="Providers.SeriesProviderService.DeleteSourcesIfNeededAsync"/>
        /// either drops the whole provider row (nothing downloaded) or migrates its
        /// downloaded chapters to "Unknown" (something downloaded), so there's
        /// nothing stale left behind by a real removal.
        /// </summary>
        /// <param name="seriesId">The series to prune.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Number of chapter entries pruned.</returns>
        public async Task<int> CleanupDisabledSourceChaptersAsync(Guid seriesId, CancellationToken token = default)
        {
            // Same series lock and fresh read as every other writer of the chapter lists.
            using var held = await DownloadCommandService.SeriesLock.LockAsync(seriesId.ToString(), token).ConfigureAwait(false);
            Models.Database.SeriesEntity? series = await _db.Series.Include(s => s.Sources)
                .FirstOrDefaultAsync(s => s.Id == seriesId, token).ConfigureAwait(false);
            if (series == null)
                return 0;
            foreach (SeriesProviderEntity sp in series.Sources)
                await _db.Entry(sp).ReloadAsync(token).ConfigureAwait(false);

            // Only what another, active source lists too. A chapter that a disabled
            // or uninstalled source is the ONLY one to list stays: the chapter list
            // keeps a number until every source supplying it is removed from the
            // series (ModelExtensions.ListedChapterGroups), and a site that went
            // down or moved is exactly what gets switched off. Pruned rows are
            // removed outright; a deleted flag no longer takes anything off the list.
            HashSet<decimal> elsewhere = series.Sources
                .Where(p => !p.IsDisabled && !p.IsUninstalled)
                .SelectMany(p => p.Chapters)
                .Where(c => c.Number != null)
                .Select(c => c.Number!.Value)
                .ToHashSet();

            int pruned = 0;
            foreach (SeriesProviderEntity p in series.Sources.Where(p => p.IsDisabled || p.IsUninstalled))
            {
                int removed = p.Chapters.RemoveAll(c => string.IsNullOrEmpty(c.Filename)
                    && c.Number != null && elsewhere.Contains(c.Number.Value));
                if (removed > 0)
                {
                    pruned += removed;
                    _db.Touch(p, a => a.Chapters);
                }
            }

            if (pruned > 0)
            {
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                await _stateService.SyncToRenzoJsonAsync(series.Id, token).ConfigureAwait(false);
                _logger.LogInformation("Pruned {Count} chapter entry(ies) from disabled/uninstalled source(s) of series {Series} that another source lists too.",
                    pruned, series.Title);
            }
            return pruned;
        }

        /// <summary>
        /// Library-wide new-chapter scan: enqueues the GetChapters job for every
        /// active provider of every series. Backs the "Update now" button and the
        /// rolling scan; per-provider dedup in the queue means overlapping scans
        /// don't double-fetch.
        /// </summary>
        public async Task<JobResult> ScanAllSeriesAsync(CancellationToken token = default)
        {
            // Ids only: this loaded every source with its whole chapter list,
            // tracked, to read the id off each one.
            List<Guid> providers = await _db.SeriesProviders
                .Where(p => !p.IsUnknown && !p.IsLocal && !p.IsDisabled && !p.IsUninstalled
                    && p.MihonProviderId != null && p.MihonProviderId != "")
                .Select(p => p.Id)
                .ToListAsync(token).ConfigureAwait(false);

            int queued = 0;
            foreach (Guid id in providers)
            {
                token.ThrowIfCancellationRequested();
                await _jobManagement.EnqueueJobAsync(JobType.GetChapters, id, Priority.Normal,
                    key: id.ToString(), token: token).ConfigureAwait(false);
                queued++;
            }
            _logger.LogInformation("Library scan queued a chapter check for {count} provider(s).", queued);
            return JobResult.Success;
        }

        /// <summary>
        /// Queues a download of every not-yet-downloaded chapter for the series by enqueuing a
        /// chapter fetch+download for each active provider. The download job only queues chapters
        /// that are missing from disk, so already-downloaded chapters are left untouched. Honors the
        /// series pause flag.
        /// </summary>
        /// <param name="seriesId">The series to fill in.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Number of providers queued, or -1 if the series is paused, -2 if it doesn't exist.</returns>
        public async Task<int> QueueDownloadAllAsync(Guid seriesId, CancellationToken token = default)
        {
            Models.Database.SeriesEntity? series = await _db.Series
                .Include(s => s.Sources)
                .FirstOrDefaultAsync(s => s.Id == seriesId, token).ConfigureAwait(false);
            if (series == null)
                return -2;
            if (series.PauseDownloads)
                return -1;

            // Mark the intent so any (re)fetch this triggers also queues every
            // missing chapter, not just those past the continue-after cutoff,
            // regardless of the global DownloadAllChapters setting.
            _memoryCache.Set(DownloadAllFlagKey(seriesId), true, TimeSpan.FromHours(1));

            // Queue every chapter the DB ALREADY knows is missing, directly and
            // immediately — don't wait on a fresh source fetch. Previously this only
            // triggered a metadata refresh, so a chapter that's missing on disk but
            // no longer in what the source currently returns (older chapters routinely
            // drop off a source's listing), or whose provider's GetChapters job was
            // deduped by an in-flight library scan, would never get queued and the
            // button appeared to do nothing. GenerateDownloadsFromChapterData applies
            // the same exists/scanlator/locked filters as the fetch path, and
            // QueueChapterDownloadsAsync dedups by chapter, so this is safe to run
            // alongside the refresh below.
            int queuedDownloads = 0;
            foreach (SeriesProviderEntity p in series.Sources.Where(p =>
                         !p.IsUnknown && !p.IsLocal && !p.IsDisabled && !p.IsUninstalled
                         && !string.IsNullOrEmpty(p.MihonProviderId)))
            {
                List<ParsedChapter> known = p.Chapters
                    .Where(c => c.Number != null)
                    .Select(c => ChapterToParsedChapter(c, p))
                    .ToList();
                if (known.Count == 0)
                    continue;
                bool allowLocked = await OwnerHasSiteLoginAsync(series.OwnerId, p.Provider, token).ConfigureAwait(false);
                List<ChapterDownload> chaps = series.GenerateDownloadsFromChapterData(p, known, downloadAll: true, allowLocked: allowLocked, steppedDown: _health.IsSteppedDown,
                    ignoreGiveUp: true);
                if (chaps.Count > 0)
                {
                    await _downloadCommand.QueueChapterDownloadsAsync(p, chaps, token).ConfigureAwait(false);
                    queuedDownloads += chaps.Count;
                }
            }

            // Also refresh metadata so brand-new chapters the DB doesn't know yet get
            // discovered and queued (the flag above makes that fetch download-all too).
            int refreshed = await RefreshSeriesMetadataAsync(seriesId, token).ConfigureAwait(false);
            _logger.LogInformation("Download-all for series {SeriesId}: queued {Queued} known-missing chapter(s), refreshing {Providers} provider(s).",
                seriesId, queuedDownloads, refreshed);

            return queuedDownloads;
        }

        /// <summary>
        /// Priority upgrades from CURRENT DB state (no source fetch): for every
        /// chapter held on disk by some source, if a strictly higher-priority
        /// source also knows that chapter, queue a re-download from the better
        /// source. The old file stays in place — the post-download dedup (gated on
        /// the same setting) replaces it when the new copy lands. Called when a
        /// source is added to an existing series and when the per-series priority
        /// order changes; the scan-time newly-gained path covers everything else.
        /// No-ops unless the series owner has the redownload setting on (per-user,
        /// see UserPriorityPrefsExtensions).
        /// </summary>
        /// <param name="seriesId">The series to reconcile.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Number of chapter re-downloads queued.</returns>
        /// <param name="budget">Daily pass only: upgrades left per provider name, spent here; they queue at low priority.</param>
        public async Task<int> QueuePriorityUpgradesAsync(Guid seriesId, CancellationToken token = default,
            Dictionary<string, int>? budget = null)
        {
            Models.Database.SeriesEntity? series = await _db.Series.Include(s => s.Sources)
                .FirstOrDefaultAsync(s => s.Id == seriesId, token).ConfigureAwait(false);
            if (series == null || series.PauseDownloads)
                return 0;

            // "Prioritize free chapters" implies this pass for the series that have
            // it on, regardless of the redownload setting: standing aside for a free
            // copy is only half the deal — the other half is coming back for the
            // preferred source's copy once it is free there too. The locked-chapter
            // skip below is what makes "once it is free" the trigger.
            // The server switch is the operator's storage: off means off, for
            // "Prioritize free" series too.
            if (!(await _settings.GetSettingsAsync(token).ConfigureAwait(false)).RedownloadFromTopSource)
                return 0;
            if (!(series.PrioritizeFreeChapters
                  || await UserPriorityPrefsExtensions.RedownloadFromTopSourceAsync(_db, _settings, series.OwnerId, token).ConfigureAwait(false)))
                return 0;

            // Shared with the download-source choice — change one, change all.
            bool Capable(SeriesProviderEntity p) => Downloads.DownloadSourceSelector.CanDownloadFrom(p);

            // Chapter numbers currently held on disk → best (lowest) Priority
            // among the sources holding a file for them.
            Dictionary<decimal, int> holders = series.Sources
                .Where(sp => !sp.IsUninstalled)
                .SelectMany(sp => sp.Chapters
                    .Where(c => c.Number != null && !c.IsDeleted && !string.IsNullOrEmpty(c.Filename))
                    .Select(c => (number: c.Number!.Value, priority: sp.Priority)))
                .GroupBy(x => x.number)
                .ToDictionary(g => g.Key, g => g.Min(x => x.priority));
            if (holders.Count == 0)
                return 0;
            // A permanent (storage) source's copy is not replaced by a temporary
            // source's: the post-download dedup would delete the permanent copy.
            // The "Replace permanent copies" switches (server, then the owner's) lift that.
            bool replacePermanent = await UserPriorityPrefsExtensions.ReplacePermanentCopiesAsync(_db, _settings, series.OwnerId, token).ConfigureAwait(false);
            HashSet<decimal> storageHeld = replacePermanent ? [] : series.Sources
                .Where(sp => !sp.IsUninstalled && sp.IsStorage)
                .SelectMany(sp => sp.Chapters
                    .Where(c => c.Number != null && !c.IsDeleted && !string.IsNullOrEmpty(c.Filename))
                    .Select(c => c.Number!.Value))
                .ToHashSet();
            DateTime now = DateTime.UtcNow;
            DateTime paidRecently = now - Downloads.DownloadsExtensions.PaywallRetryInterval;

            int queued = 0;
            foreach (SeriesProviderEntity sp in series.Sources.Where(Capable).OrderBy(p => p.Priority))
            {
                bool allowLocked = await OwnerHasSiteLoginAsync(series.OwnerId, sp.Provider, token).ConfigureAwait(false);
                List<ParsedChapter> upgrades = [];
                foreach (Models.Chapter c in sp.Chapters)
                {
                    if (c.Number == null || c.IsDeleted || !string.IsNullOrEmpty(c.Filename))
                        continue;
                    if (!holders.TryGetValue(c.Number.Value, out int holderPriority) || holderPriority <= sp.Priority)
                        continue;
                    if (!sp.IsStorage && storageHeld.Contains(c.Number.Value))
                        continue;
                    // Same locked-chapter rule as the bulk path — without a site
                    // login the download would only fail and burn a queue slot.
                    if (!allowLocked && (c.IsLocked
                        || RenzoBackend.Extensions.ModelExtensions.IsLockedChapterName(c.Name)))
                        continue;
                    // The backoffs the scan path applies: a paywall just hit here,
                    // or an upgrade that ran out of retries (re-queued daily otherwise).
                    if (c.IsLocked && c.LockedCheckedAt > paidRecently)
                        continue;
                    if (c.GaveUpAt != null && now - c.GaveUpAt.Value < Downloads.DownloadsExtensions.GiveUpBackoff(c.GiveUpCount))
                        continue;
                    if (budget != null && budget.GetValueOrDefault(sp.Provider, 0) <= 0)
                        break;
                    if (budget != null)
                        budget[sp.Provider] = budget.GetValueOrDefault(sp.Provider, 0) - 1;
                    upgrades.Add(ChapterToParsedChapter(c, sp));
                    // This source now supplies the best copy — an even-worse
                    // source further down must not queue the same chapter again.
                    holders[c.Number.Value] = sp.Priority;
                }
                if (upgrades.Count > 0)
                {
                    List<ChapterDownload> chaps = series.ToDownloads(sp, upgrades, series.StoragePath);
                    await _downloadCommand.QueueChapterDownloadsAsync(sp, chaps, token,
                        priority: budget != null ? Priority.Low : Priority.Normal).ConfigureAwait(false);
                    queued += chaps.Count;
                }
            }

            if (queued > 0)
                _logger.LogInformation("Priority upgrade: queued {Count} chapter re-download(s) for series '{Series}'.",
                    queued, series.Title);
            return queued;
        }

        /// <summary>
        /// Bulk "Apply to All" for the Sources page's Default Priority Order tab:
        /// re-ranks every one of this user's series to match their configured
        /// default order, migrates any ownerless (legacy/setup-wizard) series to
        /// this user so they're covered too (Owner only), and turns the redownload-on-upgrade
        /// setting on for them — the one action that takes a user from "I've
        /// arranged my default order" to "it's live everywhere." No-ops (does
        /// nothing, enables nothing) if the user hasn't configured a default order.
        /// </summary>
        /// <param name="userId">The user applying their default order.</param>
        /// <param name="token">Cancellation token.</param>
        public async Task<ApplyPriorityToAllResult> ApplyDefaultPriorityToAllSeriesAsync(Guid userId, CancellationToken token = default)
        {
            UserEntity? user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, token).ConfigureAwait(false);
            if (user == null)
                return new ApplyPriorityToAllResult(false, 0, 0, 0, 0);

            string[] defaultOrder = user.GetDefaultSourcePriorityOrder();
            if (defaultOrder.Length == 0)
                return new ApplyPriorityToAllResult(false, 0, 0, 0, 0);

            // Adopt ownerless series (pre-dates per-user ownership, e.g. a setup-
            // wizard import) so this user's default order covers them too.
            // Owner only: any user can press Apply to All, and adoption hands
            // them every ownerless series in the library. Anyone else still
            // re-ranks the series they already own.
            List<Models.Database.SeriesEntity> unowned = user.Level >= UserLevel.Owner
                ? await _db.Series.Include(s => s.Sources)
                    .Where(s => s.OwnerId == Guid.Empty).ToListAsync(token).ConfigureAwait(false)
                : [];
            foreach (Models.Database.SeriesEntity s in unowned)
                s.OwnerId = userId;

            List<Models.Database.SeriesEntity> alreadyOwned = await _db.Series.Include(s => s.Sources)
                .Where(s => s.OwnerId == userId).ToListAsync(token).ConfigureAwait(false);
            List<Models.Database.SeriesEntity> targets = alreadyOwned
                .UnionBy(unowned, s => s.Id)
                .ToList();

            int seriesChanged = 0;
            List<Guid> changedIds = [];
            foreach (Models.Database.SeriesEntity s in targets)
            {
                List<SeriesProviderEntity> providers = s.Sources.Where(p => !p.IsUninstalled).ToList();
                if (providers.Count < 2)
                    continue;
                Dictionary<Guid, int> before = providers.ToDictionary(p => p.Id, p => p.Priority);
                ApplyDefaultPriorityOrder(providers, defaultOrder);
                if (providers.Any(p => before[p.Id] != p.Priority))
                {
                    seriesChanged++;
                    changedIds.Add(s.Id);
                }
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);

            // Queue the re-downloads for every series whose ranking just changed
            // (none if the server or this user has the setting off; unset is on,
            // so this no longer switches it on, which overrode a user's "off").
            int chaptersQueued = 0;
            foreach (Guid id in changedIds)
                chaptersQueued += await QueuePriorityUpgradesAsync(id, token).ConfigureAwait(false);

            _logger.LogInformation(
                "Applied default source priority order for user {UserId}: {Migrated} series adopted, {Changed}/{Total} reordered, {Queued} chapter re-download(s) queued.",
                userId, unowned.Count, seriesChanged, targets.Count, chaptersQueued);

            return new ApplyPriorityToAllResult(true, targets.Count, seriesChanged, unowned.Count, chaptersQueued);
        }

        /// <summary>
        /// Rebuilds a source-shaped ParsedChapter from a stored DB chapter so the
        /// existing download-generation path can be reused without re-fetching the
        /// source. The download job later pulls the actual pages from the chapter URL.
        /// </summary>
        /// <summary>
        /// Ensures exactly one non-uninstalled provider is the status authority:
        /// keeps an explicit designation if present, else picks the permanent
        /// (storage) source, else cover, else the first. Mirrors the update-flow
        /// normalization so the add flow and edit flow agree.
        /// </summary>
        private static void NormalizeStatusSource(List<SeriesProviderEntity> providers)
        {
            var sources = providers.Where(a => !a.IsUninstalled).ToList();
            if (sources.Count == 0)
                return;
            SeriesProviderEntity? chosen = sources.FirstOrDefault(a => a.IsStatus)
                ?? sources.FirstOrDefault(a => a.IsStorage)
                ?? sources.FirstOrDefault(a => a.IsCover)
                ?? sources.FirstOrDefault();
            foreach (SeriesProviderEntity a in sources)
                a.IsStatus = ReferenceEquals(a, chosen);
        }

        /// <summary>
        /// Re-ranks <paramref name="providers"/>' Priority (0 = highest) to match
        /// <paramref name="defaultOrder"/>, a list of provider display names.
        /// Providers matching an earlier name come first, in that order; providers
        /// with no match keep their existing relative order and are placed after
        /// every matched one. Matching is case-insensitive on <see cref="SeriesProviderEntity.Provider"/>.
        /// </summary>
        private static void ApplyDefaultPriorityOrder(List<SeriesProviderEntity> providers, string[] defaultOrder)
        {
            Dictionary<string, int> rank = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < defaultOrder.Length; i++)
                rank.TryAdd(defaultOrder[i], i);

            List<SeriesProviderEntity> ordered = providers
                .Select((p, originalIndex) => (provider: p, originalIndex))
                .OrderBy(x => rank.TryGetValue(x.provider.Provider, out int r) ? r : int.MaxValue)
                .ThenBy(x => x.originalIndex)
                .Select(x => x.provider)
                .ToList();

            for (int i = 0; i < ordered.Count; i++)
                ordered[i].Priority = i;
        }

        /// <summary>
        /// True when an active site login exists for a source, so its paid/locked
        /// chapters are actually reachable and worth queuing. Scoped to the series
        /// owner (or any user for legacy unowned series). "ok" = auto-login worked,
        /// "manual_cookie" = a pasted session cookie is in the jar.
        /// </summary>
        /// <summary>Past the series' "continue after chapter" cutoff, the same rule new chapters get.</summary>
        private static bool AfterCutoff(SeriesProviderEntity p, decimal number) =>
            p.ContinueAfterChapter == null || p.ContinueAfterChapter < number;

        private async Task<bool> OwnerHasSiteLoginAsync(Guid ownerId, string provider, CancellationToken token)
        {
            if (string.IsNullOrEmpty(provider))
                return false;
            return await _db.SiteCredentials.AnyAsync(c =>
                c.Provider == provider
                && (c.Status == "ok" || c.Status == "manual_cookie")
                && (ownerId == Guid.Empty || c.UserId == ownerId),
                token).ConfigureAwait(false);
        }

        private static readonly System.Reflection.PropertyInfo[] ChapterFields = typeof(Models.Chapter).GetProperties()
            .Where(p => p.CanRead && p.CanWrite && p.Name != nameof(Models.Chapter.Number))
            .ToArray();

        private static bool SameValue(object? a, object? b) =>
            a is List<string> la && b is List<string> lb ? la.SequenceEqual(lb) : Equals(a, b);

        /// <summary>
        /// A scan's chapter list merged with the stored one (see GetChaptersAsync).
        /// Per chapter and per field: a field the scan changed from what it loaded
        /// (<paramref name="original"/>) keeps the scan's value, any other field
        /// takes the stored value. Chapters only one side has are kept from that
        /// side: the scan's new ones, and rows another writer added meanwhile.
        /// </summary>
        internal static List<Models.Chapter> MergeScan(List<Models.Chapter> working, List<Models.Chapter> original, List<Models.Chapter> stored)
        {
            static Dictionary<decimal, Models.Chapter> ByNumber(List<Models.Chapter> list)
            {
                Dictionary<decimal, Models.Chapter> d = [];
                foreach (Models.Chapter c in list)
                {
                    if (c?.Number is decimal n)
                        d.TryAdd(n, c);
                }
                return d;
            }
            Dictionary<decimal, Models.Chapter> before = ByNumber(original);
            Dictionary<decimal, Models.Chapter> now = ByNumber(stored);

            foreach (Models.Chapter c in working)
            {
                if (c.Number is not decimal n || !now.TryGetValue(n, out Models.Chapter? fresh))
                    continue;
                before.TryGetValue(n, out Models.Chapter? loaded);
                foreach (System.Reflection.PropertyInfo f in ChapterFields)
                {
                    // Unchanged by the scan (or a row both added): the stored value wins.
                    if (loaded == null || SameValue(f.GetValue(c), f.GetValue(loaded)))
                        f.SetValue(c, f.GetValue(fresh));
                }
            }

            HashSet<decimal> kept = working.Where(c => c.Number != null).Select(c => c.Number!.Value).ToHashSet();
            List<Models.Chapter> merged = [.. working];
            merged.AddRange(stored.Where(c => c.Number is decimal n && !kept.Contains(n) && !before.ContainsKey(n)));
            return merged;
        }

        internal static ParsedChapter ChapterToParsedChapter(Models.Chapter c, SeriesProviderEntity p)
        {
            decimal num = c.Number ?? 0m;
            return new ParsedChapter
            {
                // Models.Chapter.Url is always the ABSOLUTE url (ModelExtensions.ToChapter
                // sets it from ParsedChapter.RealUrl, never the source-relative .Url) — but
                // ParsedChapter.Url here becomes SChapter.url, which HttpSource extensions
                // treat as relative to their own baseUrl. Passing the absolute value through
                // unchanged made the source request baseUrl+absoluteUrl, a malformed,
                // always-failing double-domain URL — this is why "Download All" re-queuing a
                // known-but-undownloaded chapter (including a just-purchased locked one)
                // could resolve the chapter but never actually fetch its pages.
                Url = ToRelativeUrl(c.Url),
                RealUrl = c.Url ?? string.Empty,
                Name = c.Name ?? string.Empty,
                ParsedName = c.Name ?? string.Empty,
                ChapterNumber = (float)num,
                ParsedNumber = num,
                Index = c.ProviderIndex,
                Scanlator = string.IsNullOrEmpty(p.Scanlator) ? p.Provider : p.Scanlator,
                DateUpload = c.ProviderUploadDate.HasValue
                    ? new DateTimeOffset(DateTime.SpecifyKind(c.ProviderUploadDate.Value, DateTimeKind.Utc))
                    : DateTimeOffset.UtcNow,
            };
        }

        /// <summary>Strips scheme+host off an absolute URL, leaving the path (+query/fragment)
        /// an HttpSource extension expects for SChapter.url. Returns the input unchanged if
        /// it isn't a valid absolute URL (already relative, or malformed).</summary>
        private static string ToRelativeUrl(string? absoluteUrl)
        {
            if (string.IsNullOrEmpty(absoluteUrl))
                return string.Empty;
            return Uri.TryCreate(absoluteUrl, UriKind.Absolute, out Uri? u) ? u.PathAndQuery + u.Fragment : absoluteUrl;
        }

        /// <summary>
        /// Deletes downloaded chapter files for a series. When <paramref name="chapterNumbers"/> is
        /// null, every downloaded chapter is removed; otherwise only the listed chapter numbers.
        /// Removes the file(s) held by any source, clears each chapter's download state, and prunes
        /// the hash cache. Metadata rows stay — the chapter can be re-downloaded later.
        /// </summary>
        /// <param name="seriesId">The series to delete downloads for.</param>
        /// <param name="chapterNumbers">Chapter numbers to delete, or null for all downloaded.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Count of chapters whose file was removed, or -2 if the series doesn't exist.</returns>
        public async Task<int> DeleteDownloadsAsync(Guid seriesId, IReadOnlyCollection<decimal>? chapterNumbers,
            CancellationToken token = default)
        {
            // The series lock every chapter-list writer takes (as VerifyIntegrityAsync
            // does): reading the rows, then saving them back whole, lost a row a
            // download wrote in between (review finding 34). Callers never hold it.
            using var held = await DownloadCommandService.SeriesLock.LockAsync(seriesId.ToString(), token).ConfigureAwait(false);
            Models.Database.SeriesEntity? series = await _db.Series.Include(s => s.Sources)
                .FirstOrDefaultAsync(s => s.Id == seriesId, token).ConfigureAwait(false);
            if (series == null)
                return -2;

            SettingsDto settings = await _settings.GetSettingsAsync(token).ConfigureAwait(false);
            HashSet<decimal>? wanted = chapterNumbers is { Count: > 0 }
                ? new HashSet<decimal>(chapterNumbers) : null;

            var clearedNumbers = new HashSet<decimal>();
            foreach (SeriesProviderEntity sp in series.Sources)
            {
                bool touched = false;
                foreach (Models.Chapter c in sp.Chapters)
                {
                    if (string.IsNullOrEmpty(c.Filename) || c.Number == null)
                        continue;
                    if (wanted != null && !wanted.Contains(c.Number.Value))
                        continue;

                    _hashCache.DeleteChapterHash(series.StoragePath, c.Filename!);
                    // Contained: a stored filename is never trusted to stay in the series folder.
                    string? full = settings.ResolveChapterFilePath(series.StoragePath, c.Filename);
                    if (full == null)
                        _logger.LogWarning("Not deleting chapter file {File}: it resolves outside the series folder", c.Filename);
                    else if (File.Exists(full))
                    {
                        try { File.Delete(full); }
                        catch (Exception e) { _logger.LogWarning(e, "Unable to delete file {full}", full); }
                    }
                    c.Filename = null;
                    c.DownloadDate = null;
                    // Deleting is a deliberate removal — don't let the next scan immediately
                    // re-queue it. It stays available to re-download on demand, and in
                    // the chapter list (ModelExtensions.ListedChapterGroups).
                    c.ShouldDownload = false;
                    c.DownloadDeleted = true;
                    clearedNumbers.Add(c.Number.Value);
                    touched = true;
                }
                if (touched)
                    _db.Touch(sp, a => a.Chapters);
            }

            if (clearedNumbers.Count > 0)
            {
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                await _stateService.SyncToRenzoJsonAsync(series.Id, token).ConfigureAwait(false);
                _logger.LogInformation("Deleted {Count} downloaded chapter(s) for series {Series}.",
                    clearedNumbers.Count, series.Title);
            }
            return clearedNumbers.Count;
        }

        /// <summary>
        /// Re-downloads (or downloads) a single chapter, replacing any existing file on disk. The
        /// target source is resolved by priority — the storage source that offers the chapter, then
        /// the source currently holding the file, then any other remote-capable source — unless an
        /// explicit <paramref name="providerId"/> override is supplied. Honors the series pause flag
        /// (paused series cannot re-download). Bypasses the bulk "already downloaded" filters so an
        /// existing chapter is genuinely re-fetched.
        /// </summary>
        /// <param name="seriesId">The series owning the chapter.</param>
        /// <param name="chapterNumber">The chapter number to (re-)download.</param>
        /// <param name="providerId">Optional explicit source to force; null = priority default.</param>
        /// <param name="token">Cancellation token.</param>
        /// <param name="keepExisting">
        /// A step-down to another source, not a user's re-download: a chapter
        /// already on disk is left alone (<see cref="RedownloadOutcome.AlreadyDownloaded"/>)
        /// and nothing is deleted. The step-down used to delete every copy first,
        /// so a storage source that failed on a captcha (AllManga) wiped the good
        /// MangaFire file of each chapter it handed down and had it fetched again:
        /// 260 downloads for 113 chapters in a day, and chapters unreadable in
        /// between, some for good when the hand-down went to a stalled source.
        /// </param>
        /// <param name="triedSourceIds">Step-down only: the sources the chapter already failed on, carried into the new job.</param>
        /// <param name="leftEarlySourceIds">Step-down only: the sources it left early (ChapterDownload.LeftEarlySourceIds).</param>
        public async Task<RedownloadResult> RedownloadChapterAsync(Guid seriesId, decimal chapterNumber,
            Guid? providerId = null, CancellationToken token = default, bool keepExisting = false,
            IReadOnlyCollection<Guid>? triedSourceIds = null, IReadOnlyCollection<Guid>? leftEarlySourceIds = null)
        {
            Models.Database.SeriesEntity? series = await _db.Series.Include(a => a.Sources)
                .FirstOrDefaultAsync(s => s.Id == seriesId, token).ConfigureAwait(false);
            if (series == null)
                return new RedownloadResult(RedownloadOutcome.SeriesNotFound);

            // Pause is authoritative — block explicit re-downloads while the series is paused.
            if (series.PauseDownloads)
                return new RedownloadResult(RedownloadOutcome.Paused);

            bool HasChapter(SeriesProviderEntity p) =>
                Downloads.DownloadSourceSelector.HasChapter(p, chapterNumber);
            // Shared with the download-source choice — change one, change all.
            bool Capable(SeriesProviderEntity p) => Downloads.DownloadSourceSelector.CanDownloadFrom(p);

            SeriesProviderEntity? target;
            if (providerId.HasValue)
            {
                target = series.Sources.FirstOrDefault(p => p.Id == providerId.Value);
                if (target == null || !Capable(target))
                    return new RedownloadResult(RedownloadOutcome.NoSourceAvailable);
            }
            else
            {
                // Highest per-series Priority (0 = top) wins, then storage, then a source that already
                // holds the file, then any capable. This makes the re-download come from the user's
                // preferred source for the series' chapter quality.
                List<SeriesProviderEntity> candidates = series.Sources
                    .Where(p => Capable(p) && HasChapter(p))
                    .OrderBy(p => p.Priority)
                    .ThenByDescending(p => p.IsStorage)
                    .ToList();
                target = candidates.FirstOrDefault();
                if (target == null)
                    return new RedownloadResult(RedownloadOutcome.NoSourceAvailable);
            }

            SettingsDto settings = await _settings.GetSettingsAsync(token).ConfigureAwait(false);
            if (keepExisting)
            {
                // Any file actually on disk counts, whatever its row's IsDeleted
                // says (a partial archive scan sets that and keeps the name).
                SeriesProviderEntity? holder = series.Sources.FirstOrDefault(sp => sp.Chapters.Any(c =>
                    c.Number == chapterNumber && !string.IsNullOrEmpty(c.Filename)
                    && settings.ResolveChapterFilePath(series.StoragePath, c.Filename) is { } f && File.Exists(f)));
                if (holder != null)
                    return new RedownloadResult(RedownloadOutcome.AlreadyDownloaded, holder.Provider);
            }

            // Re-fetch the live chapter list so the download uses a fresh URL.
            //
            // Not for a step-down: it builds from the stored chapter row, as the
            // stalled-queue mover does. The job refreshes a stale reference itself
            // (one cached listing per source), and a hand-off of every queued
            // chapter of a stepped-down source fetched the target's whole listing
            // once per chapter, against the host about to serve their images.
            ISourceInterop? src = null;
            if (!keepExisting)
            {
                try
                {
                    src = await _mihon.SourceFromProviderIdAsync(target.MihonProviderId!, series.OwnerId, token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Unable to resolve source for provider {Provider}", target.Provider);
                    return new RedownloadResult(RedownloadOutcome.NoSourceAvailable);
                }
            }

            // Bounded like every other source call: a step-down runs this while
            // still holding the failed job's download slot.
            List<ParsedChapter>? chapterData = src == null ? null : await _mihon.MihonErrorWrapperAsync(
                () => Search.SourceTimeout.RunAsync(ct => src.GetChaptersAsync(target.ToManga()!, ct), token),
                "Unable to get Chapters from {series} from {provider}", series.Title, target.Provider).ConfigureAwait(false);

            ParsedChapter? match = null;
            if (chapterData is { Count: > 0 })
            {
                // Apply the same scanlator scoping the bulk download path uses.
                chapterData.ForEach(a =>
                {
                    if (string.IsNullOrEmpty(a.Scanlator))
                        a.Scanlator = target.Provider;
                });
                IEnumerable<ParsedChapter> pool = chapterData;
                if (target.Scanlator == target.Provider || string.IsNullOrEmpty(target.Scanlator))
                    pool = pool.Where(a => string.IsNullOrEmpty(a.Scanlator) || a.Scanlator == target.Provider);
                else
                    pool = pool.Where(a => a.Scanlator == target.Scanlator);

                match = pool.FirstOrDefault(c => c.ParsedNumber == chapterNumber);
            }

            // Paid/coin-gated chapters routinely disappear from (or get renamed in) a
            // source's live listing once purchased — the same reason a plain reader
            // fetch used to 404 on an already-unlocked chapter (see ReaderPreviewService).
            // "Download All" already tolerates this by building straight from the DB's
            // stored Chapter row instead of requiring a live match; do the same here
            // rather than failing an explicit re-download of a chapter the user owns.
            if (match == null)
            {
                Models.Chapter? known = target.Chapters.FirstOrDefault(c => !c.IsDeleted && c.Number == chapterNumber);
                if (known != null)
                    match = ChapterToParsedChapter(known, target);
            }
            if (match == null)
                return new RedownloadResult(RedownloadOutcome.ChapterNotFound);

            // Remove any existing on-disk copy of this chapter (held by whichever source) and reset
            // its row, so the fresh download replaces it instead of leaving an orphan or duplicate.
            // A step-down (keepExisting) only clears rows whose file is already gone: there is
            // no copy on disk to delete, or it would have stopped above.
            //
            // Under the series lock, on rows read fresh after the network call above: the
            // chapter list is one JSON column written whole, and the tracked copy loaded at the
            // top is seconds old by now. Two step-downs of neighbouring chapters, or one and a
            // download finishing, each saved their own stale copy over the other's, so the
            // database said "downloaded" for files that were gone and the reverse.
            bool cleared = false;
            using (await DownloadCommandService.SeriesLock.LockAsync(series.Id.ToString(), token).ConfigureAwait(false))
            {
                foreach (SeriesProviderEntity sp in series.Sources)
                    await _db.Entry(sp).ReloadAsync(token).ConfigureAwait(false);
                if (keepExisting)
                {
                    // Again on the fresh rows, before anything is touched: a file
                    // that landed meanwhile is kept, never deleted.
                    SeriesProviderEntity? landed = series.Sources.FirstOrDefault(sp => sp.Chapters.Any(c =>
                        c.Number == chapterNumber && !string.IsNullOrEmpty(c.Filename)
                        && settings.ResolveChapterFilePath(series.StoragePath, c.Filename) is { } landedPath
                        && File.Exists(landedPath)));
                    if (landed != null)
                        return new RedownloadResult(RedownloadOutcome.AlreadyDownloaded, landed.Provider);
                }
                foreach (SeriesProviderEntity sp in series.Sources)
                {
                    foreach (Models.Chapter c in sp.Chapters.Where(c => c.Number == chapterNumber && !string.IsNullOrEmpty(c.Filename)))
                    {
                        string? full = settings.ResolveChapterFilePath(series.StoragePath, c.Filename);
                        bool onDisk = full != null && File.Exists(full);
                        _hashCache.DeleteChapterHash(series.StoragePath, c.Filename!);
                        if (onDisk)
                        {
                            try { File.Delete(full!); }
                            catch (Exception e) { _logger.LogWarning(e, "Unable to delete file {full} for re-download", full); }
                        }
                        c.Filename = null;
                        c.DownloadDate = null;
                        c.ShouldDownload = true;
                        _db.Touch(sp, a => a.Chapters);
                        cleared = true;
                    }
                }
                if (cleared)
                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
            }
            if (cleared)
                await _stateService.SyncToRenzoJsonAsync(series.Id, token).ConfigureAwait(false);

            // Build a single targeted download, bypassing the bulk "already downloaded" filters.
            List<ChapterDownload> chaps = series.ToDownloads(target, new List<ParsedChapter> { match }, series.StoragePath);
            foreach (ChapterDownload c in chaps)
            {
                if (triedSourceIds != null)
                    c.TriedSourceIds = [.. triedSourceIds];
                if (leftEarlySourceIds != null)
                    c.LeftEarlySourceIds = [.. leftEarlySourceIds];
                c.HandedOff = keepExisting;
                // The user picked this source: try it there even while it is
                // stepped down (a step-down passes keepExisting and never pins).
                c.ForcedSource = providerId.HasValue && !keepExisting;
            }
            await _downloadCommand.QueueChapterDownloadsAsync(target, chaps, token, replaceWaiting: !keepExisting).ConfigureAwait(false);

            _logger.LogInformation("Queued re-download of chapter {Chapter} for series {Series} from {Provider}",
                chapterNumber, series.Title, target.Provider);
            return new RedownloadResult(RedownloadOutcome.Queued, target.Provider, chaps.Count);
        }
        /// <summary>
        /// Rejects an add whose client-supplied paths could reach outside the
        /// library. Chapter filenames and the storage folder are stored as sent and
        /// later joined onto the library for reads, renames and deletes ("Delete
        /// downloads", delete series with files), so a "../" here became a
        /// delete-anywhere. Absolute storage paths are still accepted when they
        /// sit inside the library: the add wizard sends {StorageFolder}/Title.
        /// </summary>
        public static void ValidateAddPaths(AugmentedResponseDto dto)
        {
            string path = dto.StorageFolderPath ?? string.Empty;
            if (path.Contains('\0') || path.Split('/', '\\').Any(seg => seg == ".."))
                throw new ArgumentException("The storage folder must be inside the library.");
            foreach (ProviderSeriesDetails ps in dto.Series)
            {
                foreach (Models.Chapter c in ps.Chapters ?? [])
                {
                    if (!string.IsNullOrEmpty(c.Filename) && !PathSafety.IsSafeFileName(c.Filename))
                        throw new ArgumentException($"Invalid chapter filename for chapter {c.Number}.");
                }
            }
        }

        /// <summary>
        /// Drops a client-sent cover that isn't one the server should fetch or
        /// read: only a source's http(s) URL, an already-cached /api/image/ key
        /// or a storage:// library file (import) are kept. The cover is fetched
        /// server-side later, so "ext://../..", "file:" and the like must not be
        /// stored; a URL to a private address is refused again at fetch time.
        /// Dropped rather than rejected: a missing cover is refetched from the
        /// source, a refused add would lose the whole series.
        /// </summary>
        public static void SanitizeAddThumbnails(AugmentedResponseDto dto)
        {
            foreach (ProviderSeriesDetails ps in dto.Series)
            {
                if (!string.IsNullOrWhiteSpace(ps.ThumbnailUrl) && !IsAcceptableThumbnail(ps.ThumbnailUrl))
                    ps.ThumbnailUrl = null;
            }
        }

        public static bool IsAcceptableThumbnail(string url) =>
            url.StartsWith("/api/image/", StringComparison.Ordinal)
            || url.StartsWith("storage://", StringComparison.Ordinal)
            || (Uri.TryCreate(url, UriKind.Absolute, out Uri? u)
                && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
                && !string.IsNullOrEmpty(u.Host));

        /// <summary>A series StoragePath that is relative and resolves strictly inside the library.</summary>
        public static bool IsSafeSeriesStoragePath(SettingsDto settings, string? storagePath) =>
            !string.IsNullOrWhiteSpace(storagePath)
            && PathSafety.IsSafeRelativePath(storagePath)
            && settings.ResolveSeriesAbsolutePath(storagePath) != null;

        /// <summary>
        /// True when <paramref name="storagePath"/> (library-relative) is, contains or
        /// sits inside a series folder owned by another user, or sits under another
        /// user's library root. Compared ignoring case because the add path resolves
        /// folders case-insensitively. Ownerless legacy rows are shared, so they
        /// don't count. Skipped for the Owner (who can already open every library,
        /// and whose library import must not trip on it) and with no owner at all.
        /// </summary>
        internal static async Task<bool> FolderBelongsToAnotherUserAsync(AppDbContext db, string storagePath, Guid ownerId, CancellationToken token)
        {
            if (ownerId == Guid.Empty)
                return false;
            UserLevel? level = await db.Users.AsNoTracking().Where(u => u.Id == ownerId)
                .Select(u => (UserLevel?)u.Level).FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (level == UserLevel.Owner)
                return false;
            static string Norm(string p) => p.Replace('\\', '/').Trim('/');
            string mine = Norm(storagePath);
            string firstSegment = mine.Split('/')[0];
            bool otherUserRoot = await db.Users.AsNoTracking()
                .Where(u => u.Id != ownerId).Select(u => u.Username)
                .ToListAsync(token).ConfigureAwait(false) is { } names
                && names.Any(n => string.Equals(Norm(n), firstSegment, StringComparison.OrdinalIgnoreCase)
                                  || mine.StartsWith(Norm(n) + "/", StringComparison.OrdinalIgnoreCase));
            if (otherUserRoot)
                return true;
            List<string> others = await db.Series.AsNoTracking()
                .Where(x => x.OwnerId != ownerId && x.OwnerId != Guid.Empty)
                .Select(x => x.StoragePath).ToListAsync(token).ConfigureAwait(false);
            return others.Where(o => !string.IsNullOrWhiteSpace(o)).Select(Norm).Any(o =>
                string.Equals(o, mine, StringComparison.OrdinalIgnoreCase)
                || mine.StartsWith(o + "/", StringComparison.OrdinalIgnoreCase)
                || o.StartsWith(mine + "/", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// True when a non-Owner's NEW series would land in a folder that already
        /// exists and holds entries last written before that user's account was
        /// created — files that can't be theirs (everything Shiori writes for them
        /// is newer). A folder of their own from a series they deleted while
        /// keeping the files is newer than the account, so re-adding it still
        /// works. Skipped for the Owner and with no owner.
        /// </summary>
        internal static async Task<bool> FolderPredatesOwnerAsync(AppDbContext db, SettingsDto settings, string storagePath, Guid ownerId, CancellationToken token)
        {
            if (ownerId == Guid.Empty)
                return false;
            var who = await db.Users.AsNoTracking().Where(u => u.Id == ownerId)
                .Select(u => new { u.Level, u.CreatedAt }).FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (who == null || who.Level == UserLevel.Owner)
                return false;
            string? abs = settings.ResolveSeriesAbsolutePath(storagePath);
            return abs != null && HoldsEntriesOlderThan(abs, who.CreatedAt);
        }

        /// <summary>Any entry directly in <paramref name="dir"/> last written before <paramref name="createdUtc"/> (a minute's slack).</summary>
        internal static bool HoldsEntriesOlderThan(string dir, DateTime createdUtc)
        {
            if (!Directory.Exists(dir))
                return false;
            DateTime cutoff = DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc).AddMinutes(-1);
            int seen = 0;
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (File.GetLastWriteTimeUtc(entry) < cutoff)
                    return true;
                if (++seen >= 5000)
                    break;
            }
            return false;
        }

       // Private helper methods
        private async Task<Models.Database.SeriesEntity?> FindExistingSeriesAsync(AugmentedResponseDto ProviderSeriesDetails,
            SettingsDto settings, Dictionary<string, Guid> paths, Guid ownerId, string? ownerUsername, CancellationToken token)
        {
            if (ProviderSeriesDetails.StorageFolderPath.StartsWith(settings.StorageFolder))
                ProviderSeriesDetails.StorageFolderPath = ProviderSeriesDetails.StorageFolderPath[settings.StorageFolder.Length..]
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // Per-user library separation: every series' files live under
            // {StorageFolder}/{ownerUsername}/... — prepend the owner's subdirectory
            // unless it's already there (re-adding to an existing owned series
            // already carries its real, prefixed StoragePath here).
            if (!string.IsNullOrEmpty(ownerUsername) &&
                !ProviderSeriesDetails.StorageFolderPath.StartsWith(ownerUsername + "/", StringComparison.OrdinalIgnoreCase) &&
                !ProviderSeriesDetails.StorageFolderPath.Equals(ownerUsername, StringComparison.OrdinalIgnoreCase))
            {
                ProviderSeriesDetails.StorageFolderPath = $"{ownerUsername}/{ProviderSeriesDetails.StorageFolderPath}";
            }

            ProviderSeriesDetails.StorageFolderPath = settings.StorageFolder.GetActualDirectoryPathCaseInsensitive(
                ProviderSeriesDetails.StorageFolderPath);

            // A path that collapses to the owner's root folder is not an identity.
            // When the incoming StorageFolderPath is empty, the prepend above turns
            // it into bare "{ownerUsername}" — which matches ANY series stored at
            // the root, making the lookup below a catch-all that hands back an
            // unrelated series. That is not hypothetical: a series registered at
            // the root swallowed every subsequent add, and the add then rewrote its
            // title and appended the incoming sources, consuming the record.
            //
            // Give it a real folder derived from the title instead, and never match
            // on a root-equivalent path.
            string ownerRoot = ownerUsername ?? string.Empty;
            bool pathIsRoot =
                string.IsNullOrWhiteSpace(ProviderSeriesDetails.StorageFolderPath) ||
                ProviderSeriesDetails.StorageFolderPath.Trim('/', '\\')
                    .Equals(ownerRoot, StringComparison.OrdinalIgnoreCase);

            if (pathIsRoot)
            {
                string? folder = ProviderSeriesDetails.Series
                    .Where(s => s.UseTitle || s.IsStorage)
                    .Select(s => s.Title)
                    .Concat(ProviderSeriesDetails.Series.Select(s => s.Title))
                    .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                    ?.SanitizeDirectory();

                if (!string.IsNullOrWhiteSpace(folder))
                {
                    ProviderSeriesDetails.StorageFolderPath = string.IsNullOrEmpty(ownerRoot)
                        ? folder!
                        : $"{ownerRoot}/{folder}";
                    _logger.LogWarning(
                        "Add series arrived with no storage folder; using '{Path}' derived from the title instead of the library root.",
                        ProviderSeriesDetails.StorageFolderPath);
                }
            }
            else if (paths.TryGetValue(ProviderSeriesDetails.StorageFolderPath, out Guid id))
            {
                Models.Database.SeriesEntity? byPath = await _db.Series.FirstOrDefaultAsync(s => s.Id == id, token).ConfigureAwait(false);
                if (byPath != null && SeriesQueryService.CanAccessSeries(byPath.OwnerId, ownerId, false))
                    return byPath;
            }

            // Search by title similarity — scoped to the requesting owner's own
            // library (or unowned legacy rows), so two different users adding "the
            // same" manga get independent series instead of one clobbering the
            // other's provider data.
            var allProvs = await (
                from sp in _db.SeriesProviders
                join se in _db.Series on sp.SeriesId equals se.Id
                where se.OwnerId == ownerId || se.OwnerId == Guid.Empty
                select new { sp.Title, sp.SeriesId }
            ).ToListAsync(token).ConfigureAwait(false);

            // Match on the series' IDENTITY — the source the user designated as the
            // title/storage owner — not on "any member of the incoming group".
            //
            // This loop is what converts a bad group into data loss. It returned the
            // first library series resembling ANY incoming title, so a single foreign
            // row that got grouped in (a source returning one work's title with
            // another's cover and chapters) resolved the whole add onto that other
            // series: "add" silently became "update", the foreign sources were
            // written onto an existing record, and nothing was created.
            //
            // The designated title owner is the one entry that genuinely names what
            // is being added, so a stowaway can no longer hijack the match. Falling
            // back to every entry keeps callers that don't set the flags (the import
            // wizard, MCP) working exactly as before.
            List<ProviderSeriesDetails> identity = ProviderSeriesDetails.Series
                .Where(s => s.UseTitle || s.IsStorage).ToList();
            if (identity.Count == 0)
                identity = ProviderSeriesDetails.Series.ToList();

            foreach (var n in allProvs)
            {
                foreach (ProviderSeriesDetails ser in identity)
                {
                    if (n.Title.AreStringSimilar(ser.Title, 0))
                    {
                        return await _db.Series.FirstOrDefaultAsync(a => a.Id == n.SeriesId, token)
                            .ConfigureAwait(false);
                    }
                }
            }

            return null;
        }

        private async Task<List<SeriesProviderEntity>> ProcessSeriesProvidersAsync(AugmentedResponseDto ProviderSeriesDetails, List<SeriesProviderEntity> existingProviders, CancellationToken token = default)
        {
            List<ImportProviderSnapshot> pInfos = ProviderSeriesDetails.LocalInfo?.Providers ?? [];

            foreach (var fs in ProviderSeriesDetails.Series)
            {
                ImportProviderSnapshot? pInfo = FindMatchingImportProviderSnapshot(pInfos, fs);
                if (pInfo != null)
                    pInfos.Remove(pInfo);

                var existingProvider = existingProviders.FirstOrDefault(sp => sp.IsMatchingProvider(fs));
                if (existingProvider != null)
                {
                    string provider = fs.Provider;
                    if (!string.IsNullOrEmpty(fs.Scanlator))
                        provider += "-" + fs.Scanlator;
                    
                    _logger.LogInformation("Found existing Provider for '{Title}': {Lang}/{provider}.",
                        fs.Title, fs.Lang, provider);
                    
                    await InternalCreateOrUpdateProviderFromProviderSeriesDetailsAsync(fs, existingProvider, token).ConfigureAwait(false);
                }
                else
                {
                    existingProvider = await InternalCreateOrUpdateProviderFromProviderSeriesDetailsAsync(fs,null, token).ConfigureAwait(false);
                    _db.SeriesProviders.Add(existingProvider);
                    existingProviders.Add(existingProvider);
                }

                if (pInfo != null)
                {
                    InternalAssignArchives(existingProvider, pInfo.Archives);
                    _db.Touch(existingProvider, a => a.Chapters);
                }
            }

            // Add remaining provider infos — check for existing providers first to ensure idempotency
            foreach (ImportProviderSnapshot p in pInfos)
            {
                // Try to find an existing provider by matching provider name + language + scanlator
                var existingProvider = existingProviders.FirstOrDefault(sp =>
                    sp.Provider.Equals(p.Provider, StringComparison.InvariantCultureIgnoreCase) &&
                    sp.Language.Equals(p.Language, StringComparison.InvariantCultureIgnoreCase) &&
                    (string.IsNullOrEmpty(p.Scanlator) ||
                     sp.Scanlator.Equals(p.Scanlator, StringComparison.InvariantCultureIgnoreCase)));

                if (existingProvider != null)
                {
                    // Provider already exists — just update chapters
                    _logger.LogInformation("Found existing provider '{Provider}' for remaining provider info. Updating chapters.",
                        p.Provider);
                    InternalAssignArchives(existingProvider, p.Archives);
                }
                else
                {
                    var nProvider = p.ToSeriesProvider();
                    InternalAssignArchives(nProvider, p.Archives);
                    _db.SeriesProviders.Add(nProvider);
                    existingProviders.Add(nProvider);
                }
            }

            return existingProviders;
        }

        private static ImportProviderSnapshot? FindMatchingImportProviderSnapshot(List<ImportProviderSnapshot> pInfos, ProviderSeriesDetails fs)
        {
            foreach (ImportProviderSnapshot p in pInfos)
            {
                if (string.IsNullOrEmpty(p.Scanlator))
                {
                    if (fs.Provider.Equals(p.Provider, StringComparison.InvariantCultureIgnoreCase) &&
                        fs.Lang.Equals(p.Language, StringComparison.InvariantCultureIgnoreCase))
                    {
                        return p;
                    }
                }
                else
                {
                    if (fs.Provider.Equals(p.Provider, StringComparison.InvariantCultureIgnoreCase) &&
                        (fs.Scanlator.Equals(p.Scanlator, StringComparison.InvariantCultureIgnoreCase) ||
                         fs.Scanlator.Equals(p.Provider, StringComparison.InvariantCultureIgnoreCase)) &&
                        fs.Lang.Equals(p.Language, StringComparison.InvariantCultureIgnoreCase))
                    {
                        return p;
                    }
                }
            }
            return null;
        }

        /// <returns>True when any provider's per-series Priority changed.</returns>
        private static bool UpdateProviderSettings(SeriesExtendedDto series, Models.Database.SeriesEntity dbSeries)
        {
            bool priorityChanged = false;
            foreach (ProviderExtendedDto p in series.Providers)
            {
                SeriesProviderEntity? n = dbSeries.Sources.FirstOrDefault(a => a.Id == p.Id);
                if (n == null)
                    continue;

                priorityChanged |= n.Priority != p.Priority;
                n.IsDisabled = p.IsDisabled;
                n.IsStorage = p.IsStorage;
                n.IsTitle = p.UseTitle;
                n.IsCover = p.UseCover;
                n.IsStatus = p.UseStatus;
                n.IsLocal = p.IsLocal;
                n.Priority = p.Priority;
                n.ContinueAfterChapter = p.ContinueAfterChapter;
            }

            // The status source is single-select and must resolve to exactly one
            // provider. If the incoming set designates one, clear it from the rest;
            // if it designates none, fall back to the permanent (storage) source so
            // the series status always has a definite authority.
            var sources = dbSeries.Sources.Where(a => !a.IsUninstalled).ToList();
            SeriesProviderEntity? chosenStatus = sources.FirstOrDefault(a => a.IsStatus);
            if (chosenStatus == null)
                chosenStatus = sources.FirstOrDefault(a => a.IsStorage) ?? sources.FirstOrDefault(a => a.IsCover) ?? sources.FirstOrDefault();
            foreach (SeriesProviderEntity a in sources)
                a.IsStatus = ReferenceEquals(a, chosenStatus);
            return priorityChanged;
        }

        private void InternalAssignArchives(SeriesProviderEntity provider, List<ProviderArchiveSnapshot>? archives)
        {
            provider.AssignArchives(archives);
            _db.Touch(provider, e => e.Chapters);
        }

        private async Task<SeriesProviderEntity> InternalCreateOrUpdateProviderFromProviderSeriesDetailsAsync(ProviderSeriesDetails fs, SeriesProviderEntity? provider = null, CancellationToken token = default)
        {
            provider = await fs.CreateOrUpdateAsync(_cache, provider, token).ConfigureAwait(false);
            _db.Touch(provider, e => e.Chapters);
            return provider;
        }

        /// <summary>
        /// Syncs ExternalMappings from an ImportSeriesSnapshot (e.g., from renzo.json)
        /// into the SeriesMappings table. Used by both:
        /// - Setup Wizard (with UserLevel.Owner)
        /// - Import Series Wizard (with the logged-in user's level)
        /// </summary>
        /// <param name="seriesId">The ID of the series to upsert mappings for.</param>
        /// <param name="localInfo">The snapshot containing ExternalMappings.</param>
        /// <param name="userId">The user ID to associate with the mappings (Guid.Empty for setup wizard).</param>
        /// <param name="userLevel">The user level for role-based overwrite protection.</param>
        /// <param name="token">Cancellation token.</param>
        public async Task SyncExternalMappingsFromSnapshotAsync(
            Guid seriesId,
            ImportSeriesSnapshot localInfo,
            Guid userId,
            UserLevel userLevel,
            CancellationToken token = default)
        {
            var mappings = localInfo?.Series.ExternalMappings;
            if (mappings == null || mappings.Count == 0)
                return;

            foreach (var mapping in mappings)
            {
                if (string.IsNullOrEmpty(mapping.Provider) || string.IsNullOrEmpty(mapping.ExternalId))
                    continue;

                if (!Enum.TryParse<ScrobblerProvider>(mapping.Provider, out var provider))
                {
                    _logger.LogWarning("Unknown scrobbler provider '{Provider}' in ExternalMappings for series {SeriesId}",
                        mapping.Provider, seriesId);
                    continue;
                }

                var existing = await _db.SeriesMappings
                    .FirstOrDefaultAsync(m => m.SeriesId == seriesId && m.Provider == provider, token)
                    .ConfigureAwait(false);

                if (existing != null)
                {
                    // Only overwrite if the new user's level >= existing user's level
                    if (userLevel >= existing.UserRole)
                    {
                        existing.ExternalSeriesId = mapping.ExternalId;
                        existing.ExternalSeriesTitle = mapping.ExternalTitle;
                        existing.UserUid = userId;
                        existing.UserRole = userLevel;
                        existing.UpdateDate = DateTime.UtcNow;
                    }
                }
                else
                {
                    _db.SeriesMappings.Add(new SeriesMappingEntity
                    {
                        Id = Guid.NewGuid(),
                        SeriesId = seriesId,
                        Provider = provider,
                        ExternalSeriesId = mapping.ExternalId,
                        ExternalSeriesTitle = mapping.ExternalTitle,
                        UserUid = userId,
                        UserRole = userLevel,
                        UpdateDate = DateTime.UtcNow
                    });
                }
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            _logger.LogDebug("Synced {Count} ExternalMappings to SeriesMappings for series {SeriesId}",
                mappings.Count, seriesId);
        }

        private async Task<Models.Database.SeriesEntity> ConsolidateDBSeriesFromProvidersAsync(Models.Database.SeriesEntity? dbSeries,
            List<SeriesProviderEntity> providers, string path, bool startDisabled, decimal? startFromChapter, CancellationToken token = default)
        {
            var consolidatedSeries = providers.ToProviderSeriesDetails();
            
            if (dbSeries != null)
            {
                dbSeries.FillSeriesFromProviderSeriesDetails(consolidatedSeries, startFromChapter);
            }
            else
            {
                dbSeries = consolidatedSeries.ToSeries(path);
                dbSeries.PauseDownloads = startDisabled;
                dbSeries.StartFromChapter = startFromChapter;
                await _db.Series.AddAsync(dbSeries, token).ConfigureAwait(false);
            }

            return dbSeries;
        }

        /// <summary>
        /// Updates all SeriesMappings that were created with UserUid == Guid.Empty (setup wizard)
        /// to the actual owner user ID. Called after the owner is chosen/created in the setup wizard.
        /// </summary>
        /// <param name="ownerId">The actual owner user ID.</param>
        /// <param name="token">Cancellation token.</param>
        public async Task UpdateSeriesMappingsOwnerAsync(Guid ownerId, CancellationToken token = default)
        {
            var orphanMappings = await _db.SeriesMappings
                .Where(m => m.UserUid == Guid.Empty)
                .ToListAsync(token)
                .ConfigureAwait(false);

            if (orphanMappings.Count == 0)
                return;

            foreach (var mapping in orphanMappings)
            {
                mapping.UserUid = ownerId;
            }

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            _logger.LogDebug("Updated {Count} SeriesMappings UserUid from Guid.Empty to owner {OwnerId}",
                orphanMappings.Count, ownerId);
        }

        private class ComboSeries
        {
            public string MihonId { get; set; }
            public ParsedManga? Series { get; set; }
            public List<ParsedChapter> Chapters { get; set; } = [];
        }

    }

    /// <summary>Outcome of a single-chapter (re-)download request.</summary>
    public enum RedownloadOutcome
    {
        Queued,
        /// <summary>Step-down only: another source already has the chapter on disk, so nothing was queued.</summary>
        AlreadyDownloaded,
        Paused,
        SeriesNotFound,
        NoSourceAvailable,
        ChapterNotFound
    }

    /// <summary>Result of <see cref="SeriesCommandService.RedownloadChapterAsync"/>.</summary>
    public class RedownloadResult
    {
        public RedownloadResult(RedownloadOutcome outcome, string? sourceProviderName = null, int queued = 0)
        {
            Outcome = outcome;
            SourceProviderName = sourceProviderName;
            Queued = queued;
        }

        public RedownloadOutcome Outcome { get; }
        public string? SourceProviderName { get; }
        public int Queued { get; }
    }

    /// <summary>Result of <see cref="SeriesCommandService.ApplyDefaultPriorityToAllSeriesAsync"/>.
    /// <paramref name="Applied"/> is false only when the user has no default order configured.</summary>
    public record ApplyPriorityToAllResult(bool Applied, int SeriesConsidered, int SeriesReordered, int SeriesAdopted, int ChaptersQueued);
}

