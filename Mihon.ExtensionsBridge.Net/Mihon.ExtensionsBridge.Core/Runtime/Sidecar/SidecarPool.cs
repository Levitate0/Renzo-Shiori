using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Mihon.ExtensionsBridge.Models.Abstractions;

namespace Mihon.ExtensionsBridge.Core.Runtime.Sidecar
{
    /// <summary>
    /// The account a source call is made for. Requests set it to the signed-in
    /// account, work on a series to the series' owner, and background jobs to
    /// nobody (<see cref="Guid.Empty"/>). Nothing set means the shared instance,
    /// which holds no site logins: a call that forgot to say whose it is can
    /// fail on a paid chapter, but never runs on someone else's sign-in.
    /// </summary>
    public static class SidecarScope
    {
        private static readonly AsyncLocal<Guid?> Acting = new();

        public static Guid Current => Acting.Value ?? Guid.Empty;

        /// <summary>Runs what follows as <paramref name="userId"/> until disposed (nests; the previous value comes back).</summary>
        public static IDisposable Enter(Guid userId)
        {
            Guid? previous = Acting.Value;
            Acting.Value = userId;
            return new Restore(previous);
        }

        private sealed class Restore(Guid? previous) : IDisposable
        {
            private bool _done;
            public void Dispose()
            {
                if (_done) return;
                _done = true;
                Acting.Value = previous;
            }
        }
    }

    /// <summary>
    /// One sidecar JVM per account with site logins, plus the shared one for
    /// everything else. An account's sign-ins exist only in its own instance's
    /// cookie jar and browser profile, so no other account's request carries
    /// them (owner decision 2026-12-31, after EZmanga asked that chapters one
    /// account unlocked are not read by others on the server).
    ///
    /// Memory is budgeted here rather than by a container cap: the pool reads
    /// the host's memory, allows as many account instances as fit, starts one
    /// only when the host has room for it, stops idle ones, and makes a caller
    /// wait for a slot rather than ever hand it another account's instance.
    /// </summary>
    public sealed class SidecarPool : IAsyncDisposable
    {
        private readonly IWorkingFolderStructure _folder;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<Guid, SidecarProcessManager> _users = new();
        private readonly ConcurrentDictionary<Guid, int> _slots = new();
        private readonly Dictionary<Guid, int> _restored = new();
        private readonly SemaphoreSlim _createLock = new(1, 1);
        private volatile HashSet<Guid> _withLogins = new();
        private readonly CancellationTokenSource _reaperCts = new();
        private Task? _reaper;

        public SidecarProcessManager Default { get; }

        /// <summary>Runs after an account's instance has started (outside its start lock): re-inject that account's site logins.</summary>
        public Func<Guid, Task>? OnInstanceStarted { get; set; }

        public SidecarPool(IWorkingFolderStructure folder, ILogger logger)
        {
            _folder = folder;
            _logger = logger;
            Default = new SidecarProcessManager(new SidecarOptions(), folder, logger);
        }

        /// <summary>Stop an account instance after this long without a request.</summary>
        public static TimeSpan IdleStop { get; } = TimeSpan.FromMinutes(
            int.TryParse(Environment.GetEnvironmentVariable("RENZO_SIDECAR_IDLE_MINUTES"), out int m) && m > 0 ? m : 15);

        /// <summary>The accounts that hold site logins; only these get their own instance.</summary>
        public void SetUsersWithLogins(IEnumerable<Guid> users)
        {
            _withLogins = users.Where(u => u != Guid.Empty).ToHashSet();
            // An account whose last login was removed: its instance (and the cookies in it) goes.
            foreach (Guid gone in _users.Keys.Where(k => !_withLogins.Contains(k)).ToList())
                if (_users.TryRemove(gone, out SidecarProcessManager? mgr))
                {
                    _slots.TryRemove(gone, out _);
                    _ = mgr.DisposeAsync().AsTask();
                }
        }

        /// <summary>An account that just saved its first login: it gets its own instance from now on.</summary>
        public void AddUserWithLogins(Guid userId)
        {
            if (userId == Guid.Empty || _withLogins.Contains(userId))
                return;
            _withLogins = new HashSet<Guid>(_withLogins) { userId };
        }

        public bool HasOwnInstance(Guid userId) => userId != Guid.Empty && _withLogins.Contains(userId);

        /// <summary>The instance a key's calls run on: <see cref="Guid.Empty"/> for the shared one.</summary>
        public Guid KeyFor(Guid userId) => HasOwnInstance(userId) ? userId : Guid.Empty;

