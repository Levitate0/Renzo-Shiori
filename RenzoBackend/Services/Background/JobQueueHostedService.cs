using RenzoBackend.Data;
using RenzoBackend.Models.Database;
using RenzoBackend.Services.Jobs;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using RenzoBackend.Extensions;
using RenzoBackend.Services.Jobs.Models;
using RenzoBackend.Services.Jobs.Settings;
using RenzoBackend.Models.Enums;

namespace RenzoBackend.Services.Background
{
    public interface IWorkerService
    {
        Task ExecuteAsync(CancellationToken stoppingToken);
    }
    public class JobQueueHostedService : IWorkerService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<JobQueueHostedService> _logger;
        private readonly JobsSettings _settings;
        private readonly ConcurrentDictionary<JobQueues, ConcurrentDictionary<string, byte>> _runningJobs = new();

        /// <summary>Slots this process currently holds in a queue (the Engine panel's "in use").</summary>
        public int HeldSlots(JobQueues queue) =>
            _runningJobs.TryGetValue(queue, out var running) ? running.Count : 0;
        private readonly object _slotLock = new object();
        private readonly ConcurrentDictionary<Task, byte> _inFlightJobTasks = new(); // removed on completion: a bag kept every job task ever run
        // Rotates which GroupKey gets first pick of a queue's limited slots each tick.
        // Without this, when there are more distinct groups (providers) than
        // availableSlots, the group order feeding FairShareOrderBy is stable
        // (DB fetch order), so Take(availableSlots) always cuts off after the
        // same first few groups — every group past that point starves forever,
        // even though it has eligible Waiting jobs. Rotating the starting group
        // each tick guarantees every group eventually lands inside the window.
        private readonly ConcurrentDictionary<JobQueues, int> _groupRotation = new();

        /// <summary>Which series of a group goes first this round; see SeriesInReadingOrder.</summary>
        private readonly ConcurrentDictionary<string, int> _seriesRotation = new(StringComparer.Ordinal);

        /// <summary>
        /// Hard ceiling on a single job. Generous — a big chapter over a slow
        /// source is legitimately minutes — but finite, so a job that will never
        /// finish cannot hold its group's only slot indefinitely.
        /// </summary>
        internal static readonly TimeSpan MaxJobDuration = TimeSpan.FromMinutes(20);
        private static readonly TimeSpan ReclaimGrace = TimeSpan.FromMinutes(5);

        // Runs whose row and slot the reclaim took back: when such a run returns
        // late it must not free the slot or close the row of its own re-run.
        // shortcut: an orphan that never returns leaves one entry; fine at a few per day.
        private readonly ConcurrentDictionary<(Guid, DateTime), byte> _reclaimedRuns = new();

        public JobQueueHostedService(IServiceScopeFactory scopeFactory, ILogger<JobQueueHostedService> logger,
            JobsSettings settings)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _settings = settings;

