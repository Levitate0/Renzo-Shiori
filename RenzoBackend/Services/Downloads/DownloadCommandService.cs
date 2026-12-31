using System.Text.Json;
using RenzoBackend.Data;
using RenzoBackend.Extensions;
using RenzoBackend.Models;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Bridge;
using RenzoBackend.Services.Helpers;
using RenzoBackend.Services.Images;
using RenzoBackend.Services.Jobs;
using RenzoBackend.Services.Jobs.Models;
using RenzoBackend.Services.Jobs.Report;
using RenzoBackend.Services.Opds;
using RenzoBackend.Services.Search;
using RenzoBackend.Services.Series;
using RenzoBackend.Services.Settings;
using RenzoBackend.Utils;
using Microsoft.EntityFrameworkCore;
using Mihon.ExtensionsBridge.Models;
using Mihon.ExtensionsBridge.Models.Abstractions;
using Mihon.ExtensionsBridge.Models.Extensions;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.Zip;
using ExtensionChapter = Mihon.ExtensionsBridge.Models.Extensions.Chapter;

namespace RenzoBackend.Services.Downloads
{
    /// <summary>
    /// Service for download command operations following CQRS pattern
    /// </summary>
    public class DownloadCommandService
    {
        private readonly MihonBridgeService _mihon;
        private readonly AppDbContext _db;
        private readonly SettingsService _settings;
        private readonly JobManagementService _jobManagementService;
        private readonly JobHubReportService _reportingService;
        private readonly CadenceCalculationService _cadenceService;
        private readonly string _tempFolder;
        private readonly ILogger<DownloadCommandService> _logger;
        private readonly Series.SeriesStateService _stateService;
        private readonly HashCacheService _hashCache;
        private readonly ThumbCacheService _thumb;
        private readonly Series.VComicsContentService _vcomics;
        private readonly SiteAuth.SiteAuthService _siteAuth;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly SourceHealthService _health;
        private readonly SourceSpeedStats _speed;

        /// <summary>
        /// Below this, a series' typical length is not a usable reference — a
        /// 4-page-per-chapter webtoon must never have its chapters rejected.
        /// </summary>
        private const int ShortChapterReferenceFloor = 8;

        /// <summary>Downloaded chapters needed before the median means anything.</summary>
        private const int ShortChapterMinSamples = 3;
        private static readonly KeyedAsyncLock _lock = new KeyedAsyncLock();

        /// <summary>
        /// The per-series lock every writer of a series' chapter lists takes (one
        /// JSON column, written whole). Shared with SeriesCommandService's re-download.
        /// </summary>
        internal static KeyedAsyncLock SeriesLock => _lock;

        public DownloadCommandService(
            MihonBridgeService mihon,
            AppDbContext db,
            SettingsService settings,
            JobManagementService jobManagementService,
            JobHubReportService reportingService,
            CadenceCalculationService cadenceService,
            IConfiguration config,
            ILogger<DownloadCommandService> logger,
            Series.SeriesStateService stateService,
            HashCacheService hashCache,
            ThumbCacheService thumb,
            Series.VComicsContentService vcomics,
            SiteAuth.SiteAuthService siteAuth,
            IServiceScopeFactory scopeFactory,
            SourceHealthService health,
            SourceSpeedStats speed)
        {
            _health = health;
            _speed = speed;
            _scopeFactory = scopeFactory;
            _siteAuth = siteAuth;
            _vcomics = vcomics;
            _mihon = mihon;
            _db = db;
            _settings = settings;
            _jobManagementService = jobManagementService;
            _reportingService = reportingService;
            _cadenceService = cadenceService;
            _logger = logger;
            _stateService = stateService;
            _hashCache = hashCache;
            _thumb = thumb;
            _tempFolder = Path.Combine(config["runtimeDirectory"] ?? "", "Downloads");
        }

        /// <summary>Set once a chapter's page fetch is rate-limited (HTTP 429).</summary>
        private sealed class PageThrottle
        {
            public volatile bool Limited;
        }

        private static bool IsStaleChapterError(Exception? e)
        {
            string? m = e?.Message;
            return m != null
                && (m.Contains("Refresh Chapter List", StringComparison.OrdinalIgnoreCase)
                    || m.Contains("Cannot invoke \"Object.getClass()\"", StringComparison.Ordinal)
                    // Philia answers a chapter rebuilt from the database (no
                    // extension memo) with 404, while the same chapter taken
                    // from its live listing reads fine (2026-11-02).
                    || m.Contains("/source/pages failed: HTTP error 404", StringComparison.Ordinal));
        }

        /// <summary>Fresh chapter listings per source entry, so a backlog of stale jobs costs one listing, not one each.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (DateTime At, List<ParsedChapter> Chapters)> FreshListings = new();

        private async Task<ParsedChapter?> RefreshChapterReferenceAsync(ISourceInterop src, ChapterDownload ch, string provider, CancellationToken token)
        {
            List<ParsedChapter>? pool = await ScopedListingAsync(src, ch, provider, token).ConfigureAwait(false);
            if (pool == null)
                return null;

            decimal number = ch.Chapter.ParsedNumber;
            ParsedChapter? match = number > 0
                ? pool.FirstOrDefault(c => c.ParsedNumber == number)
                : null;
            match ??= pool.FirstOrDefault(c => !string.IsNullOrEmpty(ch.Chapter.Name) && c.Name == ch.Chapter.Name);
            if (match != null && string.IsNullOrEmpty(match.Scanlator))
                match.Scanlator = ch.Chapter.Scanlator;
            return match;
        }

        /// <summary>
        /// Another upload of this chapter on the same source whose page list passes
        /// <paramref name="good"/>. A site can list one number twice, a re-upload
        /// beside a broken first try (MangaFire, A Ranker's Guide ch 39/40: 11 pages
        /// next to 133), and the first one failing says nothing about the second.
        /// </summary>
        private async Task<(ParsedChapter Chapter, List<Page> Pages)?> TryOtherUploadsAsync(
            ISourceInterop src, ChapterDownload ch, string provider, Func<List<Page>, bool> good, CancellationToken token)
        {
            if (ch.Chapter.ParsedNumber <= 0)
                return null;
            List<ParsedChapter>? pool = await ScopedListingAsync(src, ch, provider, token).ConfigureAwait(false);
            if (pool == null)
                return null;
            foreach (ParsedChapter other in pool.Where(c => c.ParsedNumber == ch.Chapter.ParsedNumber && c.Url != ch.Chapter.Url).Take(2))
            {
                List<Page>? pages = await _mihon.MihonErrorWrapperAsync(
                    () => SourceTimeout.RunAsync(ct => src.GetPagesAsync(other, ct), token),
                    "Unable to get Pages from another upload of Chapter {ParsedNumber}, Series {Title} from {provider}", ch.Chapter.ParsedNumber, ch.Title, provider).ConfigureAwait(false);
                if (pages == null || !good(pages))
                    continue;
                if (string.IsNullOrEmpty(other.Scanlator))
                    other.Scanlator = ch.Chapter.Scanlator;
                _logger.LogInformation("{Provider} lists chapter {Chapter} of '{Title}' more than once; using its other upload ({Pages} pages).",
                    provider, ch.Chapter.ParsedNumber, ch.Title, pages.Count);
                return (other, pages);
            }
            return null;
        }

        /// <summary>The source's live chapter listing (shared for 10 minutes per source entry), scoped to this series' scanlator.</summary>
        private async Task<List<ParsedChapter>?> ScopedListingAsync(ISourceInterop src, ChapterDownload ch, string provider, CancellationToken token)
        {
            List<ParsedChapter>? listing = null;
            if (FreshListings.TryGetValue(ch.SeriesProviderId, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(10))
                listing = hit.Chapters;
            SeriesProviderEntity? sp = await _db.SeriesProviders.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == ch.SeriesProviderId, token).ConfigureAwait(false);
            if (sp == null)
                return null;
            if (listing == null)
            {
                Manga? manga = sp.ToManga();
                if (manga == null)
                    return null;
                listing = await _mihon.MihonErrorWrapperAsync(
                    () => SourceTimeout.RunAsync(ct => src.GetChaptersAsync(manga, ct), token),
                    "Unable to refresh the chapter list of {Title} from {provider}", ch.Title, provider).ConfigureAwait(false);
                if (listing == null || listing.Count == 0)
                    return null;
                FreshListings[ch.SeriesProviderId] = (DateTime.UtcNow, listing);
            }

            // Same scanlator scoping as the download and streaming paths.
            IEnumerable<ParsedChapter> pool = listing;
            if (sp.Scanlator == sp.Provider || string.IsNullOrEmpty(sp.Scanlator))
                pool = pool.Where(c => string.IsNullOrEmpty(c.Scanlator) || c.Scanlator == sp.Provider);
            else
                pool = pool.Where(c => c.Scanlator == sp.Scanlator);
            return pool.ToList();
        }

        /// <summary>
        /// Downloads a chapter and saves it as a CBZ file
        /// </summary>
        /// <param name="ch">Chapter download information</param>
        /// <param name="job">Job information for progress reporting</param>
        /// <param name="token">Cancellation token</param>
        /// <returns>Job result indicating success or failure</returns>
        public async Task<JobResult> DownloadChapterAsync(ChapterDownload ch, JobInfo job, CancellationToken token = default)
        {
            _logger.LogInformation("Starting download for chapter {ParsedNumber} of series {SeriesTitle} from provider {ProviderName}...", ch.Chapter.ParsedNumber, ch.Title, ch.ProviderName);
            // Resolve the owning user once per job (not per progress tick) so the
            // live SignalR broadcast can be scoped to their library — other users
            // never see this download's progress/thumbnail/title.
            Guid? downloadOwnerId = await _db.Series.Where(s => s.Id == ch.SeriesId).Select(s => (Guid?)s.OwnerId).FirstOrDefaultAsync(token).ConfigureAwait(false);
            ProgressReporter reporter = _reportingService.CreateReporter(job, downloadOwnerId);
            JobResult result = JobResult.Failed;
            var took = System.Diagnostics.Stopwatch.StartNew();
            var delivered = new Delivered();
            try
            {
                result = await DownloadChapterCoreAsync(ch, reporter, token, delivered).ConfigureAwait(false);
                return result;
            }
            finally
            {
                // Several exits (a step-down to another source, a throw) leave
                // the run reported as started; close it so live lists drop it.
                reporter.End(result == JobResult.Success);
                // For source migration's speed ranking (SourceSpeedStats). Only a
                // chapter actually saved counts as delivered: a paywalled one also
                // ends in Success, after a quick refusal.
                _speed.Record(ch.ProviderName, delivered.Yes ? took.Elapsed : null);
            }
        }

