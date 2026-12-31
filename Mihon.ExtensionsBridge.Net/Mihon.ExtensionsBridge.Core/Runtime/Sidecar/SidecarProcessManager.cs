using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Mihon.ExtensionsBridge.Models.Abstractions;
using Mihon.ExtensionsBridge.Core.Extensions;

namespace Mihon.ExtensionsBridge.Core.Runtime.Sidecar
{
    public sealed class SidecarOptions
    {
        /// <summary>Path to the java executable (bundled JRE in the container).</summary>
        public string JavaPath { get; set; } = Environment.GetEnvironmentVariable("RENZO_SIDECAR_JAVA") ?? "java";
        /// <summary>Path to the AndroidCompat fat jar that contains the sidecar server.</summary>
        public string JarPath { get; set; } = Environment.GetEnvironmentVariable("RENZO_SIDECAR_JAR") ?? "sidecar/AndroidCompat-1.0-all.jar";
        public int Port { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_PORT"), out var p) ? p : 9834;
        public string MaxHeap { get; set; } = Environment.GetEnvironmentVariable("RENZO_SIDECAR_XMX") ?? "1500m";
        public string DataRoot { get; set; } = "";
        public string TempRoot { get; set; } = "";

        /// <summary>
        /// Whose instance this is: <see cref="Guid.Empty"/> for the shared one that
        /// holds no site logins, else the account whose logins live in it (see
        /// SidecarPool). Each instance has its own data root, browser profile and
        /// home folder, so one account's sign-ins never reach another's requests.
        /// </summary>
        public Guid InstanceKey { get; set; }

        /// <summary>The data root the shared instance uses; a user instance links its browser install and seeds its source settings from it.</summary>
        public string? SharedDataRoot { get; set; }

        /// <summary>Request worker threads (RENZO_SIDECAR_THREADS); null keeps the environment's value.</summary>
        public int? Workers { get; set; }
        /// <summary>Directory holding the bundled enjarify python package (for /convert).</summary>
        public string? EnjarifyDir { get; set; } = Environment.GetEnvironmentVariable("RENZO_ENJARIFY_DIR");
        public bool DisableJcef { get; set; } = Environment.GetEnvironmentVariable("RENZO_SIDECAR_NO_JCEF") == "1";

        /// <summary>How often the watchdog probes /health. 0 disables the watchdog.</summary>
        public int WatchdogIntervalSeconds { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_WATCHDOG_SECONDS"), out var w) ? w : 15;

        /// <summary>
        /// Consecutive failed probes before a LIVE process is treated as wedged
        /// and killed. Default 4 x 15s = one minute unresponsive, comfortably
        /// inside the 3-minute request timeout callers wait on, and far longer
        /// than any healthy /health call.
        /// </summary>
        public int WatchdogFailuresBeforeRestart { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_WATCHDOG_FAILURES"), out var f) ? f : 4;

        /// <summary>
        /// How long every worker may be busy with NOTHING completing before the
        /// sidecar counts as wedged. Busy alone is not wedged: 32 slow page
        /// fetches are normal under a download backlog, and killing the JVM for
        /// it threw away every one of them. Longer than OkHttp's 2-minute call
        /// timeout, so a pool of genuinely slow calls has turned over by then.
        /// </summary>
        public int WatchdogWedgedSeconds { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_WEDGED_SECONDS"), out var ws) ? ws : 300;

        /// <summary>The sidecar's status listener (its own thread). Defaults to the sidecar port + 1.</summary>
        public int StatusPort { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_STATUS_PORT"), out var sp) ? sp : 0;

        /// <summary>Per-probe timeout. /health does nothing but answer, so this is generous.</summary>
        public int WatchdogProbeTimeoutSeconds { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_WATCHDOG_PROBE_SECONDS"), out var t) ? t : 10;

        /// <summary>
        /// Recycle the sidecar once its embedded browsers have left this many
        /// helper processes behind. 0 disables the check.
        ///
        /// JCEF does not reliably reap its Chromium children: destroying a
        /// WebView unregisters the provider but its ~12 helper processes can
        /// survive, so the count climbs without the live-provider cap ever being
        /// exceeded — measured at 90 helpers with a cap of FOUR browsers, and
        /// the container hit its pid ceiling with memory still half free.
        /// Killing the sidecar's process TREE is the one reclaim that works on
        /// a leak we do not otherwise control.
        /// </summary>
        public int WatchdogMaxHelperProcesses { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_MAX_HELPERS"), out var h) ? h : 60;

        /// <summary>
        /// Recycle once this many EXITED-but-unreaped helpers have piled up. 0
        /// disables the check.
        ///
        /// Counted apart from live helpers because they cost nothing but a pid
        /// slot: a helper the leftover sweep kills stays in /proc as a zombie,
        /// parented to the JVM, which never waits on processes CEF forked. Only
        /// the JVM exiting lets tini reap them. Measured at ~45 per 18 hours, so
        /// this default means a reaping recycle every couple of weeks rather
        /// than the hourly one zombies were triggering through the live limit.
        /// </summary>
        public int WatchdogMaxZombieHelpers { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_MAX_ZOMBIES"), out var z) ? z : 1000;

        /// <summary>
        /// How often (minutes) the watchdog checks that the embedded browser can
        /// still run a script, by opening about:blank and evaluating 1+1. 0
        /// disables it. The JVM can be perfectly healthy while Chromium has
        /// stopped launching renderers: every page then starts but never finishes,
        /// so every script answers null — measured 2026-11-15 after ~40 h up, when
        /// every auto-buy for a day ended "unavailable" and nothing noticed.
        /// </summary>
        public int BrowserCanaryMinutes { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_BROWSER_CANARY_MINUTES"), out var bc) ? bc : 10;

        /// <summary>
        /// Prevention: once the sidecar has been up this many hours, recycle it at
        /// the next idle moment (no worker busy), before Chromium can drift into
        /// the state above. 0 disables it.
        /// </summary>
        public int RecycleAfterHours { get; set; } =
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_RECYCLE_HOURS"), out var rh) ? rh : 24;
    }

    /// <summary>
    /// Owns the JVM sidecar process: launches it (<c>java -Xverify:none -cp fat.jar
    /// extension.bridge.server.SidecarServer</c>), waits for health, calls /setup, and exposes a
    /// <see cref="SidecarClient"/>. Restarts the process if it dies. One instance per app.
    /// </summary>
    public sealed class SidecarProcessManager : IAsyncDisposable
    {
        private readonly SidecarOptions _opts;
        private readonly IWorkingFolderStructure _folder;
        private readonly ILogger _logger;
        private readonly HttpClient _http;
        private readonly SidecarAuthHandler _auth = new();
        private readonly SemaphoreSlim _startLock = new(1, 1);
        private Process? _proc;
        private volatile bool _ready;
        private int _generation;
        private readonly CancellationTokenSource _watchdogCts = new();
        private Task? _watchdog;
        private int _consecutiveRestarts;
        private DateTime _lastCanaryAt = DateTime.UtcNow;
        private string _dataRoot = "";

        /// <summary>Whose instance this is (see <see cref="SidecarOptions.InstanceKey"/>).</summary>
        public Guid InstanceKey => _opts.InstanceKey;

        /// <summary>The -Xmx this instance runs with, for the memory budget.</summary>
        public string MaxHeap => _opts.MaxHeap;

        /// <summary>When a request last went to this instance (UTC); the pool stops idle user instances.</summary>
        public DateTime LastUsedAt => _auth.LastUsedAt;

        /// <summary>The port this instance listens on.</summary>
        public int Port => _opts.Port;

        /// <summary>The JVM's pid while it runs.</summary>
        public int? ProcessId => _proc is { HasExited: false } p ? p.Id : null;

        /// <summary>
        /// Bumped every time the JVM is (re)started. A restarted sidecar has NO
        /// extensions loaded, so every interop handed out before the restart
        /// refers to a source id the new process has never heard of — calls fail
        /// with "Source &lt;id&gt; not loaded" forever. Anything caching an interop
        /// must compare this against the generation it cached at and drop its
        /// cache when they differ.
        /// </summary>
        public int Generation => Volatile.Read(ref _generation);

        public SidecarClient Client { get; }

        /// <summary>Forced restarts since the app started, for the Engine panel.</summary>
        public int RestartCount => Volatile.Read(ref _restartCount);
        private int _restartCount;
        public string? LastRestartReason { get; private set; }
        public DateTime? LastRestartAt { get; private set; }
        public DateTime? StartedAt { get; private set; }
        public bool IsReady => _ready && _proc is { HasExited: false };

        /// <summary>Live worker/heap state from the status listener; null when it does not answer.</summary>
        public Task<SidecarClient.SidecarStatus?> GetStatusAsync(CancellationToken token = default) =>
            Client.StatusAsync(StatusPort, token);

        public int MaxHelpers => _opts.WatchdogMaxHelperProcesses;

        /// <summary>Live and zombie browser helper processes (see <see cref="SidecarOptions.WatchdogMaxHelperProcesses"/>).</summary>
        public (int Live, int Zombies, int Limit) GetHelperCounts()
        {
            (int live, int zombies) = CountHelperProcesses();
            return (live, zombies, _opts.WatchdogMaxHelperProcesses);
        }

        public SidecarProcessManager(SidecarOptions opts, IWorkingFolderStructure folder, ILogger logger)
        {
            _opts = opts;
            _folder = folder;
            _logger = logger;
            _http = new HttpClient(_auth) { BaseAddress = new Uri($"http://127.0.0.1:{opts.Port}"), Timeout = TimeSpan.FromMinutes(3) };
            Client = new SidecarClient(_http);
        }

        public async Task EnsureStartedAsync(CancellationToken token = default)
        {
            if (_ready && _proc is { HasExited: false }) return;
            await _startLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_ready && _proc is { HasExited: false }) return;
                // roots are only valid after the bridge/folder is initialized, so read them here.
                // Use a dedicated subdir so the sidecar's JCEF/cookies/config don't collide with the
                // in-process IKVM runtime while both coexist during migration.
                var dataRoot = string.IsNullOrEmpty(_opts.DataRoot) ? Path.Combine(_folder.AndroidFolder, "sidecar") : _opts.DataRoot;
                var tempRoot = string.IsNullOrEmpty(_opts.TempRoot) ? _folder.TempFolder : _opts.TempRoot;
                Directory.CreateDirectory(dataRoot);
                Directory.CreateDirectory(tempRoot);
                _dataRoot = dataRoot;
                if (_opts.InstanceKey == Guid.Empty)
                    SidecarSettingsMigration.Run(_folder.AndroidFolder, dataRoot, _logger);
                else
                    SidecarInstanceSeed.Run(_opts.SharedDataRoot ?? Path.Combine(_folder.AndroidFolder, "sidecar"), dataRoot, _logger);
                await StartProcessAsync(token).ConfigureAwait(false);
                try
                {
                    await WaitHealthyAsync(TimeSpan.FromSeconds(60), token).ConfigureAwait(false);
                    await Client.SetupAsync(dataRoot, tempRoot, token).ConfigureAwait(false);
                    await PushNetworkSettingsAsync(token).ConfigureAwait(false);
                }
                catch
                {
                    // A start that fails after the JVM is up (setup errored, the
                    // caller cancelled) left it running and holding the port, so
                    // every later JVM failed to bind and exited: all sources dead
                    // until the container restarted (review finding 26).
                    Process? failed = _proc;
                    _proc = null;
                    try { if (failed is { HasExited: false }) failed.Kill(entireProcessTree: true); }
                    catch (Exception e) { _logger.LogWarning(e, "Could not stop the sidecar JVM after a failed start."); }
                    throw;
                }
                int generation = Interlocked.Increment(ref _generation);
                _ready = true;
                StartedAt = DateTime.UtcNow;
                _logger.LogInformation("Sidecar {Instance} ready on 127.0.0.1:{Port} (generation {Generation}).", Name, _opts.Port, generation);
                StartWatchdog();
            }
            finally { _startLock.Release(); }
        }

        /// <summary>
        /// Re-applies the app's network settings (FlareSolverr/Cloudflare bypass, SOCKS
        /// proxy) to a freshly started JVM.
        ///
        /// A new sidecar process starts from the Kotlin defaults in
        /// <c>SettingsConfig.Settings</c>, where <c>flareSolverrEnabled</c> is FALSE —
        /// the settings the user saved live on THIS side, in preferences.json, and the
        /// JVM has never seen them. Until this ran on startup the only thing that ever
        /// pushed them was the user saving the settings page, so every watchdog recycle
        /// turned the Cloudflare bypass back off and every Cloudflare-protected source
        /// failed with "Cloudflare bypass currently disabled" until someone happened to
        /// re-save settings.
        ///
        /// Best-effort by design: a sidecar that is up but unconfigured is still far
        /// more useful than no sidecar, so a failure here is logged and start proceeds.
        /// Called with <see cref="_startLock"/> HELD — it must never call back into
        /// <see cref="EnsureStartedAsync"/>, which takes the same non-reentrant lock.
        /// </summary>
        private async Task PushNetworkSettingsAsync(CancellationToken token)
        {
            try
            {
                var prefs = await _folder.LoadPreferencesAsync(token).ConfigureAwait(false);
                var settings = SidecarNetworkSettings.Build(prefs);
                if (settings.Count == 0)
                {
                    _logger.LogInformation("No saved network preferences to push to the sidecar; it keeps its defaults.");
                    return;
                }

                await Client.ConfigAsync(settings, token).ConfigureAwait(false);
                _logger.LogInformation(
                    "Pushed network settings to the sidecar (FlareSolverr enabled: {FlareSolverr}).",
                    settings.TryGetValue("flareSolverrEnabled", out var on) ? on : "unset");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to push network settings to the sidecar; it keeps its defaults (Cloudflare bypass will be OFF).");
            }
        }

        /// <summary>
        /// Force-restarts the JVM. Unlike <see cref="EnsureStartedAsync"/> this does
        /// NOT return early when the process is alive — a wedged sidecar is alive,
        /// which is exactly the case that needs killing.
        /// </summary>
        public async Task RestartAsync(string reason, CancellationToken token = default)
        {
            _logger.LogWarning("Restarting sidecar: {Reason}.", reason);
            Interlocked.Increment(ref _restartCount);
            LastRestartReason = reason;
            LastRestartAt = DateTime.UtcNow;
            // Bump the generation BEFORE the kill, not only when the replacement is
            // ready. Everything holding a cached interop checks this to decide
            // whether its source ids still exist, and a restart takes several
            // seconds: bumping only on the way back up left a window where callers
            // happily took a cached interop pointing at the process we had already
            // killed, and got "Source <id> not loaded". That window was measured at
            // 2-9 seconds per recycle, ~11 recycles a day, and is the second cause
            // of the reader answering 404 on a chapter it could stream.
            //
            // Bumping twice per restart (here and again in EnsureStartedAsync) is
            // harmless — this is a change detector, not a count.
            Interlocked.Increment(ref _generation);
            await _startLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                _ready = false;
                Process? old = _proc;
                if (old is { HasExited: false })
                {
                    // entireProcessTree: JCEF spawns jcef_helper children, and they
                    // outlive a bare kill of the JVM — that is the helper leak that
                    // has taken this host into swap before.
                    try { old.Kill(entireProcessTree: true); } catch (Exception e) { _logger.LogWarning(e, "Killing the sidecar failed; starting a new one anyway."); }
                    try { await old.WaitForExitAsync(token).ConfigureAwait(false); } catch { /* best effort */ }
                }
                _proc = null;
            }
            finally { _startLock.Release(); }

            // Outside the lock: EnsureStartedAsync takes it itself. It also bumps
            // Generation, which is what makes ExtensionManager drop the interops
            // pointing at sources the new JVM has never loaded.
            await EnsureStartedAsync(token).ConfigureAwait(false);
        }

        /// <summary>
        /// Stops the JVM and leaves it stopped (the pool frees an idle user
        /// instance this way); the next <see cref="EnsureStartedAsync"/> starts it
        /// again. Bumps <see cref="Generation"/> so cached interops are dropped.
        /// </summary>
        public async Task StopAsync(string reason, CancellationToken token = default)
        {
            Interlocked.Increment(ref _generation);
            await _startLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                _ready = false;
                Process? old = _proc;
                _proc = null; // the watchdog idles on a null process that is not ready
                if (old is { HasExited: false })
                {
                    _logger.LogInformation("Stopping sidecar {Instance}: {Reason}.", Name, reason);
                    try { old.Kill(entireProcessTree: true); } catch (Exception e) { _logger.LogWarning(e, "Killing sidecar {Instance} failed.", Name); }
                    try { await old.WaitForExitAsync(token).ConfigureAwait(false); } catch { /* best effort */ }
                }
            }
            finally { _startLock.Release(); }
        }

        /// <summary>"shared", or the first 8 characters of the account id, for logs.</summary>
        public string Name => _opts.InstanceKey == Guid.Empty ? "shared" : _opts.InstanceKey.ToString("N")[..8];

        private int StatusPort => _opts.StatusPort > 0 ? _opts.StatusPort : _opts.Port + 1;

        private string LogPath => Path.Combine(Path.GetTempPath(),
            _opts.InstanceKey == Guid.Empty ? "renzo-sidecar-jvm.log" : $"renzo-sidecar-jvm-{Name}.log");

        /// <summary>
        /// Before a watchdog kill, ask the JVM for a thread dump (SIGQUIT prints
        /// it to the log without stopping anything) and keep the log. Every
        /// restart used to truncate it, so the 35-50 daily kills left no trace
        /// of what the workers had been doing.
        /// </summary>
        private void CaptureDiagnostics()
        {
            try
            {
                if (_proc is not { HasExited: false } p || !OperatingSystem.IsLinux())
                    return;
                using (var kill = Process.Start(new ProcessStartInfo("kill", $"-3 {p.Id}") { UseShellExecute = false }))
                    kill?.WaitForExit(2000);
                Thread.Sleep(1500); // the dump is written asynchronously
                string dir = Path.Combine(string.IsNullOrEmpty(_dataRoot) ? Path.Combine(_folder.AndroidFolder, "sidecar") : _dataRoot, "diagnostics");
                Directory.CreateDirectory(dir);
                string dest = Path.Combine(dir, $"wedged-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
                File.Copy(LogPath, dest, overwrite: true);
                foreach (FileInfo old in new DirectoryInfo(dir).GetFiles("wedged-*.log").OrderByDescending(f => f.Name).Skip(5))
                    old.Delete();
                _logger.LogWarning("Saved the sidecar's thread dump to {Path}.", dest);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Could not capture sidecar diagnostics.");
            }
        }

        /// <summary>
        /// Can the embedded browser still run a script? Opens about:blank and
        /// evaluates 1+1. True = it answered, false = it definitely did not (the
        /// page never ran, or no WebView could be made), null = couldn't tell
        /// (another page script held the browser, the call failed for another
        /// reason) — never a reason to restart.
        /// </summary>
        public async Task<bool?> BrowserRunsScriptsAsync(CancellationToken token = default)
        {
            if (!IsReady)
                return null;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(90));
                List<string?> r = await Client.RunPageScriptAsync("about:blank", null,
                    [new SidecarClient.PageScriptStep("1+1", 10_000, 500)], cts.Token).ConfigureAwait(false);
                return r.Count > 0 && r[0] == "2";
            }
            catch (SidecarException e) when (e.Message.Contains("WebView could not be created", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _logger.LogDebug(e, "Browser canary could not run.");
                return null;
            }
        }

        /// <summary>
        /// Restarts the sidecar when its browser no longer runs scripts. Returns
        /// true when it restarted. For callers whose page script came back empty.
        /// </summary>
        public async Task<bool> RecoverBrowserIfWedgedAsync(string why, CancellationToken token = default)
        {
            if (await BrowserRunsScriptsAsync(token).ConfigureAwait(false) != false)
                return false;
            CaptureDiagnostics();
            await RestartAsync($"embedded browser no longer runs scripts ({why})", token).ConfigureAwait(false);
            return true;
        }

        private void StartWatchdog()
        {
            if (_opts.WatchdogIntervalSeconds <= 0 || _watchdog is { IsCompleted: false })
                return;
            _watchdog = Task.Run(() => WatchdogLoopAsync(_watchdogCts.Token));
        }

        /// <summary>
        /// Keeps the sidecar alive, because nothing else does.
        ///
        /// Two distinct failures, and the second is the one that hurts:
        ///
        ///  * DEAD — the JVM exited. `proc.Exited` only cleared a flag and logged;
        ///    nothing restarted it, so the sidecar stayed down until something
        ///    happened to build a new extension interop. Every source request in
        ///    between failed.
        ///  * WEDGED — the process is alive and accepting connections but never
        ///    answers. Callers then block for the full 3-minute HTTP timeout, one
        ///    after another, and the symptom is not an error: Add Series simply
        ///    reports "No results found" while Browse looks fine, because Browse
        ///    is reading cached rows and never touches the sidecar at all.
        ///
        /// Only the second needs a probe; a wedged process passes every liveness
        /// check there is. Restarting costs a re-load of the extensions actually
        /// used next, which is cheap next to a server that answers nothing.
        /// </summary>
        private async Task WatchdogLoopAsync(CancellationToken token)
        {
            TimeSpan interval = TimeSpan.FromSeconds(_opts.WatchdogIntervalSeconds);
            int failures = 0;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(interval, token).ConfigureAwait(false);

                    // A start/restart is in flight — say nothing, probe nothing.
                    if (_startLock.CurrentCount == 0)
                        continue;

                    if (_proc is null or { HasExited: true })
                    {
                        if (!_ready && _proc is null)
                            continue; // never started, or deliberately disposed
                        failures = 0;
                        await RestartWithBackoffAsync("process is not running", token).ConfigureAwait(false);
                        continue;
                    }

                    if (!_ready)
                        continue; // still coming up

                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
                    probe.CancelAfter(TimeSpan.FromSeconds(_opts.WatchdogProbeTimeoutSeconds));
                    bool healthy;
                    SidecarClient.SidecarStatus? status = null;
                    try
                    {
                        // The status listener has its own thread, so it answers
                        // while every worker is busy and tells us whether work is
                        // still completing. Only a JVM that has stopped running
                        // code, or a pool that has stopped finishing anything,
                        // counts as down. An older jar has no listener: fall back
                        // to /health on the shared pool, the old behaviour.
                        status = await Client.StatusAsync(StatusPort, probe.Token).ConfigureAwait(false);
                        healthy = status != null
                            ? !(status.Busy >= status.Workers && status.LastCompletedAgoMs > _opts.WatchdogWedgedSeconds * 1000L)
                            : await Client.HealthAsync(probe.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { healthy = false; }

                    if (healthy)
                    {
                        if (failures > 0)
                            _logger.LogInformation("Sidecar answered again after {Failures} failed probe(s).", failures);
                        failures = 0;
                        _consecutiveRestarts = 0;
                        // Answering, but leaking Chromium children. Left alone
                        // these exhaust the container's pid allowance and the
                        // runtime aborts on a failed thread creation — which
                        // reports as "Out of memory" and is not.
                        (int helpers, int zombies) = CountHelperProcesses();
                        if (_opts.WatchdogMaxHelperProcesses > 0 && helpers > _opts.WatchdogMaxHelperProcesses)
                        {
                            await RestartWithBackoffAsync(
                                $"{helpers} leaked browser helper processes (limit {_opts.WatchdogMaxHelperProcesses})", token)
                                .ConfigureAwait(false);
                        }
                        else if (_opts.WatchdogMaxZombieHelpers > 0 && zombies > _opts.WatchdogMaxZombieHelpers)
                        {
                            await RestartWithBackoffAsync(
                                $"{zombies} unreaped browser helper zombies (limit {_opts.WatchdogMaxZombieHelpers})", token)
                                .ConfigureAwait(false);
                        }
                        // Prevention: a long-lived Chromium is the one that wedges.
                        // Recycle a day-old sidecar while nothing is running on it.
                        else if (_opts.RecycleAfterHours > 0 && StartedAt is { } up
                                 && DateTime.UtcNow - up > TimeSpan.FromHours(_opts.RecycleAfterHours)
                                 && status is { Busy: 0 })
                        {
                            await RestartWithBackoffAsync($"scheduled recycle after {_opts.RecycleAfterHours}h up, while idle", token)
                                .ConfigureAwait(false);
                        }
                        // Keep-alive: the JVM answering says nothing about Chromium.
                        else if (_opts.BrowserCanaryMinutes > 0
                                 && DateTime.UtcNow - _lastCanaryAt > TimeSpan.FromMinutes(_opts.BrowserCanaryMinutes))
                        {
                            _lastCanaryAt = DateTime.UtcNow;
                            if (await BrowserRunsScriptsAsync(token).ConfigureAwait(false) == false)
                            {
                                CaptureDiagnostics();
                                await RestartWithBackoffAsync("embedded browser no longer runs scripts (canary)", token)
                                    .ConfigureAwait(false);
                            }
                        }
                        continue;
                    }

                    failures++;
                    _logger.LogWarning(
                        "Sidecar probe failed ({Failures}/{Limit}): {State}.",
                        failures, _opts.WatchdogFailuresBeforeRestart,
                        status == null
                            ? "no answer from the JVM"
                            : $"all {status.Workers} workers busy, nothing completed for {status.LastCompletedAgoMs / 1000}s, heap {status.HeapUsedMb}/{status.HeapMaxMb} MB");
                    if (failures >= _opts.WatchdogFailuresBeforeRestart)
                    {
                        failures = 0;
                        CaptureDiagnostics();
                        await RestartWithBackoffAsync(
                            $"unresponsive for ~{_opts.WatchdogIntervalSeconds * _opts.WatchdogFailuresBeforeRestart}s", token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    // The watchdog must never be the thing that dies.
                    _logger.LogError(e, "Sidecar watchdog iteration failed; continuing.");
                }
            }
        }

        /// <summary>
        /// Restarts, backing off when it keeps happening. A sidecar that cannot
        /// stay up — a bad extension, no memory — would otherwise be relaunched
        /// every minute forever, and each launch costs a JVM and a JCEF init.
        /// </summary>
        private async Task RestartWithBackoffAsync(string reason, CancellationToken token)
        {
            int n = Interlocked.Increment(ref _consecutiveRestarts);
            if (n > 1)
            {
                TimeSpan wait = TimeSpan.FromSeconds(Math.Min(300, 15 * Math.Pow(2, Math.Min(n - 1, 5))));
                _logger.LogWarning("Sidecar has restarted {Count} times without a healthy period; waiting {Wait} before trying again.", n, wait);
                await Task.Delay(wait, token).ConfigureAwait(false);
            }
            try { await RestartAsync(reason, token).ConfigureAwait(false); }
            catch (Exception e) { _logger.LogError(e, "Sidecar restart failed; the watchdog will try again."); }
        }

        private Task StartProcessAsync(CancellationToken token)
        {
            var psi = new ProcessStartInfo
            {
                FileName = _opts.JavaPath,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            // STILL LOAD-BEARING — do not remove without fixing the converter first.
            // Deprecated since JDK 13 and slated for removal, so this is on borrowed
            // time, but the enjarify path still emits bytecode the verifier rejects:
            // dropping the flag broke tachiyomi-en.allanime v1.6.25 with
            //   (method: getFilterList) Call to wrong initialization method
            // Note a full -Xverify:all sweep of the 53 already-converted jars on disk
            // (3,248 classes) passed cleanly — the bad output only appears in NEWLY
            // converted extensions, so verifying the existing cache proves nothing.
            // The real fix is in SidecarConvert's enjarify/dex2jar merge.
            psi.ArgumentList.Add("-Xverify:none");
            psi.ArgumentList.Add($"-Xmx{_opts.MaxHeap}");
            psi.ArgumentList.Add("-cp");
            psi.ArgumentList.Add(_opts.JarPath);
            psi.ArgumentList.Add("extension.bridge.server.SidecarServer");
            psi.Environment["RENZO_SIDECAR_PORT"] = _opts.Port.ToString();
            psi.Environment["RENZO_SIDECAR_STATUS_PORT"] = StatusPort.ToString();
            // A new secret per launch (see SidecarAuthHandler). Set on the client
            // before the JVM starts so the health wait already carries it.
            string secret = SidecarAuthHandler.NewSecret();
            psi.Environment[SidecarAuthHandler.EnvVar] = secret;
            _auth.Secret = secret;
            if (_opts.DisableJcef) psi.Environment["RENZO_SIDECAR_NO_JCEF"] = "1";
            // Each instance's own browser profile and home folder: Chromium keeps
            // its cookies (browser sign-ins) in the profile and its certificate
            // store under $HOME, and every instance shared both before.
            psi.Environment["RENZO_SIDECAR_CEF_PROFILE"] = Path.Combine(_dataRoot, "cef_profile");
            string home = Path.Combine(_dataRoot, "home");
            Directory.CreateDirectory(home);
            psi.Environment["HOME"] = home;
            if (_opts.Workers is int workers) psi.Environment["RENZO_SIDECAR_THREADS"] = workers.ToString();
            if (!string.IsNullOrEmpty(_opts.EnjarifyDir)) psi.Environment["RENZO_ENJARIFY_DIR"] = _opts.EnjarifyDir!;
            // The app runs with LD_LIBRARY_PATH pointed at IKVM's native libs (/app/ikvm/.../bin).
            // A real JVM must NOT inherit that: it would load IKVM's incompatible libjava.so and die
            // with "symbol lookup error: ... undefined symbol: JVM_GetInterfaceVersion" (exit 127).
            // Replace it with the JRE's own lib dir (RENZO_SIDECAR_LDPATH, set in the image) so the
            // sidecar's OpenJDK finds the CORRECT libjava.so and libjawt.so (the latter is needed by
            // JCEF). Empty if unset -> the JRE still finds its libs via its own rpath.
            psi.Environment["LD_LIBRARY_PATH"] = Environment.GetEnvironmentVariable("RENZO_SIDECAR_LDPATH") ?? "";

            var logPath = LogPath;
            // Keep the previous run's output: it is the only record of why that
            // process died.
            try { if (File.Exists(logPath)) File.Move(logPath, logPath + ".prev", overwrite: true); } catch { /* best effort */ }
            System.IO.StreamWriter? sw = null;
            try { sw = new System.IO.StreamWriter(logPath, append: false) { AutoFlush = true }; } catch { /* logging is best-effort */ }
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) { _logger.LogDebug("[sidecar] {Line}", e.Data); try { sw?.WriteLine(e.Data); } catch { } } };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) { _logger.LogDebug("[sidecar] {Line}", e.Data); try { sw?.WriteLine(e.Data); } catch { } } };
            proc.Exited += (_, _) => { _ready = false; _logger.LogWarning("Sidecar process exited (code {Code}); output at {Log}.", SafeExit(proc), logPath); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _proc = proc;
            _logger.LogInformation("Started sidecar {Instance} JVM (pid {Pid}, port {Port}).", Name, proc.Id, _opts.Port);
            return Task.CompletedTask;
        }

        private async Task WaitHealthyAsync(TimeSpan timeout, CancellationToken token)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (_proc is { HasExited: true }) throw new InvalidOperationException("Sidecar process exited during startup.");
                if (await Client.HealthAsync(token).ConfigureAwait(false)) return;
                await Task.Delay(500, token).ConfigureAwait(false);
            }
            throw new TimeoutException("Sidecar did not become healthy in time.");
        }

        private static int SafeExit(Process p) { try { return p.ExitCode; } catch { return -1; } }

        /// <summary>
        /// jcef_helper processes, split into LIVE ones (the leak's real cost)
        /// and zombies (exited, unreaped, holding only a pid slot).
        ///
        /// Process.GetProcessesByName cannot tell them apart, and that is why
        /// the watchdog kept recycling: once the sidecar's own sweep began
        /// killing leftovers, every corpse still counted toward the live limit.
        /// </summary>
        private (int Live, int Zombies) CountHelperProcesses()
        {
            try
            {
                if (!OperatingSystem.IsLinux())
                    return (Process.GetProcessesByName("jcef_helper").Length, 0);

                // Only this JVM's helpers: with an instance per account, every
                // JVM's helpers are in the same /proc. They are its direct
                // children (--no-zygote).
                if (_proc is not { HasExited: false } jvm)
                    return (0, 0);
                string jvmPid = jvm.Id.ToString();
                int live = 0, zombies = 0;
                foreach (string dir in Directory.EnumerateDirectories("/proc"))
                {
                    if (!int.TryParse(Path.GetFileName(dir), out _)) continue;
                    string stat;
                    try { stat = File.ReadAllText(Path.Combine(dir, "stat")); }
                    catch { continue; } // exited between listing and reading
                    // "pid (comm) S ..." — comm may hold spaces or parens, so
                    // take the LAST ')' and read the state just after it.
                    int open = stat.IndexOf('(');
                    int close = stat.LastIndexOf(')');
                    if (open < 0 || close <= open || close + 2 >= stat.Length) continue;
                    if (stat.AsSpan(open + 1, close - open - 1).SequenceEqual("jcef_helper") is false) continue;
                    // After ") " come the state and then the parent pid.
                    string[] rest = stat[(close + 2)..].Split(' ', 3);
                    if (rest.Length < 2 || rest[1] != jvmPid) continue;
                    if (stat[close + 2] == 'Z') zombies++;
                    else live++;
                }
                return (live, zombies);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Could not count browser helper processes.");
                return (0, 0); // never let a failed count trigger a restart
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Stop the watchdog FIRST, or it races the shutdown kill below and
            // relaunches a JVM the app is in the middle of tearing down.
            try { _watchdogCts.Cancel(); } catch { /* best effort */ }
            try { if (_watchdog != null) await _watchdog.ConfigureAwait(false); } catch { /* best effort */ }
            _watchdogCts.Dispose();
            try { if (_proc is { HasExited: false }) { _proc.Kill(entireProcessTree: true); await _proc.WaitForExitAsync().ConfigureAwait(false); } }
            catch { /* best effort */ }
            _http.Dispose();
            _startLock.Dispose();
        }
    }
}
