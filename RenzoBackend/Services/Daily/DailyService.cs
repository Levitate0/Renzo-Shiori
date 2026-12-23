using RenzoBackend.Data;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Jobs.Models;
using RenzoBackend.Services.Settings;
using Microsoft.EntityFrameworkCore;
using RenzoBackend.Extensions;

namespace RenzoBackend.Services.Daily
{
    public class DailyService
    {
        private readonly AppDbContext _db;
        private readonly ILogger _logger;
        private readonly IConfiguration _configuration;
        private readonly Series.SeriesCommandService _series;
        private readonly SettingsService _settings;

        public DailyService(AppDbContext db, ILogger<DailyService> logger, IConfiguration configuration, Series.SeriesCommandService series,
            SettingsService settings)
        {
            _db = db;
            _series = series;
            _settings = settings;
            _logger = logger;
            _configuration = configuration;
  
        }

        public async Task<JobResult> ExecuteAsync(JobInfo _, CancellationToken token = default)
        {
            _logger.LogInformation("Starting daily maintenance tasks...");
            await CreateBackupAsync(token).ConfigureAwait(false);
            await CleanupOldCompletedEnqueueAsync(token).ConfigureAwait(false);
            await RefreshQueryPlannerStatisticsAsync(token).ConfigureAwait(false);
            await RequeueUnlockedChaptersAsync(token).ConfigureAwait(false);
            await QueueMissedPriorityUpgradesAsync(token).ConfigureAwait(false);
            _logger.LogInformation("Daily maintenance tasks completed.");
            return JobResult.Success;

        }

        /// <summary>
        /// Puts unlocked-but-never-queued chapters back in line for download.
        ///
        /// A coin-gated chapter is created with ShouldDownload = false, on purpose.
        /// When it later becomes free — or is purchased — the unlock path clears
        /// IsLocked; before this existed, nothing ever set ShouldDownload back, so
        /// the chapter stayed readable and permanently un-downloaded. 313 chapters
        /// were sitting in that state when this was written.
        ///
        /// The unlock path now handles this as it happens; this sweep exists for
        /// the ones already stranded, and for any unlock that happens somewhere
        /// that does not go through it.
        ///
        /// The test is the same one every writer of the flag uses: wanted unless
        /// it sits below the provider's cutoff. Chapters that are still locked, or
        /// already downloaded, are left alone — so this cannot resurrect anything
        /// the user deliberately skipped by moving that cutoff.
        /// </summary>
        public async Task RequeueUnlockedChaptersAsync(CancellationToken token = default)
        {
            try
            {
                // Untracked, attaching only the sources it changes: tracking
                // every source snapshotted every chapter list in the library to
                // write a handful of them.
                List<Models.Database.SeriesProviderEntity> providers =
                    await _db.SeriesProviders.AsNoTracking().ToListAsync(token).ConfigureAwait(false);

                int requeued = 0;
                foreach (Models.Database.SeriesProviderEntity provider in providers)
                {
                    bool touched = false;
                    foreach (Models.Chapter chapter in provider.Chapters)
                    {
                        if (chapter.IsDeleted || chapter.IsLocked || chapter.ShouldDownload)
                            continue;
                        if (!string.IsNullOrEmpty(chapter.Filename))
                            continue;
                        if (provider.ContinueAfterChapter != null && provider.ContinueAfterChapter >= chapter.Number)
                            continue;

                        chapter.ShouldDownload = true;
                        touched = true;
                        requeued++;
                    }
                    if (touched)
                    {
                        _db.SeriesProviders.Attach(provider);
                        _db.Touch(provider, x => x.Chapters);
                    }
                }

                if (requeued > 0)
                {
                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
                    _logger.LogInformation("Queued {Count} unlocked chapter(s) that had never been marked for download.", requeued);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to re-queue unlocked chapters.");
            }
        }

        /// <summary>
        /// Upgrades the scans don't see. A scan only upgrades a chapter it finds for
        /// the first time, so one listed paid on the preferred source, downloaded
        /// from a lower one, then made free there (EZmanga, Violet Scans) kept the
        /// lower copy forever: 484 such chapters on 2026-12-23. The per-series pass
        /// checks the owner's setting and every lock itself.
        /// </summary>
        private const int UpgradesPerSourcePerDay = 50;

        public async Task QueueMissedPriorityUpgradesAsync(CancellationToken token = default)
        {
            try
            {
                // Automatic, so it stops with "Auto-download new chapters" like the scan's upgrades.
                if (!(await _settings.GetSettingsAsync(token).ConfigureAwait(false)).AutoDownloadNewChapters)
                    return;
                List<Guid> ids = await _db.Series.AsNoTracking().Where(s => !s.PauseDownloads)
                    .Select(s => s.Id).ToListAsync(token).ConfigureAwait(false);
                int queued = 0;
                // Low priority and a daily cap per source: the first pass found
                // thousands, which would have held back new chapters for days.
                var budget = new Dictionary<string, int>();
                foreach (string p in await _db.SeriesProviders.AsNoTracking().Select(p => p.Provider).Distinct().ToListAsync(token).ConfigureAwait(false))
                    budget[p] = UpgradesPerSourcePerDay;
                foreach (Guid id in ids)
                {
                    try
                    {
                        queued += await _series.QueuePriorityUpgradesAsync(id, token, budget).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        _logger.LogWarning(e, "Priority upgrades failed for series {SeriesId}; continuing.", id);
                    }
                    _db.ChangeTracker.Clear(); // every series' chapter lists would stay loaded otherwise
                }
                if (queued > 0)
                    _logger.LogInformation("Queued {Count} priority upgrade(s) the scans had missed.", queued);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "Failed to queue missed priority upgrades.");
            }
        }