        /// <summary>The instance <paramref name="userId"/>'s calls run on (created, not started).</summary>
        public SidecarProcessManager For(Guid userId)
        {
            Guid key = KeyFor(userId);
            if (key == Guid.Empty)
                return Default;
            if (_users.TryGetValue(key, out SidecarProcessManager? existing))
                return existing;
            _createLock.Wait();
            try
            {
                if (_users.TryGetValue(key, out existing))
                    return existing;
                int slot = Enumerable.Range(1, 1000).First(n => !_slots.Values.Contains(n));
                var opts = new SidecarOptions
                {
                    InstanceKey = key,
                    Port = Default.Port + 2 * slot,
                    StatusPort = Default.Port + 2 * slot + 1,
                    DataRoot = Path.Combine(_folder.AndroidFolder, "sidecar-users", key.ToString("N")),
                    TempRoot = Path.Combine(_folder.TempFolder, "sidecar-" + key.ToString("N")),
                    SharedDataRoot = Path.Combine(_folder.AndroidFolder, "sidecar"),
                    // Sized like the shared instance unless overridden: the owner's
                    // own scans and downloads run here, and must not get slower.
                    MaxHeap = UserHeap(Default),
                    Workers = UserEnv("RENZO_SIDECAR_USER_THREADS", "RENZO_SIDECAR_THREADS"),
                    WatchdogMaxHelperProcesses = UserEnv("RENZO_SIDECAR_USER_MAX_HELPERS", "RENZO_SIDECAR_MAX_HELPERS") ?? Default.MaxHelpers,
                };
                var mgr = new SidecarProcessManager(opts, _folder, _logger);
                _slots[key] = slot;
                _users[key] = mgr;
                StartReaper();
                return mgr;
            }
            finally { _createLock.Release(); }
        }

        /// <summary>An account instance's -Xmx: RENZO_SIDECAR_USER_XMX, else the shared instance's.</summary>
        public static string UserHeap(SidecarProcessManager shared) =>
            Environment.GetEnvironmentVariable("RENZO_SIDECAR_USER_XMX") is { Length: > 0 } x ? x : shared.MaxHeap;

        private static int? UserEnv(string own, string shared) =>
            int.TryParse(Environment.GetEnvironmentVariable(own), out int v) && v > 0 ? v
            : int.TryParse(Environment.GetEnvironmentVariable(shared), out v) && v > 0 ? v : null;

        /// <summary>The instance for the account the current call runs as (<see cref="SidecarScope"/>).</summary>
        public SidecarProcessManager Current => For(SidecarScope.Current);

        /// <summary>Every instance whose JVM is running (the shared one included).</summary>
        public IEnumerable<SidecarProcessManager> Running =>
            new[] { Default }.Concat(_users.Values).Where(m => m.IsReady);

        /// <summary>Every instance the pool knows, running or stopped.</summary>
        public IEnumerable<SidecarProcessManager> All => new[] { Default }.Concat(_users.Values);

        /// <summary>
        /// Starts <paramref name="mgr"/> if it is not running, once the memory
        /// budget has room: an idle account instance is stopped to make room,
        /// else this waits (up to <paramref name="wait"/>) for one to go idle.
        /// Throws when there is still no room, so the call fails instead of
        /// falling back to an instance holding someone else's logins.
        /// </summary>
        public async Task EnsureStartedAsync(SidecarProcessManager mgr, CancellationToken token = default, TimeSpan? wait = null)
        {
            if (mgr.InstanceKey == Guid.Empty)
            {
                if (!mgr.IsReady)
                    await mgr.EnsureStartedAsync(token).ConfigureAwait(false);
                return;
            }
            if (!mgr.IsReady)
                await StartWithinBudgetAsync(mgr, token, wait).ConfigureAwait(false);
            await RestoreOnceAsync(mgr).ConfigureAwait(false);
        }