            // Initialize running jobs tracking
            foreach (var queue in _settings.GetQueueSettings())
            {
                _runningJobs[queue.Name] = new ConcurrentDictionary<string, byte>();
            }
        }

        public async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Job Queue Service is starting");
            
            // Retried until it works: it ran once, outside the loop's try, so a
            // locked database at boot ended the worker for good and nothing was
            // ever processed until the next restart (review finding 98).
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var jobManagement = scope.ServiceProvider.GetRequiredService<JobManagementService>();
                    await jobManagement.StartupAsync(stoppingToken).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Job queue startup failed; retrying in 10 seconds.");
                    try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ProcessJobQueuesAsync(stoppingToken).ConfigureAwait(false);
                    await Task.Delay(_settings.QueuePollingInterval, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing job queues");
                }
            }

            _logger.LogInformation("Job Queue Service is stopping. Waiting for {Count} in-flight jobs to complete...", _inFlightJobTasks.Count);
            
            // Drain in-flight jobs with a bounded timeout to prevent shutdown hang
            try
            {
                await Task.WhenAll(_inFlightJobTasks.Keys).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                _logger.LogInformation("All in-flight jobs completed successfully.");
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Some in-flight jobs did not complete within the 30-second shutdown timeout.");
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown - some jobs were cancelled
            }
        }

        private async Task ProcessJobQueuesAsync(CancellationToken stoppingToken)
        {
            using var scope = _scopeFactory.CreateScope();
            var jobManagement = scope.ServiceProvider.GetRequiredService<JobManagementService>();

            foreach (var queueEntry in _settings.GetQueueSettings())
            {
                await ProcessQueueAsync(jobManagement, queueEntry, stoppingToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Frees the slot of a job that has been Running past the deadline.
        ///
        /// The deadline on the job task is not enough on its own, because
        /// cancellation is COOPERATIVE: a job blocked somewhere that never checks
        /// its token simply ignores it. Measured directly — twelve jobs sat at 24
        /// minutes against a 20-minute deadline without a single one being
        /// abandoned. A provider gets one download slot, so each of those blocked
        /// its source outright, and the only thing that ever cleared them was a
        /// restart (StartupAsync resets Running rows).
        ///
        /// So the ROW is reclaimed whether or not the task ever returns. The
        /// orphaned task may still be sitting there, but it is producing nothing;
        /// the worst case is one chapter downloaded twice, against a source that
        /// would otherwise be blocked indefinitely.
        /// </summary>
        private async Task ReclaimStuckJobsAsync(JobManagementService jobManagement, QueueSettings queueSettings,
            ConcurrentDictionary<string, byte> runningJobsInQueue, CancellationToken stoppingToken)
        {
            // Five minutes past the deadline: at exactly the deadline both fired
            // together and overwrote each other's row update (review finding
            // 97). The deadline's own failure path handles a job that honours
            // cancellation; this catches only the ones that don't.
            DateTime cutoff = DateTime.UtcNow - MaxJobDuration - ReclaimGrace;
            List<EnqueueEntity> stuck = await jobManagement.QueuedJobs
                .Where(j => j.Queue == queueSettings.Name.ToString()
                            && j.Status == QueueStatus.Running
                            && j.StartedDate != null
                            && j.StartedDate < cutoff)
                .ToListAsync(stoppingToken).ConfigureAwait(false);
            if (stuck.Count == 0)
                return;

            foreach (EnqueueEntity job in stuck)
            {
                if (job.StartedDate is { } started)
                    _reclaimedRuns.TryAdd((job.Id, started), 0);
                runningJobsInQueue.TryRemove(job.Id.ToString(), out _);
                await jobManagement.QueuedJobs.Where(j => j.Id == job.Id)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(j => j.Status, QueueStatus.Waiting)
                        .SetProperty(j => j.StartedDate, (DateTime?)null)
                        .SetProperty(j => j.RetryCount, job.RetryCount + 1)
                        // A short delay, so a job that wedges every time cannot
                        // spin the queue.
                        .SetProperty(j => j.ScheduledDate, DateTime.UtcNow.AddMinutes(5)),
                        stoppingToken).ConfigureAwait(false);
            }

            _logger.LogWarning(
                "Reclaimed {Count} job slot(s) in queue {Queue} held by jobs Running past {Minutes} minutes ({Groups}).",
                stuck.Count, queueSettings.Name, (MaxJobDuration + ReclaimGrace).TotalMinutes,
                string.Join(", ", stuck.Select(j => j.GroupKey).Distinct()));
        }

        private readonly ConcurrentDictionary<JobQueues, DateTime> _lastHealthLog = new();

        /// <summary>
        /// One line a minute per queue: slots held, the limit, and how many jobs
        /// the picker offered (-1 = never asked, the slots were full). The queue
        /// has stalled silently more than once; this is the line that tells a
        /// full slot table from an empty picker without attaching a debugger.
        /// </summary>
        private void LogQueueHealth(JobQueues queue, int held, int max, int offered)
        {
            DateTime now = DateTime.UtcNow;
            if (_lastHealthLog.TryGetValue(queue, out DateTime last) && now - last < TimeSpan.FromMinutes(1))
                return;
            _lastHealthLog[queue] = now;
            _logger.LogInformation("Queue {Queue}: {Held}/{Max} slots held, picker offered {Offered}.", queue, held, max, offered);
        }

        private async Task ProcessQueueAsync(JobManagementService jobManagement, QueueSettings queueSettings, 
            CancellationToken stoppingToken)
        {
            var queueName = queueSettings.Name;
            var runningJobsInQueue = _runningJobs.GetOrAdd(queueName, _ => new ConcurrentDictionary<string, byte>());

            // Before anything else, take back slots held by jobs that are never
            // going to finish — otherwise the checks below see a full queue.
            await ReclaimStuckJobsAsync(jobManagement, queueSettings, runningJobsInQueue, stoppingToken).ConfigureAwait(false);

            // Check available slots outside lock first (quick exit optimization)
            if (runningJobsInQueue.Count >= queueSettings.MaxThreads)
            {
                LogQueueHealth(queueName, runningJobsInQueue.Count, queueSettings.MaxThreads, -1);
                return;
            }

            var availableSlots = queueSettings.MaxThreads - runningJobsInQueue.Count;
            if (availableSlots <= 0)
                return;

            // Get jobs ready for execution
            var jobsToProcess = await GetJobsToProcessAsync(jobManagement, queueName, queueSettings, 
                availableSlots, stoppingToken).ConfigureAwait(false);
            LogQueueHealth(queueName, runningJobsInQueue.Count, queueSettings.MaxThreads, jobsToProcess.Count);

            foreach (var job in jobsToProcess)
            {
                if (stoppingToken.IsCancellationRequested)
                    break;

                // Atomic slot allocation: check and reserve under lock
                lock (_slotLock)
                {
                    if (runningJobsInQueue.Count >= queueSettings.MaxThreads)
                        break;

                    if (!runningJobsInQueue.TryAdd(job.Id.ToString(), 0))
                        continue; // Job already running, skip
                }

                // Update job status to running
                job.Status = QueueStatus.Running;
                job.StartedDate = DateTime.UtcNow;

                Exception? markFailed = await MarkRunningOrReleaseAsync(runningJobsInQueue, job.Id.ToString(),
                    () => UpdateJobStatusAsync(job, stoppingToken), stoppingToken).ConfigureAwait(false);
                if (markFailed != null)
                {
                    _logger.LogWarning(markFailed, "Could not mark job {JobId} ({Group}) Running; its slot was released and it will be picked again.",
                        job.Id, job.GroupKey);
                    continue;
                }
                jobManagement.DetachJob(job);
                
                // Track in-flight job task so we can drain on shutdown.
                //
                // On the thread pool, never inline: an async method runs on the
                // CALLER's thread until its first real await, and Microsoft.Data
                // .Sqlite's async calls complete synchronously. A GetLatest job's
                // opening query (every cached catalogue row for its source) thus
                // ran on THIS loop for minutes at a time, and no queue — downloads
                // included — dispatched anything until it finished: downloads
                // arrived in bursts five minutes apart with 4,700 due.
                var jobTask = Task.Run(() => ExecuteJobAsync(job, queueName, queueSettings, stoppingToken), CancellationToken.None);
                _inFlightJobTasks.TryAdd(jobTask, 0);
                _ = jobTask.ContinueWith(t => _inFlightJobTasks.TryRemove(t, out _), TaskScheduler.Default);
            }
        }

        /// <summary>
        /// Orders one group's jobs: each series lowest chapter first, the series
        /// taking turns.
        ///
        /// Within a group the queue used to take jobs in whatever order the
        /// database returned them, which is insertion order — and a series'
        /// chapters are enqueued newest first, so a freshly added series fetched
        /// 203, 202, 201... and the chapter the reader actually starts on came
        /// last. Reading order is the useful one: the first chapters are ready
        /// soonest.
        ///
        /// Series used to go one after another, in the order they first appeared.
        /// With two slots per source that let ONE series hold its source: the
        /// order effectively follows the oldest due job, a series with a job
        /// queued in August stayed first, and its lowest chapters failed and were
        /// retried around the clock (A Baby Cat Who Commands the Dog Clan held
        /// Comic Asura for a day, 1,238 jobs of 46 series behind it). Now every
        /// series in the group gets one turn per round, the starting series
        /// rotates (<paramref name="rotation"/>) so the slots are shared, and a
        /// series spends its turn on a chapter not tried yet before a retry, so a
        /// failing chapter waits behind its own series' fresh work instead of
        /// costing the series its turn.
        ///
        /// Non-download jobs, or a key whose last segment is not a chapter
        /// number, keep their position within their series.
        /// </summary>
        internal static IEnumerable<EnqueueEntity> SeriesInReadingOrder(IEnumerable<EnqueueEntity> jobs, int rotation = 0)
        {
            List<EnqueueEntity> list = jobs.ToList();
            if (list.Count < 2)
                return list;

            // GroupBy keeps first-appearance order, which stays the base order.
            List<List<EnqueueEntity>> series = list
                .Select((job, index) => (job, index))
                .GroupBy(x => x.job.ExtraKey ?? string.Empty)
                .Select(g => g
                    .OrderBy(x => x.job.RetryCount > 0)
                    .ThenBy(x => ChapterNumberOf(x.job) ?? decimal.MaxValue)
                    .ThenBy(x => x.index)
                    .Select(x => x.job)
                    .ToList())
                .ToList();

            int offset = (int)((uint)rotation % (uint)series.Count);
            List<List<EnqueueEntity>> turns = series.Skip(offset).Concat(series.Take(offset)).ToList();

            var ordered = new List<EnqueueEntity>(list.Count);
            for (int round = 0; ordered.Count < list.Count; round++)
            {
                foreach (List<EnqueueEntity> s in turns)
                {
                    if (round < s.Count)
                        ordered.Add(s[round]);
                }
            }
            return ordered;
        }

        /// <summary>The chapter number a download job's key ends with, or null.</summary>
        private static decimal? ChapterNumberOf(EnqueueEntity job)
        {
            if (job.JobType != JobType.Download || string.IsNullOrEmpty(job.Key))
                return null;
            int bar = job.Key.LastIndexOf('|');
            if (bar < 0 || bar == job.Key.Length - 1)
                return null;
            return decimal.TryParse(job.Key.AsSpan(bar + 1), System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out decimal n) ? n : null;
        }

        private async Task<List<EnqueueEntity>> GetJobsToProcessAsync(JobManagementService jobManagement, JobQueues queueName,
            QueueSettings queueSettings, int availableSlots, CancellationToken stoppingToken)
        {
            // Get running job counts by group
            var runningCounts = await jobManagement.QueuedJobs
                .Where(a => a.Status == QueueStatus.Running)
                .GroupBy(a => a.GroupKey)
                .ToDictionaryAsync(a => a.Key, a => a.Count(), stoppingToken);

            // Get waiting jobs for this queue
            // Without JobParameters: picking never reads them, and loading every
            // due row with them twice a second was 14-24 MB a tick at past
            // backlogs of 4,700-8,263 rows (review finding 35). The picked jobs'
            // parameters are read below.
            var waitingJobs = await jobManagement.QueuedJobs.AsNoTracking()
                .Where(j => j.Queue == queueName.ToString() && 
                           j.Status == QueueStatus.Waiting && 
                           j.ScheduledDate <= DateTime.UtcNow)
                .OrderByDescending(j => j.Priority)
                .Select(j => new EnqueueEntity
                {
                    Id = j.Id, Queue = j.Queue, JobType = j.JobType, Key = j.Key, GroupKey = j.GroupKey,
                    ExtraKey = j.ExtraKey, Status = j.Status, Priority = j.Priority, EnqueuedDate = j.EnqueuedDate,
                    StartedDate = j.StartedDate, ScheduledDate = j.ScheduledDate, FinishedDate = j.FinishedDate,
                    RetryCount = j.RetryCount,
                })
                .ToListAsync(stoppingToken);

            // Apply group limits and fair sharing
            var jobsByPriority = waitingJobs.GroupBy(j => j.Priority).ToDictionary(g => g.Key, g => g.ToList());

            foreach (Priority priority in jobsByPriority.Keys)
            {
                var groups = jobsByPriority[priority].GroupBy(a => a.GroupKey).ToList();

                // Rotate the starting group so a later Take(availableSlots) doesn't
                // always cut off after the same groups — see _groupRotation comment.
                int offset = groups.Count == 0 ? 0 : _groupRotation.AddOrUpdate(queueName, 0, (_, v) => v + 1) % groups.Count;
                var rotatedGroups = groups.Skip(offset).Concat(groups.Take(offset));

                var groupedJobs = rotatedGroups
                    .ToDictionary(g => g.Key, g => SeriesInReadingOrder(g, _seriesRotation.AddOrUpdate(g.Key ?? string.Empty, 0, (_, v) => v + 1))
                        .Take(runningCounts.GetLocalGroupMax(g.Key, queueSettings.MaxPerGroup)).ToList());

                jobsByPriority[priority] = groupedJobs.SelectMany(a => a.Value).FairShareOrderBy(a => a.GroupKey).ToList();
            }

            List<EnqueueEntity> picked = jobsByPriority.SelectMany(a => a.Value).Take(availableSlots).ToList();
            if (picked.Count > 0)
            {
                List<Guid> ids = picked.Select(j => j.Id).ToList();
                Dictionary<Guid, string?> parameters = await jobManagement.QueuedJobs.AsNoTracking()
                    .Where(j => ids.Contains(j.Id))
                    .Select(j => new { j.Id, j.JobParameters })
                    .ToDictionaryAsync(j => j.Id, j => j.JobParameters, stoppingToken);
                foreach (EnqueueEntity j in picked)
                    j.JobParameters = parameters.GetValueOrDefault(j.Id);
            }
            return picked;
        }

        /// <summary>
        /// Runs the "mark Running" write for a job whose slot is already reserved.
        /// If the write throws (SQLite "database is locked" did, 2026-11-26), the
        /// slot is given back: the row is still Waiting, so ReclaimStuckJobsAsync
        /// (which only sees Running rows) would never free it, and the id would
        /// hold a slot and block its group until a restart.
        /// </summary>
        /// Returns null on success, or the swallowed exception.
        internal static async Task<Exception?> MarkRunningOrReleaseAsync(ConcurrentDictionary<string, byte> running,
            string jobId, Func<Task> markRunning, CancellationToken stoppingToken)
        {
            try
            {
                await markRunning().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                running.TryRemove(jobId, out _);
                return ex;
            }
            catch
            {
                running.TryRemove(jobId, out _);
                throw;
            }
        }

        private async Task UpdateJobStatusAsync(EnqueueEntity job, CancellationToken stoppingToken)
        {
            // Update job status through database context
            using var scope = _scopeFactory.CreateScope();
            var management = scope.ServiceProvider.GetRequiredService<JobManagementService>();
            // This uses the internal update method
            await management.QueuedJobs.Where(j => j.Id == job.Id)
                .ExecuteUpdateAsync(updates => updates.SetProperty(j => j.Status, QueueStatus.Running)
                    // The in-memory stamp, not a fresh UtcNow: a Handled job closes
                    // its row only if it is still THIS run (HandleJobResultAsync).
                    .SetProperty(j => j.StartedDate, job.StartedDate), stoppingToken);
        }

        private async Task ExecuteJobAsync(EnqueueEntity job, JobQueues queueName, QueueSettings queueSettings,
            CancellationToken stoppingToken)
        {
            var jobId = job.Id.ToString();
            // A job runs as nobody (the shared sidecar) unless the work inside says
            // whose series it is; it never inherits whoever queued it.
            using var acting = Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarScope.Enter(Guid.Empty);

            using var scope = _scopeFactory.CreateScope();
            var jobExecution = scope.ServiceProvider.GetRequiredService<JobExecutionService>();

            // Every job gets a deadline.
            //
            // A source call is individually bounded (SourceTimeout), but the JOB
            // around them was not, and a job that never returns holds its group's
            // slot forever. With one download slot per provider that is not a
            // slowdown, it is a permanent block: twelve jobs were found sitting
            // Running for 2h48m — since the moment the container started — while
            // 8,263 chapters waited behind them and nothing was logged, because
            // hanging is not an error. This is the "queue wedges, only a restart
            // clears it" behaviour, and the restart only cleared it because
            // StartupAsync resets Running rows.
            //
            // The deadline turns a hang into an ordinary failure: the slot is
            // released and the job retries like any other.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(MaxJobDuration);

            try
            {
                //_logger.LogInformation("Starting job {Key} in queue {queueName}", job.Key, queueName);
                
                JobInfo jobInfo = new JobInfo(job.Id, job.JobType, job.Key, job.GroupKey, job.JobParameters);
                JobResult result = await jobExecution.ExecuteJobAsync(jobInfo, deadline.Token).ConfigureAwait(false);
                
                await HandleJobResultAsync(job, result, queueName, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // The deadline fired, not a shutdown. Treat it as a failure so the
                // job is retried rather than silently abandoned.
                _logger.LogWarning(
                    "Job {Key} ({Group}) in queue {queueName} exceeded {Minutes} minutes and was abandoned so its slot could be reused.",
                    job.Key, job.GroupKey, queueName, MaxJobDuration.TotalMinutes);
                try
                {
                    await HandleJobFailureAsync(job, queueSettings, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown — job was cancelled, no need to log as error
            }
            catch (ObjectDisposedException)
            {
                // DI container is being disposed during shutdown — job scope creation failed
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error executing job {Key} in queue {queueName}", job.Key, queueName);
                // Attempt graceful failure handling; if it fails due to shutdown, just swallow
                try
                {
                    await HandleJobFailureAsync(job, queueSettings, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            }
            finally
            {
                // Remove job from running list, unless the reclaim already did and may
                // have handed the slot to a re-run of this same job.
                bool reclaimed = job.StartedDate is { } started && _reclaimedRuns.TryRemove((job.Id, started), out _);
                if (!reclaimed && _runningJobs.TryGetValue(queueName, out var runningJobs))
                {
                    runningJobs.TryRemove(jobId, out _);
                }
            }
        }

        private async Task HandleJobResultAsync(EnqueueEntity job, JobResult result, JobQueues queueName,
            CancellationToken stoppingToken)
        {
            // Guard against disposed container during shutdown
            if (stoppingToken.IsCancellationRequested)
                return;

            using var scope = _scopeFactory.CreateScope();
            var management = scope.ServiceProvider.GetRequiredService<JobManagementService>();
            
            if (result != JobResult.Handled)
            {
                var updatedJob = await management.QueuedJobs.FirstAsync(a => a.Id == job.Id, stoppingToken);
                if (updatedJob != null)
                {
                    updatedJob.Status = result == JobResult.Success ? QueueStatus.Completed : QueueStatus.Failed;
                    updatedJob.FinishedDate = DateTime.UtcNow;
                    /*
                    if (result == JobResult.Success)
                    {
                        _logger.LogInformation("Completed job {Key} in queue {queueName}", job.Key, queueName);
                    }
                    else
                    {
                        _logger.LogWarning("Failed job {Key} in queue {queueName}", job.Key, queueName);
                    }
                    */
                    // Only while the row is still THIS run: a reclaimed run that returns
                    // late must not close (or fail) the re-run that replaced it.
                    await management.QueuedJobs.Where(j => j.Id == job.Id && j.StartedDate == job.StartedDate)
                        .ExecuteUpdateAsync(updates => updates.SetProperty(j => j.Status, updatedJob.Status)
                            .SetProperty(j => j.FinishedDate, updatedJob.FinishedDate), stoppingToken);
                            
                    if (result == JobResult.Delete)
                    {
                        // Extract the recurring job key from the enqueued job's key.
                        // The enqueued job key is formatted as "{JobType}_{key}" by EnqueueJobAsIsAsync.
                        // The recurring job key is the suffix after "{JobType}_".
                        // e.g., enqueued key "GetChapters_d0e179a7-1814..." -> recurring key "d0e179a7-1814..."
                        string prefix = $"{job.JobType}_";
                        string recurringKey = job.Key.StartsWith(prefix)
                            ? job.Key.Substring(prefix.Length)
                            : job.Key;
                        await management.DeleteRecurringJobAsync(job.JobType, recurringKey, stoppingToken);
                    }
                }
            }
            else
            {
                // Handled = the job moved its work elsewhere: a reschedule or a step
                // down to another source. Onto its OWN key that leaves this row
                // Waiting again; onto a different key (a row queued under the old
                // per-source key) it left this row Running, and the reclaim re-ran
                // it every 20 minutes with the same retry count — forever, holding
                // the provider's only slot. Close it unless it was re-dispatched.
                await management.QueuedJobs
                    .Where(j => j.Id == job.Id && j.Status == QueueStatus.Running && j.StartedDate == job.StartedDate)
                    .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, QueueStatus.Completed)
                        .SetProperty(j => j.FinishedDate, DateTime.UtcNow), stoppingToken).ConfigureAwait(false);
                _logger.LogWarning("Rescheduled job {jobType} {GroupKey} in queue {queueName}", job.JobType, job.GroupKey ?? job.Key, queueName);
            }
        }

        private async Task HandleJobFailureAsync(EnqueueEntity job, QueueSettings queueSettings, CancellationToken stoppingToken)
        {
            // Guard against disposed container during shutdown
            if (stoppingToken.IsCancellationRequested)
                return;

            using var scope = _scopeFactory.CreateScope();
            var management = scope.ServiceProvider.GetRequiredService<JobManagementService>();
            
            var updatedJob = await management.QueuedJobs.FirstAsync(a => a.Id == job.Id, stoppingToken);
            if (updatedJob != null)
            {
                updatedJob.RetryCount += 1;
                
                if (updatedJob.RetryCount >= queueSettings.MaxRetries)
                {
                    updatedJob.Status = QueueStatus.Failed;
                    updatedJob.FinishedDate = DateTime.UtcNow;
                }
                else
                {
                    updatedJob.Status = QueueStatus.Waiting;
                    updatedJob.ScheduledDate = DateTime.UtcNow.Add(queueSettings.RetryTimeSpan);
                }
                
                await management.QueuedJobs.Where(j => j.Id == job.Id && j.StartedDate == job.StartedDate) // this run only; see HandleJobResultAsync
                    .ExecuteUpdateAsync(updates => updates.SetProperty(j => j.Status, updatedJob.Status)
                        .SetProperty(j => j.RetryCount, updatedJob.RetryCount)
                        .SetProperty(j => j.FinishedDate, updatedJob.FinishedDate)
                        .SetProperty(j => j.ScheduledDate, updatedJob.ScheduledDate), stoppingToken);
            }
        }
    }
}