        /// <summary>
        /// Re-analyses tables whose query-planner statistics have gone stale.
        ///
        /// Startup does this too, but this server runs for weeks at a time and the
        /// catalogue grows the whole while — statistics that were right on Monday
        /// describe a much smaller table by Friday. When they drift far enough the
        /// planner picks the wrong index for the Browse feed and sorts the entire
        /// LatestSeries table in a temp B-tree to return one page: measured at
        /// 2.385s per page on a 560k-row catalogue, against 0.0006s with current
        /// statistics. That is slow enough for the client to give up, which is what
        /// made Browse return 500.
        ///
        /// analysis_limit samples instead of reading every index entry, and
        /// PRAGMA optimize only re-analyses what has actually changed, so this is
        /// milliseconds in the normal case.
        /// </summary>
        public async Task RefreshQueryPlannerStatisticsAsync(CancellationToken token = default)
        {
            try
            {
                await _db.Database.ExecuteSqlRawAsync("PRAGMA analysis_limit=1000;", token).ConfigureAwait(false);
                await _db.Database.ExecuteSqlRawAsync("PRAGMA optimize;", token).ConfigureAwait(false);
                _logger.LogInformation("Refreshed SQLite query-planner statistics.");
            }
            catch (Exception e)
            {
                // Stale statistics make queries slow, never wrong.
                _logger.LogWarning(e, "Failed to refresh SQLite query-planner statistics.");
            }
        }

        public async Task CreateBackupAsync(CancellationToken token = default)
        {
            string backupDirectory = Path.Combine(_configuration["runtimeDirectory"]!, "Backups");
            if (!Directory.Exists(backupDirectory))
            {
                try
                {
                    Directory.CreateDirectory(backupDirectory);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Failed to create backup directory at {BackupDirectory}", backupDirectory);
                    return;
                }
            }
            // Weekly, not daily. Each backup is a full VACUUM copy of the whole
            // database — this one grew 2.1GB -> 4.3GB in three weeks — so a daily
            // cadence multiplied by the old 31-file retention trended toward ~130GB
            // of backups for a library that is itself a fraction of that.
            //
            // The gate lives here rather than on the job because the daily run also
            // does queue cleanup, which should keep running every day.
            var existing = Directory.GetFiles(backupDirectory, "backup-*.db")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            FileInfo? newest = existing.FirstOrDefault();
            if (newest != null && DateTime.UtcNow - newest.LastWriteTimeUtc < TimeSpan.FromDays(7))
            {
                _logger.LogInformation(
                    "Skipping backup: the most recent one ({Name}) is {Age:F1} day(s) old; backups run weekly.",
                    newest.Name, (DateTime.UtcNow - newest.LastWriteTimeUtc).TotalDays);
                return;
            }

            var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            var backupPath = Path.Combine(backupDirectory, $"backup-{timestamp}.db");
            string sqlCommand = $"VACUUM INTO '{backupPath.Replace("'", "''")}'";
            await _db.Database.ExecuteSqlRawAsync(sqlCommand, token).ConfigureAwait(false);
            _logger.LogInformation("SQLite backup created at {backupPath}", backupPath);

            // Keep only the newest backup — the previous week's is purged once this
            // week's exists.
            //
            // Deliberately AFTER the VACUUM above has completed: purging first would
            // leave a window with no backup at all, and if the new one then failed
            // there would be nothing to fall back on. The write is verified below
            // before anything is deleted, for the same reason.
            try
            {
                var written = new FileInfo(backupPath);
                if (!written.Exists || written.Length == 0)
                {
                    _logger.LogWarning(
                        "Backup at {Path} is missing or empty — keeping older backups rather than purging.", backupPath);
                    return;
                }

                var backupFiles = Directory.GetFiles(backupDirectory, "backup-*.db")
                    .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
                    .ToList();

                if (backupFiles.Count > 1)
                {
                    var toDelete = backupFiles.Skip(1);
                    foreach (var file in toDelete)
                    {
                        try
                        {
                            File.Delete(file);
                            _logger.LogInformation("Deleted old backup file: {BackupFile}", file);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to delete old backup file: {BackupFile}", file);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cleanup old backup files in {BackupDirectory}", backupDirectory);
            }
        }
        public async Task<int> CleanupOldCompletedEnqueueAsync(CancellationToken token = default)
        {
            // Step 1: Get all completed items ordered by FinishedDate descending
            var completedItems = await _db.Queues
                .Where(q => q.Status == QueueStatus.Completed && q.FinishedDate != null)
                .OrderByDescending(q => q.FinishedDate)
                .ToListAsync(token)
                .ConfigureAwait(false);

            // Step 2: If there are <= 1000, do nothing
            if (completedItems.Count <= 1000)
                return 0;

            // Step 3: Find the cutoff date (6 months ago)
            var sixMonthsAgo = DateTime.UtcNow.AddMonths(-6);

            // Step 4: Find the 1000th most recent completed item
            var minKeepDate = completedItems.Count > 1000
                ? completedItems[999].FinishedDate!.Value
                : sixMonthsAgo;

            // Step 5: The cutoff is the later of sixMonthsAgo or the 1000th item's FinishedDate
            var cutoffDate = minKeepDate > sixMonthsAgo ? minKeepDate : sixMonthsAgo;

            // Step 6: Find items to delete (older than cutoff)
            var toDelete = completedItems
                .Where(q => q.FinishedDate < cutoffDate)
                .ToList();

            if (toDelete.Count == 0)
                return 0;

            _db.Queues.RemoveRange(toDelete);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            _logger.LogInformation("Deleted {Count} old completed Enqueue items (cutoff: {Cutoff})", toDelete.Count, cutoffDate);
            return toDelete.Count;
        }
    }
}