        private async Task StartWithinBudgetAsync(SidecarProcessManager mgr, CancellationToken token, TimeSpan? wait)
        {
            DateTime deadline = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(60));
            while (true)
            {
                MemoryBudget.Verdict room = MemoryBudget.RoomFor(mgr.MaxHeap, _users.Values.Count(m => m.IsReady && m != mgr));
                if (room == MemoryBudget.Verdict.Fits)
                    break;
                SidecarProcessManager? idle = _users.Values
                    .Where(m => m != mgr && m.IsReady && DateTime.UtcNow - m.LastUsedAt > TimeSpan.FromMinutes(2))
                    .OrderBy(m => m.LastUsedAt).FirstOrDefault();
                if (idle != null)
                {
                    await idle.StopAsync($"making room for account instance {mgr.Name} ({room})", token).ConfigureAwait(false);
                    continue;
                }
                if (DateTime.UtcNow > deadline)
                    throw new InvalidOperationException(
                        $"No memory for another sidecar instance ({room}); this account's sources wait until one frees up.");
                _logger.LogWarning("Sidecar {Instance} waits for memory ({Room}).", mgr.Name, room);
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            }
            await mgr.EnsureStartedAsync(token).ConfigureAwait(false);
        }

        /// <summary>Puts the account's logins back once per JVM start (also after a watchdog restart); racing callers skip it.</summary>
        private async Task RestoreOnceAsync(SidecarProcessManager mgr)
        {
            int generation = mgr.Generation;
            lock (_restored)
            {
                if (_restored.TryGetValue(mgr.InstanceKey, out int done) && done == generation)
                    return;
                _restored[mgr.InstanceKey] = generation;
            }
            if (OnInstanceStarted is { } hook)
            {
                try { await hook(mgr.InstanceKey).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Restoring site logins into sidecar {Instance} failed.", mgr.Name); }
            }
        }

        /// <summary>
        /// One-time move (2026-12-31) of the sign-ins the shared instance held when
        /// it was the only one, all of them the owner's: its cookie jar and its
        /// browser profile go to the owner's own instance. The shared JVM is stopped
        /// first, so it cannot write them back, and comes back empty on next use.
        /// The Cloudflare clearance is copied, not moved: it signs nobody in.
        /// </summary>
        public async Task MoveSharedLoginsToAsync(Guid owner, CancellationToken token = default)
        {
            string shared = Path.Combine(_folder.AndroidFolder, "sidecar");
            string marker = Path.Combine(shared, ".logins-moved-per-account");
            if (owner == Guid.Empty || File.Exists(marker))
                return;
            string target = Path.Combine(_folder.AndroidFolder, "sidecar-users", owner.ToString("N"));
            await Default.StopAsync("moving the owner's site logins into their own instance", token).ConfigureAwait(false);
            Directory.CreateDirectory(Path.Combine(target, "settings"));

            string jarFrom = Path.Combine(shared, "settings", "cookie_store.xml"), jarTo = Path.Combine(target, "settings", "cookie_store.xml");
            if (File.Exists(jarFrom) && !File.Exists(jarTo))
                File.Move(jarFrom, jarTo);
            string cfFrom = Path.Combine(shared, "settings", "cf_clearance_ua.xml"), cfTo = Path.Combine(target, "settings", "cf_clearance_ua.xml");
            if (File.Exists(cfFrom) && !File.Exists(cfTo))
                File.Copy(cfFrom, cfTo);
            // The browser profile every instance used before each got its own (KCEF's default under $HOME).
            string oldProfile = Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? "/config", ".config", "cef_user_data");
            string profileTo = Path.Combine(target, "cef_profile");
            if (Directory.Exists(oldProfile) && !Directory.Exists(profileTo))
                Directory.Move(oldProfile, profileTo);

            File.WriteAllText(marker, DateTime.UtcNow.ToString("o"));
            _logger.LogInformation("Moved the shared sidecar's sign-ins (cookie jar, browser profile) into the owner's own instance.");
        }

        private void StartReaper()
        {
            if (_reaper != null)
                return;
            _reaper = Task.Run(async () =>
            {
                while (!_reaperCts.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromMinutes(1), _reaperCts.Token).ConfigureAwait(false);
                        foreach (SidecarProcessManager m in _users.Values.Where(m => m.IsReady && DateTime.UtcNow - m.LastUsedAt > IdleStop))
                        {
                            SidecarClient.SidecarStatus? st = await m.GetStatusAsync(_reaperCts.Token).ConfigureAwait(false);
                            if (st is { Busy: > 0 })
                                continue;
                            await m.StopAsync($"idle for {IdleStop.TotalMinutes:0} minutes", _reaperCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { _logger.LogWarning(ex, "Sidecar idle check failed; continuing."); }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            try { _reaperCts.Cancel(); } catch { }
            try { if (_reaper != null) await _reaper.ConfigureAwait(false); } catch { }
            foreach (SidecarProcessManager m in _users.Values)
                await m.DisposeAsync().ConfigureAwait(false);
            await Default.DisposeAsync().ConfigureAwait(false);
        }
    }
}