        /// <summary>
        /// Records a chapter archive now saved as <paramref name="zipFile"/> in the series
        /// folder: the chapter row, other sources' copies, renzo.json. False when the
        /// source row is gone.
        /// </summary>
        private async Task<bool> RecordSavedChapterAsync(ChapterDownload ch, string zipFile, int pagesWritten, SettingsDto appSettings, CancellationToken token)
        {
            using (var n = await _lock.LockAsync(ch.SeriesId.ToString(), token).ConfigureAwait(false))
            {
                SeriesProviderEntity? providerr = await _db.SeriesProviders.FirstOrDefaultAsync(a => a.Id == ch.SeriesProviderId, token).ConfigureAwait(false);
                // The chapter list is one JSON column, written whole. A copy this
                // context tracked before the lock would overwrite whatever another
                // job saved meanwhile (Philia lost its "locked" flags that way).
                if (providerr != null)
                    await _db.Entry(providerr).ReloadAsync(token).ConfigureAwait(false);
                if (providerr == null)
                {
                    _logger.LogWarning("Series Provider {ProviderName} no longer exists.", ch.ProviderName);
                    return false;
                }

                Models.Chapter? cha = providerr.Chapters.FirstOrDefault(c => c.Number == ch.Chapter.ParsedNumber);
                bool newRow = cha == null;
                if (cha == null)
                {
                    cha = new Models.Chapter();
                    providerr.Chapters.Add(cha);
                    providerr.Chapters = providerr.Chapters.OrderBy(c => c.Number).ToList();
                }

                cha.PageCount = pagesWritten;
                cha.IsDeleted = false;
                // Downloaded = owned: drop the source's lock symbol from the title.
                cha.Name = ModelExtensions.StripLockSymbol(ch.Chapter.Name);
                cha.Number = ch.Chapter.ParsedNumber;
                cha.DownloadDate = DateTime.UtcNow;
                cha.ProviderUploadDate = ch.ComicUploadDateUTC;
                // "Found" time — set once, never bumped (re-downloads must not
                // resurface a chapter in Updates). A brand-new row here means
                // the scan just discovered it → found now. A pre-existing row
                // without a found time (registered at series-add, or an old
                // library chapter) takes its stable publish date when real, so
                // bulk back-catalogue downloads don't flood the Updates feed.
                cha.DateFetched ??= !newRow && RenzoBackend.Extensions.ModelExtensions.HasRealUploadDate(ch.ComicUploadDateUTC)
                    ? ch.ComicUploadDateUTC
                    : DateTime.UtcNow;
                cha.Filename = zipFile;
                cha.ShouldDownload = false;
                // A successful download proves the chapter is actually reachable
                // (the site login owns it) — clear the stale lock flag so the
                // reader stops showing the purchase screen for a file it already
                // has on disk. IsLocked previously only ever got set to true (by
                // LockedChapterSupplementService) and nothing ever cleared it, so
                // purchased/downloaded chapters stayed "Locked" forever.
                // Only a paid copy proves a purchase; a free one says nothing about
                // the other sources' paid copies (they were shown free, then re-tried).
                bool provedPurchase = cha.IsLocked || ModelExtensions.IsLockedChapterName(cha.Name)
                    || ModelExtensions.IsLockedChapterName(ch.Chapter.Name);
                cha.IsLocked = false;
                cha.GaveUpAt = null;
                cha.GiveUpCount = 0;
                cha.DownloadDeleted = false;
                providerr.ContinueAfterChapter = AdvanceCutoff(providerr);
                providerr.ChapterCount = providerr.Chapters.Count;
                _db.Touch(providerr, a => a.Chapters);
                await _db.SaveChangesAsync(token).ConfigureAwait(false);

                Models.Database.SeriesEntity s = await _db.Series.Include(a => a.Sources).Where(a => a.Id == providerr.SeriesId).FirstAsync(token);
                List<SeriesProviderEntity> unlocked = provedPurchase
                    ? UnlockOnOtherSources(s.Sources, providerr.Id, ch.Chapter.ParsedNumber)
                    : [];
                // It downloaded: no source's scan needs to hold it back any more.
                foreach (SeriesProviderEntity o in s.Sources.Where(o => o.Id != providerr.Id))
                {
                    bool cleared = false;
                    foreach (Models.Chapter c in o.Chapters.Where(c => c.Number == ch.Chapter.ParsedNumber && c.GaveUpAt != null))
                    {
                        c.GaveUpAt = null;
                        c.GiveUpCount = 0;
                        cleared = true;
                    }
                    if (cleared && !unlocked.Contains(o))
                        unlocked.Add(o);
                }
                if (unlocked.Count > 0)
                {
                    foreach (SeriesProviderEntity u in unlocked)
                        _db.Touch(u, a => a.Chapters);
                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
                }
                // With "replace permanent copies" on, a storage download is deduped
                // by priority like any other (below), so it can't delete the top
                // source's copy that replaced it.
                bool replacePermanent = await UserPriorityPrefsExtensions.ReplacePermanentCopiesAsync(_db, _settings, s.OwnerId, token).ConfigureAwait(false);
                if (providerr.IsStorage && !replacePermanent)
                {
                    List<Models.Chapter> chapters = s.Sources.Where(a => !a.IsDisabled && !a.IsUninstalled && !a.IsStorage)
                        .SelectMany(a => a.Chapters).Where(c => c.Number == ch.Chapter.ParsedNumber && !string.IsNullOrEmpty(c.Filename)).ToList();
                    if (chapters.Count > 0)
                    {
                        //Delete temporary sources chapters if needed, since we have the storage one
                        foreach (Models.Chapter c in chapters)
                        {
                            // Clean up hash cache before removing the filename
                            if (!string.IsNullOrEmpty(c.Filename))
                            {
                                _hashCache.DeleteChapterHash(s.StoragePath, c.Filename);
                            }

                            string? rfname = appSettings.ResolveChapterFilePath(s.StoragePath, c.Filename);
                            if (rfname != null && File.Exists(rfname))
                            {
                                try
                                {
                                    File.Delete(rfname);
                                }
                                catch
                                {
                                    _logger.LogError("Unable to delete file {rfname}", rfname);
                                }
                            }
                            c.Filename = string.Empty;
                            c.IsDeleted = true;
                        }
                    }
                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
                }
                else
                {
                    // A remote source finished this chapter (or a storage one, when
                    // permanent copies may be replaced). Enforce
                    // "one downloaded file per chapter": if any OTHER source already
                    // holds it, keep the permanent (storage) copy when present — else
                    // keep this fresh one — and delete the rest. Prevents duplicate
                    // downloads from lingering when two sources race the same chapter.
                    var dupes = s.Sources
                        .Where(a => !a.IsUninstalled)
                        .SelectMany(a => a.Chapters.Select(c => (prov: a, chap: c)))
                        .Where(x => x.chap.Number == ch.Chapter.ParsedNumber
                            && !x.chap.IsDeleted && !string.IsNullOrEmpty(x.chap.Filename))
                        .ToList();
                    if (dupes.Count > 1)
                    {
                        // Winner: with priority upgrades enabled (server switch, then
                        // the owner's own; UserPriorityPrefsExtensions), the per-series
                        // source Priority decides (0 = top; ties → storage copy, then
                        // the copy that just finished). Otherwise the long-standing
                        // rule: a storage source's copy if one exists, else the row we
                        // just completed on this provider.
                        bool redownloadEnabled = await UserPriorityPrefsExtensions.RedownloadFromTopSourceAsync(_db, _settings, s.OwnerId, token).ConfigureAwait(false);
                        (SeriesProviderEntity prov, Models.Chapter chap) keep;
                        if (redownloadEnabled)
                        {
                            // A permanent copy is kept unless replacing it is allowed.
                            var pool = replacePermanent || !dupes.Any(x => x.prov.IsStorage)
                                ? dupes
                                : dupes.Where(x => x.prov.IsStorage).ToList();
                            keep = pool
                                .OrderBy(x => x.prov.Priority)
                                .ThenByDescending(x => x.prov.IsStorage)
                                .ThenByDescending(x => x.prov.Id == providerr.Id)
                                .First();
                        }
                        else
                        {
                            keep = dupes.FirstOrDefault(x => x.prov.IsStorage);
                            if (keep.prov == null)
                                keep = dupes.First(x => x.prov.Id == providerr.Id);
                        }

                        foreach (var (prov, c) in dupes)
                        {
                            if (ReferenceEquals(c, keep.chap)) continue;
                            _hashCache.DeleteChapterHash(s.StoragePath, c.Filename!);
                            string? rfname = appSettings.ResolveChapterFilePath(s.StoragePath, c.Filename);
                            if (rfname != null && File.Exists(rfname))
                            {
                                try { File.Delete(rfname); }
                                catch { _logger.LogError("Unable to delete duplicate file {rfname}", rfname); }
                            }
                            c.Filename = string.Empty;
                            c.IsDeleted = true;
                            _db.Touch(prov, a => a.Chapters);
                        }
                        await _db.SaveChangesAsync(token).ConfigureAwait(false);
                        _logger.LogInformation("Deduplicated chapter {Chapter} of {Series}: kept {Keep}, removed {Count} duplicate copy(ies).",
                            ch.Chapter.ParsedNumber, s.Title, keep.prov!.Provider, dupes.Count - 1);
                    }
                }

                await _stateService.SyncToRenzoJsonAsync(s.Id, token).ConfigureAwait(false);
                return true;
            }
        }

