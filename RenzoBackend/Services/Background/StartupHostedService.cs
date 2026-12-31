using RenzoBackend.Services.Auth;
using RenzoBackend.Data;
using RenzoBackend.Extensions;
using RenzoBackend.Migration;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Bridge;
using RenzoBackend.Services.Helpers;
using RenzoBackend.Services.Jobs;
using RenzoBackend.Services.Providers;
using RenzoBackend.Services.ReadState;
using RenzoBackend.Services.Settings;
using Microsoft.EntityFrameworkCore;
using Mihon.ExtensionsBridge.Core.Utilities;
using Mihon.ExtensionsBridge.Models.Abstractions;
using System.ComponentModel;

namespace RenzoBackend.Services.Background
{
    public class StartupHostedService : IHostedService, IDisposable
    {
        private readonly NouisanceFixer20ExtraLarge _fixes;
        private readonly ILogger<StartupHostedService> _logger;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly List<Task> _workerTasks = new();
        private CancellationTokenSource? _workerCts;
        private bool _disposed = false;

        public StartupHostedService(ILogger<StartupHostedService> logger, 
            IServiceScopeFactory scopeFactory,
            NouisanceFixer20ExtraLarge fixes,
            IConfiguration config)
        {
            _logger = logger;
            _scopeFactory = scopeFactory;
            _fixes = fixes;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                try
                {
                    // Use a timeout for disposal
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    StopAsync(cts.Token).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error during disposal of StartupHostedService");
                }
                _disposed = true;
                GC.SuppressFinalize(this);
            }
        }

        public async Task<bool> CheckStorageStatusAsync(AppDbContext db, SettingsDto settings, IHostApplicationLifetime lifetime, CancellationToken token = default)
        {

            Models.Database.SeriesEntity? series = await db.Series.AsNoTracking().OrderBy(a=>a.Id).FirstOrDefaultAsync(token).ConfigureAwait(false);

            bool hasArchiveFiles = ArchiveHelperService.ContainsArchiveFilesRecursive(settings.StorageFolder);
            if (!hasArchiveFiles && series!=null)
            {
                _logger.LogError("No archive files found in the storage folder. But database has content, shutting down...");
                lifetime.StopApplication();
                return false;
            }
            else if (hasArchiveFiles && series == null)
            {
                //We have archive files, but no series in the database, we start the wizard setup
                settings.IsWizardSetupComplete = false;
                settings.WizardSetupStepCompleted = 0;
            }
            else
            {
                // We have archive files and series in the database, or everything is empty, we can proceed
                settings.IsWizardSetupComplete = true;
                settings.WizardSetupStepCompleted = 0;
            }

            return true;
        }


        public async Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {

                using var scope = _scopeFactory.CreateScope();
                //Initialize Mihon Bridge
                var mihon = scope.ServiceProvider.GetRequiredService<IBridgeManager>();
                await mihon.InitializeAsync(cancellationToken);


              

                //Run migration if needed
                var migration = scope.ServiceProvider.GetRequiredService<MigrationService>();
                await migration.RunAsync(cancellationToken).ConfigureAwait(false);


                // Initialize other services
                var settingsService = scope.ServiceProvider.GetRequiredService<SettingsService>();
                var providerCacheService = scope.ServiceProvider.GetRequiredService<ProviderCacheService>();
                
                // Load settings
                SettingsDto settings = await settingsService.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
                settingsService.SetThreadSettings(settings);
                // Apply the per-host download concurrency now that the bridge (and its
                // shared OkHttp client) is up. Safe no-op if it can't be reached.
                mihon.SetMaxRequestsPerHost(settings.MaxRequestsPerHost);
                await settingsService.SetTimesSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
                AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);