        /// <summary>
        /// Hard-links another user's archive of the same upload (same extension,
        /// same chapter URL) into this series' folder as <paramref name="zipFile"/>.
        /// Returns its page count, or null when there is none or the link fails
        /// (e.g. the two folders are on different disks): then it downloads as usual.
        /// </summary>
        private async Task<int?> LinkSharedCopyAsync(ChapterDownload ch, string zipFile, SettingsDto appSettings, CancellationToken token)
        {
            string? url = ch.Chapter.RealUrl;
            if (string.IsNullOrEmpty(url) || !OperatingSystem.IsLinux())
                return null;
            var mine = await _db.Series.AsNoTracking().Where(s => s.Id == ch.SeriesId)
                .Select(s => new { s.OwnerId, s.StoragePath }).FirstOrDefaultAsync(token).ConfigureAwait(false);
            string? mihonId = await _db.SeriesProviders.AsNoTracking().Where(a => a.Id == ch.SeriesProviderId)
                .Select(a => a.MihonProviderId).FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (mine == null || mihonId == null)
                return null;
            string? dir = appSettings.ResolveSeriesAbsolutePath(mine.StoragePath);
            string? dest = dir == null ? null : PathSafety.ContainedPath(dir, zipFile);
            if (dir == null || dest == null)
                return null;
            var others = await SharedCopySourcesAsync(_db, mihonId, ch.SeriesId, mine.OwnerId, token).ConfigureAwait(false);
            foreach (var o in others)
                foreach (Models.Chapter c in o.Chapters.Where(c => c.Url == url && !c.IsDeleted && !string.IsNullOrEmpty(c.Filename)))
                {
                    string? src = appSettings.ResolveChapterFilePath(o.StoragePath, c.Filename);
                    if (src == null || !File.Exists(src))
                        continue;
                    // The other row is another user's own record, and an add can name
                    // its chapters' files, so it could point this URL at a different
                    // archive. Only link one holding the page list just loaded for it.
                    int srcPages = ArchiveHelperService.GetImageFiles(src).Count;
                    if (srcPages == 0 || srcPages != ch.Pages.Count)
                        continue;
                    Directory.CreateDirectory(dir);
                    if (!HardLink.Replace(src, dest))
                    {
                        _logger.LogInformation("Could not link {Source} into {Dest}; downloading instead.", src, dest);
                        return null;
                    }
                    return srcPages;
                }
            return null;
        }

        /// <summary>
        /// Other users' rows of the same extension that a shared copy may come from:
        /// only accounts at this one's level or above. A user's rows are theirs to
        /// shape (an add names its chapters' files), so their file never goes into
        /// the owner's library.
        ///
        /// Never from an account holding a site login for the source: its copies
        /// may be chapters it paid for, and sites (EZmanga, 2026-12-31) ask that
        /// what one account unlocked is not read by others.
        /// </summary>
        internal static async Task<List<(List<Models.Chapter> Chapters, string StoragePath)>> SharedCopySourcesAsync(
            AppDbContext db, string mihonId, Guid seriesId, Guid ownerId, CancellationToken token)
        {
            UserLevel myLevel = await db.Users.AsNoTracking().Where(u => u.Id == ownerId)
                .Select(u => (UserLevel?)u.Level).FirstOrDefaultAsync(token).ConfigureAwait(false) ?? UserLevel.Owner;
            var rows = await db.SeriesProviders.AsNoTracking()
                .Where(a => a.MihonProviderId == mihonId && a.SeriesId != seriesId)
                .Join(db.Series.Where(s => s.OwnerId != ownerId), a => a.SeriesId, s => s.Id, (a, s) => new { a.Chapters, s.StoragePath, s.OwnerId, a.Provider })
                .Where(x => !db.SiteCredentials.Any(c => c.UserId == x.OwnerId && c.Provider == x.Provider))
                .Join(db.Users.Where(u => u.Level >= myLevel), x => x.OwnerId, u => u.Id, (x, u) => new { x.Chapters, x.StoragePath })
                .ToListAsync(token).ConfigureAwait(false);
            return rows.Select(r => (r.Chapters, r.StoragePath)).ToList();
        }

        /// <summary>Set when the chapter was really saved (see DownloadChapterAsync).</summary>
        private sealed class Delivered
        {
            public bool Yes;
        }