                // Browse's 18+ check looks rows up by lower(Title) (case-insensitive
                // title match). A plain index on Title can't serve lower(Title), so
                // every Browse page scanned the whole LatestSeries table: 1.2s warm,
                // 20-35s cold on a 645k-row catalogue (measured 2026-11-13), which is
                // what made Browse spin and time out in Hub. An index on the
                // expression itself serves both forms EF emits for Contains. Created
                // here rather than in a migration so fresh installs (EnsureCreated,
                // migrations marked applied) get it too; IF NOT EXISTS makes it a
                // no-op after the first start.
                try
                {
                    await db.Database.ExecuteSqlRawAsync(
                        "CREATE INDEX IF NOT EXISTS \"IX_LatestSerie_TitleLower\" ON \"LatestSeries\" (lower(\"Title\"));",
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not create the lower(Title) index on LatestSeries; Browse will be slower.");
                }
                //await db.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout=5000;", cancellationToken).ConfigureAwait(false);

                // Keep the query planner's statistics current.
                //
                // Without sqlite_stat1 SQLite guesses selectivity, and on a big
                // LatestSeries it guesses catastrophically: for the Browse feed
                // ("newest first, restricted to enabled sources") it chose
                // IX_LatestSerie_MihonProviderId and then sorted EVERY matching row
                // in a temp B-tree to return forty. Measured on a real 560k-row
                // catalogue: 2.385s for one page, against 0.0006s once the planner
                // had stats and walked IX_LatestSerie_FetchDate instead. That is
                // what made Browse time out and answer 500 — the table had simply
                // grown past the point where the guess survived.
                //
                // analysis_limit samples rather than reading every index entry, so
                // this stays in the low hundreds of milliseconds even on a 6GB
                // database; PRAGMA optimize then re-analyses only the tables whose
                // statistics have actually gone stale, and is a no-op when none
                // have. Cheap enough to run on every start, which also means a
                // database restored or copied from elsewhere gets stats promptly.
                try
                {
                    await db.Database.ExecuteSqlRawAsync("PRAGMA analysis_limit=1000;", cancellationToken).ConfigureAwait(false);
                    await db.Database.ExecuteSqlRawAsync("PRAGMA optimize;", cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Stale statistics make queries slow, never wrong — so this is
                    // never worth failing a startup over.
                    _logger.LogWarning(ex, "Could not refresh SQLite query-planner statistics.");
                }
                await RepairWindowsUnsafeStoragePathsAsync(db, settings, cancellationToken).ConfigureAwait(false);
                // With sign-in on, an old two-word OPDS/MCP path no longer works
                // (finding 96), so it is replaced with a strong one the account
                // page shows. Each user re-copies their feed URL once.
                if (settings.AuthenticationEnabled)
                {
                    List<Models.Database.UserEntity> weak = (await db.Users.ToListAsync(cancellationToken).ConfigureAwait(false))
                        .Where(u => !OpdsPathGenerator.IsStrong(u.OpdsPath)).ToList();
                    if (weak.Count > 0)
                    {
                        var paths = scope.ServiceProvider.GetRequiredService<OpdsPathGenerator>();
                        foreach (Models.Database.UserEntity u in weak)
                            u.OpdsPath = await paths.GenerateUniquePathAsync().ConfigureAwait(false);
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                        _logger.LogWarning("Replaced the old short OPDS/MCP path of {Count} account(s) with a strong one; their feed URLs changed.", weak.Count);
                    }
                }
                // Count Browse's tags now, in the background, rather than on the
                // first Browse request (a full catalogue scan).
                scope.ServiceProvider.GetRequiredService<RenzoBackend.Services.Series.SeriesQueryService>().WarmBrowseTags();
                await _fixes.FixThumbnailsOfSeriesWithMissingThumbnailsAsync(cancellationToken).ConfigureAwait(false);

                // One-time backfill: per-user library separation. Every pre-existing
                // series (OwnerId still Guid.Empty from the AddSeriesOwnerId migration
                // default) becomes owned by the instance's Owner-level account — the
                // same account whose physical library files were moved into their own
                // "{Username}/" subdirectory under StorageFolder as part of this
                // rollout. Only runs the StoragePath prefix once the physical move is
                // confirmed on disk, so a redeploy without the move first leaves
                // everything working from its original location instead of 404ing.
                try
                {
                    List<Models.Database.SeriesEntity> unowned = await db.Series
                        .Where(s => s.OwnerId == Guid.Empty)
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                    if (unowned.Count > 0)
                    {
                        UserEntity? owner = await db.Users
                            .Where(u => u.Level == UserLevel.Owner)
                            .OrderBy(u => u.CreatedAt)
                            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                        if (owner != null)
                        {
                            string ownerDir = Path.Combine(settings.StorageFolder, owner.Username);
                            bool movedToOwnerDir = Directory.Exists(ownerDir) && Directory.EnumerateFileSystemEntries(ownerDir).Any();

                            int pathsFixed = 0;
                            foreach (Models.Database.SeriesEntity s in unowned)
                            {
                                s.OwnerId = owner.Id;
                                if (movedToOwnerDir &&
                                    !s.StoragePath.StartsWith(owner.Username + "/", StringComparison.OrdinalIgnoreCase) &&
                                    !s.StoragePath.Equals(owner.Username, StringComparison.OrdinalIgnoreCase))
                                {
                                    string prefixed = $"{owner.Username}/{s.StoragePath}";
                                    // Only rewrite if the archive folder actually exists at the new
                                    // nested location — otherwise leave StoragePath alone (unowned →
                                    // owned still happens) and log it for manual attention.
                                    if (Directory.Exists(Path.Combine(settings.StorageFolder, prefixed)))
                                    {
                                        s.StoragePath = prefixed;
                                        pathsFixed++;
                                    }
                                    else
                                    {
                                        _logger.LogWarning("Series {Title} ({Id}): expected files at {Path} after the library move but they weren't found — StoragePath left unchanged.",
                                            s.Title, s.Id, Path.Combine(settings.StorageFolder, prefixed));
                                    }
                                }
                            }
                            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                            _logger.LogInformation("Per-user library backfill: assigned {Count} series to {Owner}, updated {Fixed} storage path(s) for the moved library layout.",
                                unowned.Count, owner.Username, pathsFixed);
                        }
                        else
                        {
                            _logger.LogWarning("Per-user library backfill: {Count} series have no owner and no Owner-level account exists to assign them to.", unowned.Count);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Per-user library backfill failed");
                }

                // One-time backfill: per-user source visibility. Every EXISTING user
                // (as of this rollout) keeps seeing every currently-installed source,
                // so nobody's Search/Browse suddenly goes empty. Any user created
                // AFTER this point starts with zero enabled sources — they opt in
                // themselves, and installing a source going forward only auto-enables
                // it for whoever performed that install (see ProviderController).
                try
                {
                    bool alreadySeeded = await db.UserProviders.AnyAsync(cancellationToken).ConfigureAwait(false);
                    if (!alreadySeeded)
                    {
                        List<Guid> userIds = await db.Users.Select(u => u.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
                        List<string> providerIds = await db.Providers.Select(p => p.MihonProviderId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
                        if (userIds.Count > 0 && providerIds.Count > 0)
                        {
                            foreach (Guid uid in userIds)
                            {
                                foreach (string pid in providerIds)
                                {
                                    db.UserProviders.Add(new Models.Database.UserProviderEntity { Id = Guid.NewGuid(), UserId = uid, MihonProviderId = pid });
                                }
                            }
                            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                            _logger.LogInformation("Per-user source visibility backfill: enabled {ProviderCount} sources for {UserCount} existing user(s).",
                                providerIds.Count, userIds.Count);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Per-user source visibility backfill failed");
                }

                // A sideloaded source no one has enabled: sideloads before the
                // sideload enabled its sources for the person doing it (Baiheverse,
                // 2026-11-07) left the source installed but in nobody's list, so
                // search and Add Series never showed it. Enable it for everyone
                // who can sideload. Cheap and idempotent: once each one is in
                // someone's list this finds nothing.
                try
                {
                    List<string> orphaned = await db.Providers
                        .Where(p => p.SourceRepositoryId == "Local" && !p.IsDead &&
                                    !db.UserProviders.Any(u => u.MihonProviderId == p.MihonProviderId))
                        .Select(p => p.MihonProviderId).ToListAsync(cancellationToken).ConfigureAwait(false);
                    if (orphaned.Count > 0)
                    {
                        List<Guid> managers = await db.Users.Where(u => u.Level >= Models.Enums.UserLevel.Manager)
                            .Select(u => u.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
                        foreach (Guid uid in managers)
                            foreach (string pid in orphaned)
                                db.UserProviders.Add(new Models.Database.UserProviderEntity { Id = Guid.NewGuid(), UserId = uid, MihonProviderId = pid });
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                        _logger.LogInformation("Enabled {Count} sideloaded source(s) that no one had enabled, for {Users} manager(s).",
                            orphaned.Count, managers.Count);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Sideloaded source visibility repair failed");
                }

                // One-time (self-limiting) sweep: file every un-categorized series
                // into its category subfolder ({owner}/{Category}/{leaf}). Series
                // added before categorization — or title-only imports whose source
                // shipped no usable Type — otherwise sit loose at the library root.
                // Runs here, before the job workers start below, so no download is
                // writing into a folder while it's being moved. Best-effort category
                // via SeriesTypeClassifier (biased to Manga); the physical move +
                // DB + renzo.json stay in lockstep via SeriesRelocationService.
                // Converges: once nothing is un-categorized this is a single cheap
                // query on subsequent boots.
                try
                {
                    string[] categories = settings.Categories ?? [];
                    if (settings.CategorizedFolders && categories.Length > 0)
                    {
                        var relocator = scope.ServiceProvider.GetRequiredService<Series.SeriesRelocationService>();
                        List<Models.Database.SeriesEntity> allSeries = await db.Series
                            .Include(s => s.Sources)
                            .ToListAsync(cancellationToken).ConfigureAwait(false);

                        int filed = 0, skipped = 0;
                        foreach (Models.Database.SeriesEntity s in allSeries)
                        {
                            // Skip anything already living in a category folder.
                            if (Series.SeriesRelocationService.SplitPath(s.StoragePath, categories).category != null)
                                continue;
                            // Only move what is on disk. With storage not yet mounted every
                            // folder is "missing" and the relocator would repoint the row
                            // alone, leaving it aimed at an empty path (review finding 99).
                            if (settings.ResolveSeriesAbsolutePath(s.StoragePath) is not { } abs || !Directory.Exists(abs))
                            {
                                skipped++;
                                continue;
                            }

                            IEnumerable<string> providerNames = s.Sources
                                .Select(p => p.Provider)
                                .Where(p => !string.IsNullOrWhiteSpace(p))!;
                            string? category = Series.SeriesTypeClassifier.Classify(s.Genre, providerNames, categories);
                            if (string.IsNullOrEmpty(category))
                                continue;

                            var result = await relocator.RelocateToCategoryAsync(s.Id, category, cancellationToken)
                                .ConfigureAwait(false);
                            if (result.Moved) filed++;
                            else skipped++;
                        }
                        if (filed > 0 || skipped > 0)
                            _logger.LogInformation("Category sweep: filed {Filed} series into category folders ({Skipped} left in place / skipped).", filed, skipped);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Category folder sweep failed");
                }

                // Long-dead sign-in rows; nothing else ever removed them (review finding 74).
                try
                {
                    // Own scope: never share a DbContext with the startup work around it.
                    using IServiceScope sweepScope = _scopeFactory.CreateScope();
                    await sweepScope.ServiceProvider.GetRequiredService<Auth.RefreshSessionService>()
                        .SweepAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Refresh session sweep failed");
                }

                // In the background: it can take minutes on a big table and nothing waits on it.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using IServiceScope pruneScope = _scopeFactory.CreateScope();
                        await pruneScope.ServiceProvider.GetRequiredService<Images.ThumbCacheService>()
                            .PruneNeverFetchedAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Image key prune failed");
                    }
                    catch (OperationCanceledException) { }
                }, CancellationToken.None);

                // Fix: Ensure IsLocal = true for all providers without MihonProviderId that aren't Unknown
                List<SeriesProviderEntity> localProviderFixes = await db.SeriesProviders
                    .Where(a => string.IsNullOrEmpty(a.MihonProviderId) && !a.IsUnknown && !a.IsLocal)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                if (localProviderFixes.Count > 0)
                {
                    _logger.LogInformation("Fixing {Count} SeriesProviders with missing IsLocal flag", localProviderFixes.Count);
                    foreach (var p in localProviderFixes)
                        p.IsLocal = true;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                // Seed the per-series status source for existing libraries: the
                // permanent (storage) source becomes the status authority so the
                // series status stops following whichever source last synced. Only
                // series that don't already designate one are touched.
                try
                {
                    List<Guid> seriesWithStatus = await db.SeriesProviders
                        .Where(a => a.IsStatus)
                        .Select(a => a.SeriesId)
                        .Distinct()
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                    var haveStatus = new HashSet<Guid>(seriesWithStatus);

                    List<SeriesProviderEntity> candidates = await db.SeriesProviders
                        .Where(a => !a.IsUninstalled && !a.IsStatus)
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                    int seeded = 0;
                    foreach (var grp in candidates.GroupBy(a => a.SeriesId))
                    {
                        if (haveStatus.Contains(grp.Key))
                            continue;
                        var list = grp.ToList();
                        SeriesProviderEntity? pick = list.FirstOrDefault(a => a.IsStorage)
                            ?? list.FirstOrDefault(a => a.IsCover)
                            ?? list.FirstOrDefault(a => a.IsTitle)
                            ?? list.FirstOrDefault();
                        if (pick != null) { pick.IsStatus = true; seeded++; }
                    }
                    if (seeded > 0)
                    {
                        _logger.LogInformation("Seeded status source (permanent) for {Count} series", seeded);
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to seed per-series status sources");
                }

                // One-time: assign per-series provider Priority (0 = highest). Only series still on the
                // migration default (every provider Priority 0) are touched, so this runs once and never
                // clobbers a user's chosen order. Default rank preserves the previous storage-first
                // behavior: storage -> cover -> title -> then stable by provider name.
                try
                {
                    List<SeriesProviderEntity> allProvs = await db.SeriesProviders
                        .Where(a => !a.IsUninstalled)
                        .ToListAsync(cancellationToken).ConfigureAwait(false);
                    int ranked = 0;
                    foreach (var grp in allProvs.GroupBy(a => a.SeriesId))
                    {
                        var list = grp.ToList();
                        if (list.Count < 2) continue;                 // single provider: default 0 is fine
                        if (list.Any(a => a.Priority != 0)) continue;  // already prioritized
                        var ordered = list
                            .OrderByDescending(a => a.IsStorage)
                            .ThenByDescending(a => a.IsCover)
                            .ThenByDescending(a => a.IsTitle)
                            .ThenBy(a => a.Provider, StringComparer.OrdinalIgnoreCase)
                            .ThenBy(a => a.Id)
                            .ToList();
                        for (int i = 0; i < ordered.Count; i++) ordered[i].Priority = i;
                        ranked++;
                    }
                    if (ranked > 0)
                    {
                        _logger.LogInformation("Backfilled provider priority for {Count} multi-source series", ranked);
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to backfill per-series provider priority");
                }

                scope.ServiceProvider.GetRequiredService<ReadStateService>().PrefetchCache(await db.Series.ToListAsync(cancellationToken).ConfigureAwait(false));

                // Site logins live in each account's own sidecar (SidecarPool):
                // the pool learns who has them now, and an account's instance gets
                // its saved cookies back whenever it (re)starts.
                try
                {
                    var pool = scope.ServiceProvider.GetRequiredService<Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarPool>();
                    Guid ownerId = await db.Users.AsNoTracking().Where(u => u.Level == Models.Enums.UserLevel.Owner)
                        .OrderBy(u => u.CreatedAt).Select(u => u.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                    await pool.MoveSharedLoginsToAsync(ownerId, cancellationToken).ConfigureAwait(false);
                    IServiceScopeFactory factory = _scopeFactory;
                    pool.OnInstanceStarted = async userId =>
                    {
                        using IServiceScope s = factory.CreateScope();
                        await s.ServiceProvider.GetRequiredService<SiteAuth.SiteAuthService>()
                            .RestoreForUserAsync(userId).ConfigureAwait(false);
                    };
                    await scope.ServiceProvider.GetRequiredService<SiteAuth.SiteAuthService>()
                        .RestoreAllAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not restore site-login cookies at startup");
                }

                IHostApplicationLifetime lifetime = scope.ServiceProvider.GetRequiredService<IHostApplicationLifetime>();
                JobManagementService jobManagement = scope.ServiceProvider.GetRequiredService<JobManagementService>();
                _logger.LogInformation("Checking Storage folder Status...");
                bool save = await CheckStorageStatusAsync(db, settings, lifetime, cancellationToken).ConfigureAwait(false);
                if (save)
                    await settingsService.SaveSettingsAsync(settings, true, cancellationToken).ConfigureAwait(false);
                // Cache providers
                _logger.LogInformation("Syncing Mihon Extensions Preferences.");
                await providerCacheService.RefreshCacheAsync(false, cancellationToken).ConfigureAwait(false);
                var jobs = await jobManagement.GetRecurringJobsByTypeAsync(JobType.DailyUpdate, cancellationToken).ConfigureAwait(false);
                if (jobs.Count == 0)
                {
                    await jobManagement.ScheduleRecurringJobAsync(JobType.DailyUpdate, (string?)null,null, null,false, TimeSpan.FromDays(1),Priority.Normal, cancellationToken).ConfigureAwait(false);
                }
                // Schedule health status check job (runs every hour)
                var statusJobs = await jobManagement.GetRecurringJobsByTypeAsync(JobType.StatusCheck, cancellationToken).ConfigureAwait(false);
                if (statusJobs.Count == 0)
                {
                    await jobManagement.ScheduleRecurringJobAsync(JobType.StatusCheck, (string?)null, null, null, false, TimeSpan.FromHours(1), Priority.Normal, cancellationToken).ConfigureAwait(false);
                }

                // Schedule daily series verification job
                var verifyJobs = await jobManagement.GetRecurringJobsByTypeAsync(JobType.VerifyAllSeries, cancellationToken).ConfigureAwait(false);
                if (verifyJobs.Count == 0)
                {
                    _logger.LogInformation("Scheduling daily series verification job...");
                    await jobManagement.ScheduleRecurringJobAsync(JobType.VerifyAllSeries, (string?)null, null, null, false, TimeSpan.FromDays(1), Priority.Low, cancellationToken).ConfigureAwait(false);
                }

                // Schedule the rolling library scan (new-chapter check across the
                // whole library) at the user-set interval, clamped 3-12h.
                var scanJobs = await jobManagement.GetRecurringJobsByTypeAsync(JobType.LibraryScan, cancellationToken).ConfigureAwait(false);
                if (scanJobs.Count == 0)
                {
                    TimeSpan scanEvery = TimeSpan.FromHours(Math.Clamp(settings.LibraryScanIntervalHours, 3, 12));
                    _logger.LogInformation("Scheduling rolling library scan every {Hours}h...", scanEvery.TotalHours);
                    await jobManagement.ScheduleRecurringJobAsync(JobType.LibraryScan, (string?)null, null, null, false, scanEvery, Priority.Normal, cancellationToken).ConfigureAwait(false);
                }

                // Enqueue an immediate verification run at startup.
                // Use matching key "VerifyAllSeries" so the dedup check in EnqueueJobAsIsAsync
                // prevents a double-run if the scheduled job already enqueued one.
                _logger.LogWarning("Starting initial series integrity verification at startup. This may take a while depending on the library size and archive file sizes.");
                await jobManagement.EnqueueJobAsync(JobType.VerifyAllSeries, (string?)null, Priority.Low, "VerifyAllSeries", null, null, "Default", cancellationToken).ConfigureAwait(false);

                _workerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var workerToken = _workerCts.Token;
                _workerTasks.Add(StartWorker<JobQueueHostedService>(workerToken));
                _workerTasks.Add(StartWorker<JobScheduledHostedService>(workerToken));

                // Auto-categorize the library in the background (non-blocking) — one
                // MangaDex country-of-origin lookup per series, relocating only the
                // ones it can confidently place in a different bucket. Fixes the
                // "everything defaulted to Manga" problem without a manual trigger.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Let the initial verify/scan settle first.
                        await Task.Delay(TimeSpan.FromMinutes(1), workerToken).ConfigureAwait(false);
                        using var catScope = _scopeFactory.CreateScope();
                        var maint = catScope.ServiceProvider.GetRequiredService<Series.CategoryMaintenanceService>();
                        // Dry run: only LOG what it would re-file. Auto-moving existing
                        // folders on a MangaDex guess proved too error-prone; the owner
                        // applies real moves on demand via POST /api/serie/recategorize.
                        await maint.RecategorizeAllAsync(null, dryRun: true, workerToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { _logger.LogWarning(ex, "Startup auto-categorization pass failed"); }
                }, workerToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error starting Startup Hosted Service");
                throw;
            }
        }

        /// <summary>
        /// Renames series folders whose names contain characters Windows cannot put
        /// in a path, and repoints the database at the new name.
        ///
        /// Chapter FILES have always been safe: they go through
        /// InvalidPathCharacterMap, which swaps each illegal character for a
        /// lookalike (':' becomes U+0589, and so on). Series FOLDERS are safe too
        /// when BuildStoragePath names them — but a path adopted from a disk scan is
        /// taken exactly as found, so a folder created outside the app, or by an
        /// older version, keeps whatever it was called.
        ///
        /// On Linux that merely looks odd: a folder "Series: Subtitle" holding files
        /// named "Series։ Subtitle …". On Windows the folder cannot exist at all, so
        /// the library is unopenable there. Fixing it in the image rather than by
        /// hand is the point — anyone who already has such a folder gets it
        /// corrected on upgrade, including Windows users who would otherwise never
        /// get the library to load.
        ///
        /// Conservative by construction: runs only when storage is actually mounted,
        /// never overwrites an existing folder, and leaves the database alone
        /// whenever the rename does not happen. Doing nothing is always the safe
        /// outcome, so every failure path takes it.
        /// </summary>
        /// <summary>
        /// The smallest change that makes one path segment legal on Windows.
        ///
        /// Deliberately NOT MakeFolderNameSafe, which is the right transform for
        /// NAMING a new folder but too broad for renaming an existing one: it also
        /// trims leading spaces and collapses "..." to an ellipsis, neither of which
        /// Windows objects to. Renaming a user's library folder is worth doing to
        /// make the library openable; it is not worth doing for tidiness, and a dry
        /// run against a real library showed the broader transform moving a folder
        /// purely because its name began with a space.
        ///
        /// So: swap the characters Windows forbids, and drop TRAILING dots and
        /// spaces (Windows silently strips those, which turns the stored path into
        /// one that can never be matched). Nothing else.
        /// </summary>
        private static string WindowsSafeSegment(string segment)
        {
            string result = segment;
            foreach (KeyValuePair<string, string> kvp in FileSystemExtensions.InvalidPathCharacterMap)
                result = result.Replace(kvp.Key, kvp.Value);
            return result.TrimEnd(' ', '.');
        }

        private async Task RepairWindowsUnsafeStoragePathsAsync(AppDbContext db, SettingsDto settings, CancellationToken token)
        {
            try
            {
                // Same mount guard VerifyAllSeries uses: with storage absent every
                // path looks wrong, and renaming on that basis would be a mess to
                // undo.
                if (string.IsNullOrEmpty(settings.StorageFolder)
                    || !Directory.Exists(settings.StorageFolder)
                    || !Directory.EnumerateFileSystemEntries(settings.StorageFolder).Any())
                {
                    return;
                }

                List<SeriesEntity> all = await db.Series.ToListAsync(token).ConfigureAwait(false);
                int renamed = 0;
                int skipped = 0;

                foreach (SeriesEntity series in all)
                {
                    if (string.IsNullOrWhiteSpace(series.StoragePath))
                        continue;

                    // '/' separates segments and must survive; everything else in the
                    // map is illegal WITHIN a segment.
                    string[] parts = series.StoragePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    string safePath = string.Join('/', parts.Select(WindowsSafeSegment));
                    if (string.Equals(safePath, series.StoragePath, StringComparison.Ordinal))
                        continue;

                    string original = series.StoragePath;
                    string from = Path.Combine(settings.StorageFolder, original.SanitizeDirectory());
                    string to = Path.Combine(settings.StorageFolder, safePath.SanitizeDirectory());

                    if (!Directory.Exists(from))
                    {
                        // Nothing on disk under the old name. If the new name is
                        // already there, the move happened before and only the
                        // database lagged — just repoint it.
                        if (Directory.Exists(to))
                        {
                            series.StoragePath = safePath;
                            renamed++;
                        }
                        continue;
                    }

                    if (Directory.Exists(to))
                    {
                        // Both exist — merging two libraries is not something to
                        // attempt unattended.
                        _logger.LogWarning(
                            "Not renaming '{From}' to '{To}' for Windows compatibility: both folders exist. Merge them by hand, then restart.",
                            original, safePath);
                        skipped++;
                        continue;
                    }

                    try
                    {
                        string? parent = Path.GetDirectoryName(to);
                        if (!string.IsNullOrEmpty(parent))
                            Directory.CreateDirectory(parent);
                        Directory.Move(from, to);
                        series.StoragePath = safePath;
                        renamed++;
                        _logger.LogInformation(
                            "Renamed series folder for Windows compatibility: '{From}' -> '{To}'.", original, safePath);
                    }
                    catch (Exception ex)
                    {
                        // Leave the database pointing at the folder that still
                        // exists; the library keeps working exactly as it does now.
                        _logger.LogWarning(ex,
                            "Couldn't rename series folder '{From}' to '{To}'; leaving it as it is.", original, safePath);
                        skipped++;
                    }
                }

                if (renamed > 0)
                {
                    await db.SaveChangesAsync(token).ConfigureAwait(false);
                    _logger.LogInformation(
                        "Windows-safe path repair: {Renamed} series folder(s) renamed, {Skipped} left alone.",
                        renamed, skipped);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Windows-safe path repair failed; no folders were changed.");
            }
        }

        private Task StartWorker<TWorker>(CancellationToken workerToken) where TWorker : IWorkerService
        {
            var task = Task.Run(async () =>
            {
                using var scope = _scopeFactory.CreateScope();
                var worker = scope.ServiceProvider.GetRequiredService<TWorker>();
                try
                {
                    await worker.ExecuteAsync(workerToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Worker crashed");
                }
            });
            return task;
        }
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (_workerCts == null)
                return;

            _workerCts.Cancel();

            try
            {
                // Use a dedicated 30-second timeout independent of the host's cancellation token
                // so workers have time to drain in-flight work even if the host cancels early.
                await Task.WhenAll(_workerTasks).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                _logger.LogInformation("All background workers stopped gracefully.");
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Background workers did not stop within the 30-second shutdown timeout.");
            }
            catch (OperationCanceledException)
            {
                // Swallow: host is shutting down, some workers may have been cancelled
            }
            finally
            {
                _workerCts.Dispose();
                _workerCts = null;
                _workerTasks.Clear();
            }
        }
    }
}