        private async Task<JobResult> DownloadChapterCoreAsync(ChapterDownload ch, ProgressReporter reporter, CancellationToken token, Delivered delivered)
        {
            DownloadSummary downloadSummary;

            var appSettings = await _settings.GetSettingsAsync(token).ConfigureAwait(false);

            // A chapter queued on a source that has since been switched off, or
            // whose extension is gone, is not retried there: it moves to the next
            // enabled source now. It used to keep failing against the dead site
            // until its whole retry budget was spent — hours — before stepping
            // down, and with no other source it just kept failing.
            var sourceState = await _db.SeriesProviders.AsNoTracking()
                .Where(a => a.Id == ch.SeriesProviderId)
                .Select(a => new { a.IsDisabled, a.IsUninstalled, a.MihonProviderId })
                .FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (sourceState != null && (sourceState.IsDisabled || sourceState.IsUninstalled))
            {
                if (await TryStepDownToNextSourceAsync(ch, Left.Not, endOfLine: true, token).ConfigureAwait(false) is HandOff.Handed or HandOff.OnDisk)
                    return JobResult.Handled;
                _logger.LogInformation(
                    "Chapter {Chapter} of '{Title}' was queued on {Provider}, which is now disabled, and no other enabled source has it; dropping it until one does.",
                    ch.Chapter.ParsedNumber, ch.Title, ch.ProviderName);
                return JobResult.Failed;
            }

            // The source failed recently (SourceHealthService) and has not been
            // re-checked yet: hand the chapter on without asking it. Chapters
            // queued before the failure used to try it one by one, each proving
            // the same captcha again. With nowhere else to go it is tried anyway.
            // Not a chapter the user asked for from this very source.
            DateTime? steppedDownUntil = sourceState == null || ch.ForcedSource ? null
                : _health.SteppedDownUntil(ch.SeriesProviderId, sourceState.MihonProviderId ?? ch.MihonProviderId);
            if (steppedDownUntil != null)
            {
                switch (await TryStepDownToNextSourceAsync(ch, Left.Not, endOfLine: false, token).ConfigureAwait(false))
                {
                    case HandOff.Handed:
                        return JobResult.Handled;
                    case HandOff.Upgrade:
                        // A better copy of a chapter already on disk: it waits here
                        // for the re-check rather than being dropped (nobody else
                        // would ever queue it again), at no cost to its retries.
                        await PersistRescheduleAsync(ch, steppedDownUntil.Value, token).ConfigureAwait(false);
                        return JobResult.Handled;
                }
            }

            ISourceInterop src;
            try
            {
                if (ch.MihonProviderId == null)
                {
                    _logger.LogError("MihonProviderId is null for chapter {ParsedNumber} of series {SeriesTitle}", ch.Chapter.ParsedNumber, ch.Title);
                    return await RescheduleDownloadAsync(ch, token).ConfigureAwait(false);
                }
                // The series owner's sidecar: their site logins download their paid chapters, nobody else's.
                Guid seriesOwner = await _db.Series.AsNoTracking().Where(s => s.Id == ch.SeriesId)
                    .Select(s => s.OwnerId).FirstOrDefaultAsync(token).ConfigureAwait(false);
                src = await _mihon.SourceFromProviderIdAsync(ch.MihonProviderId, seriesOwner, token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to get DownloadChapter from {mihonProviderId}", ch.MihonProviderId);
                return await RescheduleDownloadAsync(ch, token).ConfigureAwait(false);
            }
            if (src==null)
            {
                _logger.LogError("Source for provider ID {ProviderId} not found when downloading chapter {ParsedNumber} of series {SeriesTitle}",
                    ch.MihonProviderId, ch.Chapter.ParsedNumber, ch.Title);
                return await RescheduleDownloadAsync(ch, token).ConfigureAwait(false);
            }
            string provider = src.Name + "(" + src.Language + ")";
            try
            {
                // Bounded: an extension call into the sidecar can otherwise block
                // forever (no exception, nothing logged) and permanently leak this
                // download's concurrency slot — see SourceTimeout's doc comment.
                // A paid chapter announces itself by throwing here; keep the
                // exception so it can be told apart from a transient failure.
                Exception? pageFailure = null;
                List<Page>? pages = await _mihon.MihonErrorWrapperAsync(
                                () => SourceTimeout.RunAsync(ct => src.GetPagesAsync(ch.Chapter, ct), token),
                                e => pageFailure = e,
                                "Unable to get Pages from Chapter {ParsedNumber}, Series {Title} from {provider}", ch.Chapter.ParsedNumber, ch.Title, provider).ConfigureAwait(false);
                // The extension says this chapter reference is stale. Jobs carry
                // the chapter as it was listed when they were queued — in some
                // cases July — and an extension update can change what that
                // reference must contain (AllManga 1.6.x: "Refresh Chapter List",
                // or an NPE on a memo field it now expects). Retrying the same
                // stale reference can never work; fetch the source's current
                // listing once, take this chapter from it, and try again. The
                // reschedule below persists the fresh reference either way.
                // The stale reference could not be refreshed (the chapter is not in
                // the live listing, as for a coin-gated one): our reference is the
                // problem, not the source, so it is not held against the source.
                bool staleUnresolved = false;
                if (pages == null && IsStaleChapterError(pageFailure))
                {
                    ParsedChapter? fresh = await RefreshChapterReferenceAsync(src, ch, provider, token).ConfigureAwait(false);
                    staleUnresolved = fresh == null;
                    if (fresh != null)
                    {
                        _logger.LogInformation("Refreshed the stale chapter reference for chapter {Chapter} of '{Title}' from {Provider}; retrying.",
                            ch.Chapter.ParsedNumber, ch.Title, provider);
                        ch.Chapter = fresh;
                        pageFailure = null;
                        pages = await _mihon.MihonErrorWrapperAsync(
                                    () => SourceTimeout.RunAsync(ct => src.GetPagesAsync(ch.Chapter, ct), token),
                                    e => pageFailure = e,
                                    "Unable to get Pages from Chapter {ParsedNumber}, Series {Title} from {provider}", ch.Chapter.ParsedNumber, ch.Title, provider).ConfigureAwait(false);
                    }
                }

                // A coin-gated chapter the user already bought yields nothing here:
                // on the Astro/"vcomics" platform the paid pages are never in the
                // HTML the extension reads, even for the purchaser. Ask the site's
                // own authenticated content endpoint before giving up. Returns null
                // unless the session really owns it, so nothing unpaid slips through.
                if (pages == null || pages.Count == 0)
                {
                    Guid owner = await _db.Series.AsNoTracking().Where(s => s.Id == ch.SeriesId)
                        .Select(s => s.OwnerId).FirstOrDefaultAsync(token).ConfigureAwait(false);
                    List<Page>? owned = await _vcomics
                        .TryGetPurchasedPagesAsync(owner, ch.Chapter?.RealUrl ?? ch.Chapter?.Url, token).ConfigureAwait(false);
                    if (owned is { Count: > 0 })
                        pages = owned;
                }

                // Paid/locked chapter: retrying can never succeed — no amount of
                // waiting buys it — and re-queuing every 30 minutes for days
                // fills the log with errors and burns a queue slot per chapter,
                // which reads as "this source is broken". Record the lock so the
                // UI shows it as purchasable and stop.
                if (pages == null && ModelExtensions.IsPurchaseError(pageFailure))
                {
                    // A lapsed site session throws the SAME purchase error as a
                    // genuinely unowned chapter — so a session that simply expired
                    // mid-download would permanently mark an OWNED chapter locked.
                    // Before giving up, if the series' owner holds a login for this
                    // source, do one rate-gated verified re-login and re-fetch once.
                    // The gate (per user+provider/minute) keeps a batch of locked
                    // chapters from each triggering a login. If it's really unowned,
                    // this fetch throws the same error again and we fall through to
                    // the lock exactly as before — no retry loop, no queue change.
                    if (reporter.OwnerId is Guid oid &&
                        await _siteAuth.EnsureLoggedInRateLimitedAsync(oid, src.Name, token).ConfigureAwait(false))
                    {
                        pageFailure = null;
                        pages = await _mihon.MihonErrorWrapperAsync(
                                    () => SourceTimeout.RunAsync(ct => src.GetPagesAsync(ch.Chapter, ct), token),
                                    e => pageFailure = e,
                                    "Unable to get Pages from Chapter {ParsedNumber}, Series {Title} from {provider}", ch.Chapter.ParsedNumber, ch.Title, provider).ConfigureAwait(false);
                    }

                    if (pages == null && ModelExtensions.IsPurchaseError(pageFailure))
                        return await LockedHereAsync(ch, provider, token).ConfigureAwait(false);
                }

                // A captcha (AllManga, Comix), a timeout or a second error in a row
                // steps the source down (SourceHealthService) and the chapter goes
                // to the next source now, instead of spending seven attempts here
                // first. With no other source it keeps its normal retry schedule,
                // so it still arrives once the source recovers.
                if (pages == null && staleUnresolved)
                    return await RescheduleDownloadAsync(ch, token).ConfigureAwait(false);
                // A plain error may be this upload, not the source: try its others.
                if (pages == null && SourceHealthService.Classify(pageFailure) == SourceFailureKind.Error
                    && await TryOtherUploadsAsync(src, ch, provider, p => p.Count > 0, token).ConfigureAwait(false) is { } other)
                {
                    ch.Chapter = other.Chapter;
                    pages = other.Pages;
                }
                if (pages==null)
                    return await FailOnSourceAsync(ch, SourceHealthService.Classify(pageFailure), token).ConfigureAwait(false);
                ch.Pages = pages;
                if (ch.Pages.Count == 0)
                {
                    // Zero pages with no error is the other shape of a paywall
                    // (the source withholds them rather than throwing).
                    if (ModelExtensions.IsLockedChapterName(ch.Chapter?.Name) ||
                        ModelExtensions.IsLockedChapterName(ch.Chapter?.ParsedName))
                        return await LockedHereAsync(ch, provider, token).ConfigureAwait(false);
                    if (await TryOtherUploadsAsync(src, ch, provider, p => p.Count > 0, token).ConfigureAwait(false) is { } nonEmpty)
                    {
                        ch.Chapter = nonEmpty.Chapter;
                        ch.Pages = nonEmpty.Pages;
                    }
                }
                if (ch.Pages.Count == 0)
                {
                    _logger.LogError("No pages found from source for provider {provider} when downloading chapter {ParsedNumber} of series {SeriesTitle}",
                        provider, ch.Chapter.ParsedNumber, ch.Title);
                    return await FailOnSourceAsync(ch, SourceFailureKind.Error, token).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error getting pages from source for provider ID {ProviderId} when downloading chapter {ParsedNumber} of series {SeriesTitle}",
                    ch.MihonProviderId, ch.Chapter.ParsedNumber, ch.Title);
                return await FailOnSourceAsync(ch, SourceHealthService.Classify(e), token).ConfigureAwait(false);
            }
            // A source can list a chapter with a single page — typically the
            // scanlator's own banner — and nothing above notices, because it is
            // neither an error nor zero pages. The chapter then downloads
            // "successfully" and the reader shows one advert where twenty pages
            // should be.
            //
            // Retrying that source cannot help: its listing is not flaky, it is
            // wrong. So hand the chapter straight to the next source in priority
            // order rather than spending a retry budget first.
            //
            // The reference is the series' OWN chapters, so this costs no extra
            // source calls: a page list a quarter the length of what this series
            // normally runs to is not a short chapter, it is a broken listing.
            // Genuinely short extras survive — six pages against a median of
            // twenty is above the threshold.
            //
            // The reference is THIS source's own history for the series, not every
            // source's: sources slice the same chapter differently. EZmanga stitches
            // a chapter into ~11 tall strips where MangaFire lists ~90 pages, and
            // judging EZmanga by MangaFire's count failed every chapter it had
            // (2026-11-13) and marked a working site "Not working". With no history
            // on this source the cross-source median still catches a lone banner,
            // but nothing subtler: a source that slices differently looks exactly
            // like a short one by page count alone.
            (int typical, bool ownHistory) = await TypicalPageCountAsync(ch.SeriesId, ch.SeriesProviderId, token).ConfigureAwait(false);
            int shortAt = ownHistory ? Math.Max(2, typical / 4) : Math.Min(2, typical / 4);
            // Another upload of it on this same source comes first.
            if (typical >= ShortChapterReferenceFloor && ch.Pages.Count <= shortAt
                && await TryOtherUploadsAsync(src, ch, provider, p => p.Count > shortAt, token).ConfigureAwait(false) is { } fuller)
            {
                ch.Chapter = fuller.Chapter;
                ch.Pages = fuller.Pages;
            }
            if (typical >= ShortChapterReferenceFloor && ch.Pages.Count <= shortAt)
            {
                _logger.LogWarning(
                    "Provider {Provider} listed only {Pages} page(s) for chapter {Chapter} of '{Title}', against a series typical of {Typical} — treating as an incomplete listing and trying the next source.",
                    provider, ch.Pages.Count, ch.Chapter.ParsedNumber, ch.Title, typical);
                _health.ReportFailure(ch.SeriesProviderId, ch.MihonProviderId, ch.ProviderName, ch.Title, SourceFailureKind.Error, ch.Chapter.ParsedNumber);
                switch (await TryStepDownToNextSourceAsync(ch, Left.Spent, endOfLine: true, token).ConfigureAwait(false))
                {
                    case HandOff.Handed:
                        return JobResult.Handled;
                    case HandOff.OnDisk:
                        await StampGiveUpAsync(ch, token, onlyThisSource: true).ConfigureAwait(false);
                        return JobResult.Handled;
                }
                // Nowhere else to go: a banner is still better than nothing, and
                // the chapter stays visibly short rather than silently absent.
                _logger.LogWarning(
                    "No other enabled source has chapter {Chapter} of '{Title}'; downloading the short listing anyway.",
                    ch.Chapter.ParsedNumber, ch.Title);
            }

            ch.PageCount = ch.Pages.Count;
            downloadSummary = ch.ToDownloadSummary();
            downloadSummary.PageCount = ch.PageCount;
            // Thumbnail is a raw source URL (e.g. a scanlator CDN link) at this
            // point — the same as everywhere else in the app, proxy it through our
            // cache into a /api/image/{key} path the browser can actually load.
            // Un-proxied source thumbnails routinely fail from the browser (hotlink
            // protection, missing referrer/cookies) — this is what broke the
            // Activity Dock's thumbnail.
            await _thumb.PopulateThumbsAsync(downloadSummary, "/api/image/", token).ConfigureAwait(false);
            string providerName = ch.ProviderName;
            if (ch.Scanlator != null)
                providerName += "-" + ch.Scanlator;

            string chapterName = "";
            chapterName = $"chapter {ch.Chapter.ParsedNumber.FormatDecimal()} ";

            string? rchap = null;
            if (!string.IsNullOrEmpty(ch.ChapterName))
            {
                string cc = ch.ChapterName.Trim().ToLowerInvariant();
                if (!cc.Contains("ch.") && !cc.Contains("chapter"))
                    rchap = ch.ChapterName.Trim();
            }

            decimal? maxChap = null;
            SeriesProviderEntity? p = await _db.SeriesProviders.Where(a => a.Id == ch.SeriesProviderId).AsNoTracking().FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (p != null)
                maxChap = p.Chapters.Max(c => c.Number);

            string zipFile = ArchiveHelperService.MakeFileNameSafe(ch.ProviderName, ch.Scanlator, ch.SeriesTitle, ch.Language, ch.Chapter.ParsedNumber, rchap, maxChap) + ".cbz";
            string message = $"Downloading ({providerName}) {ch.Title} {chapterName}...";
            reporter.Report(ProgressStatus.Started, 0, message, downloadSummary);

            // Another user already has this very upload (same source, same chapter
            // URL): hard-link their archive instead of downloading it again. Each
            // user keeps their own series row, file name and read state, and
            // deleting either copy leaves the other. Only after this user's own
            // page list loaded, so a chapter their session can't open isn't handed over.
            if (await LinkSharedCopyAsync(ch, zipFile, appSettings, token).ConfigureAwait(false) is int linkedPages)
            {
                if (!await RecordSavedChapterAsync(ch, zipFile, linkedPages, appSettings, token).ConfigureAwait(false))
                {
                    reporter.Report(ProgressStatus.Completed, 100, "", downloadSummary);
                    return JobResult.Failed;
                }
                await _cadenceService.RecalculateCadenceAsync(ch.SeriesId, token).ConfigureAwait(false);
                reporter.Report(ProgressStatus.Completed, 100, $"Downloading ({providerName}) {ch.Title} {chapterName}completed.", downloadSummary);
                _logger.LogInformation("Shared chapter {ChapterNumber} of series {SeriesTitle} from {ProviderName}: linked another user's copy, nothing downloaded.",
                    ch.Chapter.ParsedNumber, ch.Title, ch.ProviderName);
                return JobResult.Success;
            }

            float step = 100 / (float)(ch.PageCount);
            float acum = 0;
            int pagesWritten = 0;
            int imagePages = 0;
            // Prefixed with the source row's id: two series with the same title on
            // one source (two users following it) wrote the same temp file, and
            // one recorded a truncated archive as downloaded (review finding 32).
            // Not the archive's own name: that can already be close to the 255-byte limit.
            string tempZipPath = Path.Combine(_tempFolder, ch.SeriesProviderId.ToString("N") + "-" + ch.Chapter.ParsedNumber.FormatDecimal() + ".cbz");
            bool breaked = false;
            // Why the page that ended the chapter failed, for SourceHealthService.
            Exception? imageFailure = null;

            try
            {
                lock (_lock)
                {
                    if (!Directory.Exists(_tempFolder))
                        Directory.CreateDirectory(_tempFolder);
                }

                if (File.Exists(tempZipPath))
                    File.Delete(tempZipPath);

                using (var zipStream = File.OpenWrite(tempZipPath))
                {
                    await using (var zipWriter = await WriterFactory.OpenAsyncWriter(zipStream, ArchiveType.Zip, new ZipWriterOptions(CompressionType.None)).ConfigureAwait(false))
                    {
                        // Pages are fetched with a bounded look-ahead window instead of one
                        // at a time: a chapter is dozens-to-hundreds of independent HTTP
                        // GETs, and doing them serially made a big chapter take minutes of
                        // almost pure round-trip latency. The window caps how many requests
                        // are in flight (and therefore peak memory ≈ window × page size),
                        // while pages are still WRITTEN in order, so the archive is
                        // byte-for-byte what the serial path produced.
                        int window = Math.Clamp(appSettings.PagesInParallelPerChapter, 1, 16);
                        var throttle = new PageThrottle();
                        var inFlight = new Queue<(Page page, Task<ContentTypeStream?> task)>();
                        int nextToFetch = 0;

                        // Global memory ceiling shared by every concurrent download: the
                        // per-chapter window alone doesn't bound total memory, since many
                        // chapters run at once. A slot is taken BEFORE a fetch starts and
                        // returned once that page has been written and disposed, so held
                        // bytes can't exceed the configured budget. Snapshot the semaphore
                        // so a settings change mid-chapter can't unbalance our releases.
                        SemaphoreSlim memorySlots = PageMemoryBudget.Current;

                        // Bounded for the same reason as GetPagesAsync above — this is
                        // the call the 2026-07-30 pipeline-wide stall traced back to.
                        //
                        // Retried twice before the chapter is given up on: one
                        // dropped connection used to throw away every page
                        // already fetched (118 of them on a big Manganato
                        // chapter) and start again from page 1 thirty minutes
                        // later. A page that fails three times is a real failure.
                        //
                        // An HTTP 429 means the site is rate-limiting us, and the
                        // quick retries only made it worse (Comic Asura: 2,622 of
                        // them in a day, no chapter completed). Once one is seen,
                        // retries wait far longer and the rest of the chapter is
                        // fetched one page at a time.
                        async Task<ContentTypeStream?> Fetch(Page target)
                        {
                            // A page that timed out and then hit a restart on its retry
                            // failed because of the source: keep the source's failure.
                            Exception? sourceFailure = null;
                            for (int attempt = 0; ; attempt++)
                            {
                                Exception? failure = null;
                                ContentTypeStream? got = await _mihon.MihonErrorWrapperAsync(
                                    () => SourceTimeout.RunAsync(ct => src.GetPageImageAsync(target, ct), token),
                                    e => failure = e,
                                    "Unable to get Page {Page} from Chapter {Chapter}, Series {Title} from {provider}",
                                    target.Index + 1, ch.Chapter.ParsedNumber, ch.Title, provider).ConfigureAwait(false);
                                if (failure != null && SourceHealthService.Classify(failure) != SourceFailureKind.Transport)
                                    sourceFailure ??= failure;
                                if (got != null || attempt >= 2 || token.IsCancellationRequested)
                                {
                                    if (got == null)
                                        imageFailure ??= sourceFailure ?? failure;
                                    return got;
                                }
                                bool limited = failure?.Message.Contains("HTTP error 429", StringComparison.Ordinal) == true;
                                if (limited)
                                    throttle.Limited = true;
                                TimeSpan wait = limited
                                    ? TimeSpan.FromSeconds(attempt == 0 ? 15 : 45)
                                    : TimeSpan.FromSeconds(attempt == 0 ? 2 : 6);
                                await Task.Delay(wait, token).ConfigureAwait(false);
                            }
                        }

                        // Acquire first, then enqueue — if the wait is cancelled nothing is
                        // queued and no slot is held, keeping acquire/release balanced.
                        async Task<bool> QueueNextPageAsync()
                        {
                            if (nextToFetch >= ch.Pages.Count)
                                return false;
                            // Rate-limited: let the window drain to one page in
                            // flight. Nothing is skipped — nextToFetch only moves
                            // when a page is queued, and the loop below keeps
                            // calling this as pages complete.
                            if (throttle.Limited && inFlight.Count > 0)
                                return true;
                            await memorySlots.WaitAsync(token).ConfigureAwait(false);
                            Page queued = ch.Pages[nextToFetch++];
                            inFlight.Enqueue((queued, Fetch(queued)));
                            return true;
                        }

                        for (int i = 0; i < window; i++)
                        {
                            if (!await QueueNextPageAsync().ConfigureAwait(false))
                                break;
                        }

                        while (inFlight.Count > 0)
                        {
                            (Page pag, Task<ContentTypeStream?> task) = inFlight.Dequeue();
                            bool slotReturned = false;
                            try
                            {
                                int pageIndex = pag.Index;
                                ContentTypeStream? image = await task.ConfigureAwait(false);
                                if (image == null)
                                {
                                    memorySlots.Release();
                                    slotReturned = true;
                                    breaked = true;
                                    break;
                                }

                                using (image)
                                {
                                    (_, string? ext) = image.GetImageMimeTypeAndExtension();
                                    if (ext == null)
                                    {
                                        _logger.LogWarning("Page {Page} of chapter {ChapterNumber} of series {SeriesTitle} is not a valid image", pageIndex + 1, ch.Chapter.ParsedNumber, ch.Title);
                                        ext = ".unk";
                                    }
                                    else
                                        imagePages++;
                                    string fileName = ArchiveHelperService.MakeFileNameSafe(ch.ProviderName, ch.Scanlator, ch.SeriesTitle, ch.Language,
                                                ch.Chapter.ParsedNumber, ch.ChapterName, maxChap, pageIndex + 1, ch.PageCount) + ext;
                                    await zipWriter.WriteAsync(fileName, image).ConfigureAwait(false);
                                }
                                // The image is written and disposed — its memory is free.
                                memorySlots.Release();
                                slotReturned = true;

                                pagesWritten++;
                                acum += step;
                                message = $"Downloading ({providerName}) {ch.Title} {chapterName} {pageIndex}";
                                reporter.Report(ProgressStatus.InProgress, (int)acum, message, downloadSummary);

                                // Keep the window full as each page is consumed.
                                await QueueNextPageAsync().ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                if (!slotReturned)
                                    memorySlots.Release();
                                _logger.LogError("Failed to download page {Page} for chapter {ChapterNumber} of series {SeriesTitle}",
                                    pag.Index + 1, ch.Chapter.ParsedNumber, ch.Title);
                                breaked = true;
                                break;
                            }
                        }

                        // A failure abandons the chapter, so drain whatever is still in
                        // flight: dispose the streams and hand back their memory slots,
                        // otherwise both leak.
                        if (inFlight.Count > 0)
                        {
                            foreach ((_, Task<ContentTypeStream?> pending) in inFlight)
                            {
                                try { (await pending.ConfigureAwait(false))?.Dispose(); }
                                catch { /* already failing; nothing to salvage */ }
                                finally { memorySlots.Release(); }
                            }
                            inFlight.Clear();
                        }

                        if (pagesWritten == 0)
                        {
                            breaked = true;
                        }
                        // Every page came back as something other than an image
                        // (Philia once served its pages still encrypted). Saved, that
                        // archive counts as downloaded and can never be read, so the
                        // chapter only ever streams. Retry it instead.
                        else if (!breaked && imagePages == 0)
                        {
                            _logger.LogWarning("None of the {Pages} pages of chapter {ChapterNumber} of series {SeriesTitle} is an image; not saving it",
                                pagesWritten, ch.Chapter.ParsedNumber, ch.Title);
                            breaked = true;
                        }

                        if (!breaked)
                        {
                            using (Stream comicInfo = ArchiveHelperService.CreateComicInfo(ch, pagesWritten).ToStream())
                            {
                                ((ZipWriter)zipWriter).Write("ComicInfo.xml", comicInfo, new ZipWriterEntryOptions { CompressionType = CompressionType.Deflate, ModificationDateTime = DateTime.Now });
                            }
                        }
                    }
                }

                if (breaked)
                {
                    try
                    {
                        File.Delete(tempZipPath);
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(e, "Failed to delete temporary zip file {TempZipPath}", tempZipPath);
                    }
                    reporter.Report(ProgressStatus.Failed, (int)acum, message, downloadSummary);
                    return await FailOnSourceAsync(ch, SourceHealthService.Classify(imageFailure), token).ConfigureAwait(false);
                }

                // The job carries the folder from when it was queued. A series moved
                // since (the startup relocation) would get this chapter in its old,
                // abandoned folder while the DB points at the new one, so ask now.
                string? currentPath = await _db.Series.AsNoTracking().Where(s => s.Id == ch.SeriesId)
                    .Select(s => s.StoragePath).FirstOrDefaultAsync(token).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(currentPath))
                    ch.StoragePath = currentPath;
                // Contained: the folder and name come from stored data, and a path
                // that leaves the library is never created or written to.
                string? dirPath = appSettings.ResolveSeriesAbsolutePath(ch.StoragePath);
                string? finalPath = dirPath == null ? null : PathSafety.ContainedPath(dirPath, zipFile);
                if (dirPath == null || finalPath == null)
                {
                    _logger.LogError("Not saving chapter {Chapter} of {Series}: storage path {Path} is outside the library", ch.Chapter.ParsedNumber, ch.SeriesTitle, ch.StoragePath);
                    try { File.Delete(tempZipPath); } catch { }
                    reporter.Report(ProgressStatus.Failed, (int)acum, message, downloadSummary);
                    return JobResult.Failed;
                }
                if (!Directory.Exists(dirPath))
                    Directory.CreateDirectory(dirPath);

                try
                {
                    await Task.Run(() => File.Move(tempZipPath, finalPath, true), token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Failed to move downloaded file from {TempZipPath} to {FinalPath}", tempZipPath, finalPath);
                    reporter.Report(ProgressStatus.Failed, (int)acum, message, downloadSummary);
                    return await RescheduleDownloadAsync(ch, token).ConfigureAwait(false);
                }

                if (!await RecordSavedChapterAsync(ch, zipFile, pagesWritten, appSettings, token).ConfigureAwait(false))
                {
                    reporter.Report(ProgressStatus.Completed, 100, "", downloadSummary);
                    return JobResult.Failed;
                }

                // Recalculate release cadence after successful download
                await _cadenceService.RecalculateCadenceAsync(ch.SeriesId, token).ConfigureAwait(false);

                message = $"Downloading ({providerName}) {ch.Title} {chapterName} completed.";
                reporter.Report(ProgressStatus.Completed, 100, message, downloadSummary);
                _logger.LogInformation("Download Complete for chapter {ChapterNumber} of series {SeriesTitle} from provider {ProviderName}...", ch.Chapter.ParsedNumber, ch.Title, ch.ProviderName);
                _health.ReportSuccess(ch.SeriesProviderId, ch.MihonProviderId, ch.ProviderName, ch.Title, downloaded: true);
                _health.NoteDelivered(ch.ProviderName);
                delivered.Yes = true;
                return JobResult.Success;
            }
            catch (Exception e)
            {
                if (File.Exists(tempZipPath))
                {
                    try
                    {
                        File.Delete(tempZipPath);
                    }
                    catch
                    {
                    }
                }
                _logger.LogError(e, "Error downloading chapter {ParsedNumber} of series {SeriesTitle}: {Message}", ch.Chapter.ParsedNumber, ch.Title, e.Message);
                reporter.Report(ProgressStatus.Failed, (int)100, "Error downloading chapter", downloadSummary);
                return await RescheduleDownloadAsync(ch, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Manages error downloads by retrying or deleting them
        /// </summary>
        /// <param name="id">Download ID</param>
        /// <param name="action">Action to take</param>
        /// <param name="token">Cancellation token</param>
        public async Task ManageErrorDownloadAsync(Guid id, ErrorDownloadAction action, CancellationToken token = default)
        {
            EnqueueEntity? d = await _db.Queues.Where(a => a.Id == id && a.JobType == JobType.Download).AsNoTracking().FirstOrDefaultAsync(token).ConfigureAwait(false);
            if (d == null)
                return;

            if (action == ErrorDownloadAction.Retry)
            {
                if (string.IsNullOrEmpty(d.JobParameters))
                    return;
                ChapterDownload? ch = JsonSerializer.Deserialize<ChapterDownload>(d.JobParameters);
                if (ch == null)
                    return;
                ch.Retries = 0;
                await RescheduleDownloadAsync(ch, token);
                return;
            }

            if (action == ErrorDownloadAction.Delete)
            {
                EnqueueEntity delete = await _db.Queues.FirstAsync(a => a.Id == id, token).ConfigureAwait(false);
                _db.Queues.Remove(delete);
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Queues chapter downloads for a series provider
        /// </summary>
        /// <param name="serie">Series provider</param>
        /// <param name="chaps">Chapter downloads to queue</param>
        /// <param name="token">Cancellation token</param>
        /// <returns>Job result</returns>
        /// <param name="replaceWaiting">A user's own re-download: replaces a job waiting under the same key (JobManagementService.EnqueueJobAsync).</param>
        public async Task<JobResult> QueueChapterDownloadsAsync(SeriesProviderEntity serie, List<ChapterDownload> chaps, CancellationToken token = default,
            bool replaceWaiting = false, Priority priority = Priority.Normal)
        {
            string scanlator = string.Empty;
            if (!string.IsNullOrEmpty(serie.Scanlator) && serie.Scanlator != serie.Provider)
                scanlator = ":" + serie.Scanlator;

            if (chaps.Count == 0)
                _logger.LogInformation("Provider {Provider}:{Lang}{scanlator} does not have new Chapters for Series '{Title}'.", serie.Provider, serie.Language, scanlator, serie.Title);
            else
            {
                _logger.LogInformation("Provider {Provider}:{Lang}{scanlator} has {newCount} new Chapters for Series '{Title}'.", serie.Provider, serie.Language, scanlator, chaps.Count, serie.Title);

                foreach (ChapterDownload ch in chaps.OrderBy(a => a.Index))
                {
                    // Keyed by series+chapter NUMBER, not provider — the app's
                    // invariant is one downloaded file per chapter regardless of
                    // source (see the post-download dedup below), so a second
                    // source racing to queue the same not-yet-downloaded chapter
                    // must collapse onto the same job instead of downloading it
                    // twice. EnqueueJobAsIsAsync no-ops when a job with this key
                    // is already Waiting/Running, so whichever source enqueues
                    // first wins; the loser's queue attempt is silently skipped.
                    string key = $"{ch.SeriesId}|{ch.Chapter.ParsedNumber.FormatDecimal()}";
                    string groupKey = $"{ch.ProviderName}";
                    await _jobManagementService.EnqueueJobAsync(JobType.Download, ch, priority, key, groupKey, ch.SeriesId.ToString(), "Downloads", token, replaceWaiting).ConfigureAwait(false);
                }
            }
            return JobResult.Success;
        }

        /// <summary>
        /// Reschedules a failed download with retry logic
        /// </summary>
        /// <param name="download">Chapter download to reschedule</param>
        /// <param name="token">Cancellation token</param>
        /// <returns>Job result</returns>
        /// <summary>
        /// The provider's "continue after" point once a chapter has downloaded.
        ///
        /// It used to jump to the highest chapter the provider KNOWS. Chapters
        /// now enter the list at scan time, paid ones included, so one download
        /// put the point past every chapter still waiting (Philia: chapter 13
        /// downloads, the point lands on 31). A chapter unlocked or bought later
        /// then sat below it and was never queued. It now stops below the lowest
        /// chapter above the old point that is still not downloaded.
        /// </summary>
        internal static decimal? AdvanceCutoff(SeriesProviderEntity p)
        {
            decimal? old = p.ContinueAfterChapter;
            List<Models.Chapter> live = p.Chapters.Where(c => c.Number != null && !c.IsDeleted).ToList();
            decimal? lowestPending = live
                .Where(c => string.IsNullOrEmpty(c.Filename) && (old == null || c.Number > old))
                .Min(c => c.Number);
            decimal? reached = live
                .Where(c => !string.IsNullOrEmpty(c.Filename) && (lowestPending == null || c.Number < lowestPending))
                .MaxNull(c => c.Number);
            if (reached == null)
                return old;
            return old == null || reached > old ? reached : old;
        }

        /// <summary>
        /// A chapter just proved owned on one source: clear the paid flag on the
        /// same chapter of the series' other sources too, or it still showed as
        /// paid there after "Check purchases". Only the flag, its backoff and the title's lock symbol;
        /// ShouldDownload is left alone, the owning source fetches it. Returns
        /// the rows it changed.
        /// </summary>
        internal static List<SeriesProviderEntity> UnlockOnOtherSources(IEnumerable<SeriesProviderEntity> sources, Guid ownerProviderId, decimal number)
        {
            List<SeriesProviderEntity> changed = [];
            foreach (SeriesProviderEntity p in sources.Where(p => p.Id != ownerProviderId))
            {
                bool any = false;
                foreach (Models.Chapter c in p.Chapters.Where(c => c.Number == number
                             && (c.IsLocked || c.Name != ModelExtensions.StripLockSymbol(c.Name))))
                {
                    c.IsLocked = false;
                    c.LockedCheckedAt = null;
                    c.Name = ModelExtensions.StripLockSymbol(c.Name);
                    any = true;
                }
                if (any) changed.Add(p);
            }
            return changed;
        }

        /// <summary>
        /// Flags a chapter as paid/locked and drops its download. Called when the
        /// source says the chapter must be purchased — a permanent condition, so
        /// the job completes rather than retrying until the retry budget runs out.
        /// </summary>
        private async Task<JobResult> MarkChapterLockedAsync(ChapterDownload download, string provider, CancellationToken token = default)
        {
            _logger.LogInformation(
                "Chapter {ChapterNumber} of series {SeriesTitle} is locked on {provider} (requires purchase) — not retrying.",
                download.Chapter.ParsedNumber, download.Title, provider);
            try
            {
                // Chapters live inside each provider's JSON column, so the flag is
                // set on the matching chapter of every provider row for this series
                // — the paywall belongs to the source, not to one queue entry.
                decimal number = download.Chapter.ParsedNumber;
                // Same series lock and fresh read as the completion path: both
                // write the whole chapter-list column.
                using var held = await _lock.LockAsync(download.SeriesId.ToString(), token).ConfigureAwait(false);
                List<SeriesProviderEntity> providers = await _db.SeriesProviders
                    .Where(p => p.SeriesId == download.SeriesId)
                    .ToListAsync(token).ConfigureAwait(false);
                foreach (SeriesProviderEntity fresh in providers)
                    await _db.Entry(fresh).ReloadAsync(token).ConfigureAwait(false);
                bool changed = false;
                foreach (SeriesProviderEntity provRow in providers)
                {
                    if (!string.Equals(provRow.Provider, download.ProviderName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    foreach (Models.Chapter c in provRow.Chapters.Where(c => c.Number == number))
                    {
                        // Stamp EVERY attempt, not only the first: the stamp is what
                        // paces the retries, so an already-locked chapter must have
                        // it refreshed or it would be re-attempted forever.
                        c.LockedCheckedAt = DateTime.UtcNow;
                        changed = true;
                        if (c.IsLocked)
                            continue;
                        c.IsLocked = true;
                        c.ShouldDownload = false;
                    }
                    if (changed)
                        _db.Entry(provRow).Property(p => p.Chapters).IsModified = true;
                }
                if (changed)
                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Could not flag chapter {ChapterNumber} of series {SeriesId} as locked.",
                    download.Chapter.ParsedNumber, download.SeriesId);
            }
            return JobResult.Success;
        }

        /// <summary>
        /// Marks a chapter that ran out of retries everywhere, on every source's
        /// row, so no source's scan queues it again until the backoff
        /// (DownloadsExtensions.GiveUpBackoff) is up. Returns the new count.
        /// </summary>
        /// <param name="onlyThisSource">Stamp only the chapter's row on the source it failed on (another source has it on disk).</param>
        private async Task<int> StampGiveUpAsync(ChapterDownload download, CancellationToken token, bool onlyThisSource = false)
        {
            int count = 1;
            try
            {
                decimal number = download.Chapter.ParsedNumber;
                // Same series lock and fresh read as the completion path.
                using var held = await _lock.LockAsync(download.SeriesId.ToString(), token).ConfigureAwait(false);
                List<SeriesProviderEntity> providers = await _db.SeriesProviders
                    .Where(p => p.SeriesId == download.SeriesId)
                    .ToListAsync(token).ConfigureAwait(false);
                foreach (SeriesProviderEntity fresh in providers)
                    await _db.Entry(fresh).ReloadAsync(token).ConfigureAwait(false);
                if (onlyThisSource)
                    providers = providers.Where(p => p.Id == download.SeriesProviderId).ToList();
                count = providers.SelectMany(p => p.Chapters).Where(c => c.Number == number)
                    .Select(c => c.GiveUpCount).DefaultIfEmpty(0).Max() + 1;
                DateTime now = DateTime.UtcNow;
                foreach (SeriesProviderEntity provRow in providers)
                {
                    bool changed = false;
                    foreach (Models.Chapter c in provRow.Chapters.Where(c => c.Number == number && string.IsNullOrEmpty(c.Filename)))
                    {
                        c.GaveUpAt = now;
                        c.GiveUpCount = count;
                        changed = true;
                    }
                    if (changed)
                        _db.Entry(provRow).Property(p => p.Chapters).IsModified = true;
                }
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Could not record that chapter {ChapterNumber} of series {SeriesId} was given up on.",
                    download.Chapter.ParsedNumber, download.SeriesId);
            }
            return count;
        }

        /// <summary>
        /// A source call for this chapter failed. Records it (SourceHealthService);
        /// when that steps the source down, the chapter goes to the next source
        /// now, otherwise it is retried here on the usual schedule.
        /// </summary>
        private async Task<JobResult> FailOnSourceAsync(ChapterDownload ch, SourceFailureKind kind, CancellationToken token)
        {
            if (kind == SourceFailureKind.Transport)
                return await RescheduleDownloadAsync(ch, token, transient: true).ConfigureAwait(false);
            bool down = _health.ReportFailure(ch.SeriesProviderId, ch.MihonProviderId, ch.ProviderName, ch.Title, kind, ch.Chapter.ParsedNumber);
            // A chapter the user asked for from this source keeps its retries here.
            if (down && !ch.ForcedSource
                && await TryStepDownToNextSourceAsync(ch, Left.Early, endOfLine: false, token).ConfigureAwait(false) == HandOff.Handed)
                return JobResult.Handled;
            return await RescheduleDownloadAsync(ch, token).ConfigureAwait(false);
        }

        /// <summary>
        /// The source said the chapter must be bought: try the next source that
        /// has it. Only handed-off chapters used to go on, so a chapter paid on
        /// the top source and free on another was never downloaded at all (Our
        /// Guild's Idol 68: EZmanga paid, Violet Scans free, retried on EZmanga
        /// for weeks). PickHandOff skips other paid copies it can't open.
        /// </summary>
        private async Task<JobResult> LockedHereAsync(ChapterDownload ch, string provider, CancellationToken token)
        {
            JobResult locked = await MarkChapterLockedAsync(ch, provider, token).ConfigureAwait(false);
            if (!ch.ForcedSource
                && await TryStepDownToNextSourceAsync(ch, Left.Spent, endOfLine: true, token).ConfigureAwait(false) is HandOff.Handed or HandOff.OnDisk)
                return JobResult.Handled;
            return locked;
        }

        /// <summary>
        /// Restart-shaped failures retried for free before they start costing
        /// real retries: about an hour at <see cref="TransientRetryDelay"/>.
        /// </summary>
        private const int MaxTransientRetries = 12;

        /// <summary>Short wait for a retry after our own plumbing failed, not the source.</summary>
        private static readonly TimeSpan TransientRetryDelay = TimeSpan.FromMinutes(5);

        /// <param name="transient">
        /// The extension runner restarted under the call (SourceFailureKind.Transport).
        /// That is not the source failing, so it costs no retry: 81 restarts in a
        /// day each took one from every chapter in flight, and seven of them were
        /// enough to push a healthy source's chapter onto the next source.
        /// </param>
        private async Task<JobResult> RescheduleDownloadAsync(ChapterDownload download, CancellationToken token = default, bool transient = false)
        {
            SettingsDto appSettings = await _settings.GetSettingsAsync(token).ConfigureAwait(false);
            // Past the cap it stays past it: every later one costs a real retry.
            if (transient && ++download.TransientRetries > MaxTransientRetries)
            {
                if (download.TransientRetries == MaxTransientRetries + 1)
                    _logger.LogWarning(
                        "Chapter {Chapter} of '{Title}' on {Provider} has failed {Count} times on what looks like an extension-runner restart; counting further ones as real failures.",
                        download.Chapter.ParsedNumber, download.Title, download.ProviderName, MaxTransientRetries);
                transient = false;
            }
            if (!transient)
                download.Retries++;
            // Same series+chapter-number key as QueueChapterDownloadsAsync — see there.
            string key = $"{download.SeriesId}|{download.Chapter.ParsedNumber.FormatDecimal()}";

            if (download.Retries > appSettings.ChapterDownloadFailRetries)
            {
                // This source is spent. Before giving up on the chapter, step down
                // to the next enabled source that has it: a chapter that is broken
                // on the top-priority source (missing pages, a dead CDN, a bad
                // upload) is usually fine on the next one, and the whole point of
                // downloading from a single chosen source is that the fallback is
                // a RESPONSE to failure rather than a race everyone runs up front.
                switch (await TryStepDownToNextSourceAsync(download, Left.Spent, endOfLine: true, token).ConfigureAwait(false))
                {
                    case HandOff.Handed:
                        return JobResult.Handled;
                    case HandOff.OnDisk:
                        // Another source has it, so the series is fine, but this
                        // source cannot fetch it: a storage source would queue it
                        // again on every scan for ever. Only this source holds back.
                        await StampGiveUpAsync(download, token, onlyThisSource: true).ConfigureAwait(false);
                        return JobResult.Handled;
                    case HandOff.Paused:
                        return JobResult.Failed; // nothing tried elsewhere: not a reason to hold it back
                    case HandOff.QueueFailed:
                        // There was a source to hand it to, the queuing just failed
                        // (its extension reloading): try the hand-off again later.
                        await PersistRescheduleAsync(download, DateTime.UtcNow.Add(appSettings.ChapterDownloadFailRetryTime), token).ConfigureAwait(false);
                        return JobResult.Handled;
                }

                int count = await StampGiveUpAsync(download, token).ConfigureAwait(false);
                _logger.LogWarning("Max retries reached for chapter {ChapterNumber} of series {SeriesTitle} from {ProviderName}, and no other enabled source has it. Giving up; scans leave it alone for {Backoff}.",
                    download.Chapter.ParsedNumber, download.Title, download.ProviderName, DownloadsExtensions.GiveUpBackoff(count));
                return JobResult.Failed;
            }

            DateTime nextTime = DateTime.UtcNow.Add(transient ? TransientRetryDelay : appSettings.ChapterDownloadFailRetryTime);
            await PersistRescheduleAsync(download, nextTime, token).ConfigureAwait(false);
            return JobResult.Handled;
        }

        /// <summary>
        /// Writes the job back for <paramref name="when"/>, on its own queue row.
        ///
        /// Not on the job's token: when the job's 20-minute deadline fired, that
        /// token is cancelled, and a cancelled write lost the retry count it was
        /// meant to save. A short limit of its own instead.
        /// </summary>
        private async Task PersistRescheduleAsync(ChapterDownload download, DateTime when, CancellationToken token)
        {
            using var write = CancellationTokenSource.CreateLinkedTokenSource(
                token.IsCancellationRequested ? CancellationToken.None : token);
            write.CancelAfter(TimeSpan.FromSeconds(30));
            // Same series+chapter-number key as QueueChapterDownloadsAsync — see there.
            string key = $"{download.SeriesId}|{download.Chapter.ParsedNumber.FormatDecimal()}";
            await _jobManagementService.ScheduleJobAsync(JobType.Download, download, when, "Downloads", key, $"{download.ProviderName}",
                download.SeriesId.ToString(), Priority.Normal, download.Retries, write.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// Hands a chapter its source could not deliver to the best other enabled
        /// source that holds it and has not failed recently, in the same priority
        /// order the initial choice used (TryStepDownToNextSourceAsync).
        ///
        /// This is the other half of "download from one source only". Choosing a
        /// single source up front is what stops the same chapter being fetched from
        /// four places at once; without a fallback it also means one bad upload on
        /// the top source — missing pages, a dead CDN — loses the chapter entirely.
        /// The chapter steps down only when the source it was given to has actually
        /// failed, so the extra download is paid for once, on demand, rather than
        /// speculatively. A copy already on disk is never deleted for it.
        /// </summary>
        /// <summary>
        /// Median page count across this series' already-downloaded chapters —
        /// what a chapter of this series normally runs to.
        ///
        /// Median, not mean: one 200-page omnibus or one banner-only chapter
        /// would drag an average far enough to make the check useless in the
        /// direction that matters.
        /// </summary>
        /// <summary>
        /// Median page count of the series' downloaded chapters from this source
        /// (ownHistory = true), or, when this source has too few, from all of the
        /// series' sources. 0 = too little history to judge.
        /// </summary>
        private async Task<(int Typical, bool OwnHistory)> TypicalPageCountAsync(Guid seriesId, Guid seriesProviderId, CancellationToken token)
        {
            try
            {
                List<SeriesProviderEntity> providers = await _db.SeriesProviders
                    .Where(p => p.SeriesId == seriesId)
                    .AsNoTracking()
                    .ToListAsync(token).ConfigureAwait(false);

                static List<int> Counts(IEnumerable<SeriesProviderEntity> ps) => ps
                    .SelectMany(p => p.Chapters)
                    .Where(c => !c.IsDeleted && !string.IsNullOrEmpty(c.Filename) && c.PageCount > 0)
                    .Select(c => c.PageCount!.Value)
                    .OrderBy(n => n)
                    .ToList();

                List<int> own = Counts(providers.Where(p => p.Id == seriesProviderId));
                if (own.Count >= ShortChapterMinSamples)
                    return (own[own.Count / 2], true);
                List<int> all = Counts(providers);
                if (all.Count < ShortChapterMinSamples)
                    return (0, false); // too little history to judge — never block on a guess
                return (all[all.Count / 2], false);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Could not compute a typical page count for series {SeriesId}.", seriesId);
                return (0, false);
            }
        }

        private enum HandOff
        {
            /// <summary>Queued on another source.</summary>
            Handed,
            /// <summary>Another source already has the chapter on disk; nothing to fetch.</summary>
            OnDisk,
            /// <summary>Early hand-off of a chapter another source already has on disk: a better copy, so it is kept, not handed on.</summary>
            Upgrade,
            /// <summary>No source left to hand it to.</summary>
            NoSource,
            /// <summary>There was one, but queuing it there failed.</summary>
            QueueFailed,
            /// <summary>The series is paused.</summary>
            Paused,
        }

        /// <summary>How the chapter is leaving its current source.</summary>
        private enum Left
        {
            /// <summary>It did not fail there: the source is stepped down because of other chapters, or switched off.</summary>
            Not,
            /// <summary>It failed there once and the source stepped down; its retries there are unused.</summary>
            Early,
            /// <summary>Its retries there are spent, or the source listed it short.</summary>
            Spent,
        }

        /// <summary>Providers the owner has a working site login for (paid copies count only there).</summary>
        private async Task<HashSet<string>> OwnerLoginProvidersAsync(Guid ownerId, CancellationToken token) =>
            (await _db.SiteCredentials.AsNoTracking()
                .Where(c => (c.Status == "ok" || c.Status == "manual_cookie") && (ownerId == Guid.Empty || c.UserId == ownerId))
                .Select(c => c.Provider)
                .ToListAsync(token).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);

        /// <param name="left">
        /// Spent: the source joins <see cref="ChapterDownload.TriedSourceIds"/> and
        /// is never handed back to. Early: it joins
        /// <see cref="ChapterDownload.LeftEarlySourceIds"/>, ranked with the
        /// stepped-down sources. Not: neither.
        /// </param>
        /// <param name="endOfLine">
        /// The alternative is giving up (retries spent, a short listing, a disabled
        /// source), so a stepped-down source may be picked, ranked last. Otherwise
        /// only a source that has not failed recently is.
        /// </param>
        private async Task<HandOff> TryStepDownToNextSourceAsync(ChapterDownload download, Left left, bool endOfLine, CancellationToken token)
        {
            decimal number = download.Chapter.ParsedNumber;

            Models.Database.SeriesEntity? series = await _db.Series.Include(s => s.Sources)
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == download.SeriesId, token).ConfigureAwait(false);
            if (series == null)
                return HandOff.NoSource;

            if (series.PauseDownloads)
                return HandOff.Paused; // pause is authoritative; do not quietly start elsewhere

            // An early hand-off of a chapter that some other source already has on
            // disk is a priority upgrade on its way to a better copy. Handing it on
            // can only end in "already on disk" and close the job, and nothing
            // would ever queue the upgrade again.
            if (!endOfLine && series.Sources.Any(sp => sp.Id != download.SeriesProviderId
                    && sp.Chapters.Any(c => c.Number == number && !c.IsDeleted && !string.IsNullOrEmpty(c.Filename))))
                return HandOff.Upgrade;

            List<Guid> tried = download.TriedSourceIds.ToList();
            List<Guid> leftEarly = download.LeftEarlySourceIds.ToList();
            if (left == Left.Spent)
            {
                if (!tried.Contains(download.SeriesProviderId))
                    tried.Add(download.SeriesProviderId);
                leftEarly.Remove(download.SeriesProviderId);
            }
            else if (left == Left.Early && !leftEarly.Contains(download.SeriesProviderId))
                leftEarly.Add(download.SeriesProviderId);

            // The best source that is not this one, has not already failed this
            // chapter, and (early on) has not failed recently itself
            // (DownloadSourceSelector.PickHandOff).
            //
            // This used to walk FORWARD only from the failed source's position,
            // carrying no state, because picking "the best source that is not the
            // one that just failed" bounced between the top two forever. The
            // chapter now carries the sources it failed on, which ends the bounce,
            // and the forward-only walk's own faults go with it: it skipped a
            // better source sitting ABOVE the failed one after a reorder, and gave
            // up with "no other enabled source has it" while one did (Caught by
            // the Villain: MangaFire, for two hours).
            HashSet<string> logins = await OwnerLoginProvidersAsync(series.OwnerId, token).ConfigureAwait(false);
            SeriesProviderEntity? next = DownloadSourceSelector.PickHandOff(series.Sources, number,
                p => p.Id == download.SeriesProviderId || tried.Contains(p.Id),
                p => _health.IsSteppedDown(p) || leftEarly.Contains(p.Id), allowSteppedDown: endOfLine, logins, DateTime.UtcNow);

            if (next == null)
                return HandOff.NoSource;

            _logger.LogInformation(
                "Chapter {ChapterNumber} of '{SeriesTitle}' failed on {Failed}; stepping down to the next enabled source {Next} (priority {Priority}).",
                number, download.Title, download.ProviderName, next.Provider, next.Priority);

            // RedownloadChapterAsync builds the job from the next source's stored
            // chapter row (keepExisting); the job refreshes a stale reference itself
            // if that source's URL has moved. Resolved through a scope because SeriesCommandService
            // depends on THIS service — taking it as a constructor dependency would
            // be a cycle.
            //
            // The chapter's queue row is the one THIS job is running under: the key
            // is series+chapter, the same one the re-queue below uses. Enqueue skips
            // a key that is still Running ("already running or waiting. Skipping..."),
            // so every step-down was silently dropped — and because the call still
            // reported Queued, the job then closed its row and the chapter was
            // queued NOWHERE until a later scan found it (165 skips in ten minutes
            // once retries were cut to 6). Releasing the row first lets the enqueue
            // reuse it for the new source; the job's own close-on-Handled only
            // touches a row that is still Running, so it leaves the new one alone.
            string rowKey = $"{JobType.Download}_{download.SeriesId}|{number.FormatDecimal()}";
            int released = await _db.Queues
                .Where(q => q.Key == rowKey && q.Status == QueueStatus.Running)
                .ExecuteUpdateAsync(u => u.SetProperty(q => q.Status, QueueStatus.Completed), token)
                .ConfigureAwait(false);

            Series.RedownloadResult result;
            try
            {
                using IServiceScope scope = _scopeFactory.CreateScope();
                var seriesCommand = scope.ServiceProvider.GetRequiredService<Series.SeriesCommandService>();
                result = await seriesCommand
                    .RedownloadChapterAsync(download.SeriesId, number, next.Id, token, keepExisting: true,
                        triedSourceIds: tried, leftEarlySourceIds: leftEarly).ConfigureAwait(false);
            }
            catch
            {
                await RestoreRunningRowAsync(rowKey, released).ConfigureAwait(false);
                throw;
            }

            if (result.Outcome == Series.RedownloadOutcome.AlreadyDownloaded)
            {
                _logger.LogInformation(
                    "Chapter {ChapterNumber} of '{SeriesTitle}' is already on disk from {Holder}; nothing to fetch.",
                    number, download.Title, result.SourceProviderName);
                return HandOff.OnDisk;
            }

            if (result.Outcome != Series.RedownloadOutcome.Queued)
            {
                // Not handed on after all: this job still owns its row.
                await RestoreRunningRowAsync(rowKey, released).ConfigureAwait(false);
                _logger.LogWarning(
                    "Step-down for chapter {ChapterNumber} of '{SeriesTitle}' to {Next} did not queue ({Outcome}).",
                    number, download.Title, next.Provider, result.Outcome);
                return result.Outcome == Series.RedownloadOutcome.Paused ? HandOff.Paused : HandOff.QueueFailed;
            }

            return HandOff.Handed;
        }

        /// <summary>
        /// Puts the job's row back to Running after a hand-off that did not happen.
        /// Only a row this hand-off released (still Completed): a scan that queued
        /// the key again meanwhile is left alone. StartedDate was never touched, so
        /// the job's own close and the stuck-job reclaim match it again.
        /// </summary>
        private async Task RestoreRunningRowAsync(string rowKey, int released)
        {
            if (released == 0)
                return;
            try
            {
                await _db.Queues
                    .Where(q => q.Key == rowKey && q.Status == QueueStatus.Completed)
                    .ExecuteUpdateAsync(u => u.SetProperty(q => q.Status, QueueStatus.Running), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Could not put queue row {Key} back to running.", rowKey);
            }
        }
    }
}
