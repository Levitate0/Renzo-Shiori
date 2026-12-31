using Mihon.ExtensionsBridge.Core.Extensions;
using Mihon.ExtensionsBridge.Models;
using Mihon.ExtensionsBridge.Models.Abstractions;
using Microsoft.Extensions.Logging;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;

namespace RenzoBackend.Services.Bridge
{
    public class MihonBridgeService : IExtensionManager, IRepositoryManager
    {
        private readonly IBridgeManager _bridgeManager;
        private readonly IWorkingFolderStructure _workingFolderStructure;
        private readonly ILogger _logger;
        private readonly IServiceProvider _services;

        private ConcurrentDictionary<string, Lazy<Task<IExtensionInterop>>> extOps = [];

        /// <summary>Sidecar generation the cached interops were built against.</summary>
        private readonly ConcurrentDictionary<Guid, int> _interopGeneration = new();

        private Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarPool? Pool =>
            _services.GetService(typeof(Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarPool)) as Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarPool;

        /// <summary>
        /// extOps key: the sidecar instance the current call runs on (see
        /// SidecarScope) plus the extension name, so one account's interop (and
        /// the JVM holding its sign-ins) is never handed to another's call.
        /// </summary>
        private string OpKey(string name) =>
            (Pool?.KeyFor(Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarScope.Current) ?? Guid.Empty).ToString("N") + "|" + name;

        /// <summary>Drops <paramref name="name"/>'s cached interop on every instance.</summary>
        private void DropName(string name)
        {
            foreach (string k in extOps.Keys.Where(k => k.EndsWith("|" + name, StringComparison.Ordinal)).ToList())
                extOps.TryRemove(k, out _);
        }

        /// <summary>
        /// The sidecar JVM is restarted automatically when it dies, but a restarted
        /// process has NOTHING loaded — every interop cached here still refers to a
        /// source id that only existed in the dead JVM, so every call through it
        /// fails "Source &lt;id&gt; not loaded" until the whole container is restarted.
        /// (That is what wedged downloads and made the reader answer 404 for
        /// chapters it could otherwise stream.) Dropping the cache when the
        /// generation moves forces a rebuild, which re-loads the extension.
        /// </summary>
        private void DropInteropsIfSidecarRestarted()
        {
            if (Pool?.Current is not { } mgr)
                return;
            int generation = mgr.Generation;
            int known = _interopGeneration.TryGetValue(mgr.InstanceKey, out int g) ? g : -1;
            if (generation == known)
                return;
            string prefix = mgr.InstanceKey.ToString("N") + "|";
            var mine = extOps.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (known >= 0 && mine.Count > 0)
            {
                _logger.LogWarning(
                    "Sidecar {Instance} restarted (generation {Old} -> {New}) — dropping {Count} cached source interop(s) so they reload into the new JVM.",
                    mgr.Name, known, generation, mine.Count);
                foreach (string k in mine)
                    extOps.TryRemove(k, out _);
            }
            _interopGeneration[mgr.InstanceKey] = generation;
        }
        
        public Task<Preferences> GetPreferencesAsync(CancellationToken cancellationToken) => _bridgeManager.GetPreferencesAsync(cancellationToken);
        public Task SetPreferencesAsync(Preferences prefs, CancellationToken cancellationToken) => _bridgeManager.SetPreferencesAsync(prefs, cancellationToken);

        public MihonBridgeService(ILogger<MihonBridgeService> logger, IBridgeManager bridgeManager,
            IWorkingFolderStructure workingFolderStructure, IServiceProvider services)
        {

            _logger = logger;
            _bridgeManager = bridgeManager;
            _workingFolderStructure = workingFolderStructure;
            _services = services;
        }
        public Task<T?> MihonErrorWrapperAsync<T>(Func<Task<T>> func, string errorMessage, params object[] pars) where T : class, new()
            => MihonErrorWrapperAsync(func, null, errorMessage, pars);

        /// <summary>
        /// As above, but hands the swallowed exception to <paramref name="onError"/>
        /// first. Callers that must distinguish WHY a source call failed — a paid
        /// chapter is not a transient error and must not be retried — need the
        /// exception, which this wrapper otherwise absorbs.
        /// </summary>
        public async Task<T?> MihonErrorWrapperAsync<T>(Func<Task<T>> func, Action<Exception>? onError, string errorMessage, params object[] pars) where T : class, new()
        {
            try
            {
                return await func().ConfigureAwait(false);
            }
            catch (HttpRequestException httpEx)
            {
                onError?.Invoke(httpEx);
                object[] pars2 = pars.ToArray();
                Array.Resize(ref pars2, pars2.Length + 1);
                pars2[^1] = httpEx.StatusCode ?? HttpStatusCode.InternalServerError;
                _logger.LogError(errorMessage + " Http Error: {httperror}", pars2);
                return null;
            }
            catch (TaskCanceledException tce)
            {
                onError?.Invoke(tce);
                _logger.LogError(errorMessage + " Task was cancelled", pars);
                return null;
            }
            catch (OperationCanceledException oce)
            {
                onError?.Invoke(oce);
                _logger.LogError(errorMessage + " Operation was cancelled", pars);
                return null;
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                // IKVM-thrown Java exceptions surface with no .NET-visible stack —
                // a bare "java.lang.NullPointerException" line is undiagnosable.
                // Pull the Java-side stack (via reflection, so this assembly needs
                // no IKVM reference) so extension failures show WHERE they broke.
                string javaStack = ExtractJavaStack(ex);
                if (javaStack.Length > 0)
                {
                    object[] pars2 = pars.ToArray();
                    Array.Resize(ref pars2, pars2.Length + 1);
                    pars2[^1] = javaStack;
                    _logger.LogError(ex, errorMessage + " {javaStack}", pars2);
                }
                else
                    _logger.LogError(ex, errorMessage, pars);
                return null;
            }
        }

        /// <summary>Java-side stack frames of an IKVM Throwable, or "" when unavailable.</summary>
        private static string ExtractJavaStack(Exception ex)
        {
            try
            {
                var m = ex.GetType().GetMethod("getStackTrace", Type.EmptyTypes);
                if (m == null || m.Invoke(ex, null) is not Array frames || frames.Length == 0)
                    return "";
                var sb = new System.Text.StringBuilder("\nJava stack:");
                int n = 0;
                foreach (object? f in frames)
                {
                    if (f == null) continue;
                    sb.Append("\n  at ").Append(f);
                    if (++n >= 14) break;
                }
                return sb.ToString();
            }
            catch { return ""; }
        }

        // ── Extension version management (pin / rollback / sideload) ────────
        // The resilience layer for source extensions that break on update: hold a
        // known-good version (pin), switch between installed versions (rollback),
        // or install a patched APK directly (sideload) — auto-update never
        // replaces a pinned group.

        public List<RepositoryGroup> ListLocalExtensions() =>
            _bridgeManager.LocalExtensionManager.ListExtensions();

        public async Task<RepositoryGroup> SetExtensionVersionAsync(string name, string version, CancellationToken token = default)
        {
            RepositoryGroup group = _bridgeManager.LocalExtensionManager.FindExtension(name)
                ?? throw new KeyNotFoundException($"Extension '{name}' not found");
            int idx = group.Entries.FindIndex(e => e.Extension.Version == version);
            if (idx < 0)
                throw new KeyNotFoundException($"Version '{version}' is not installed for '{name}'");
            string latest = group.Entries.OrderByDescending(e => e.Extension.VersionCode).First().Extension.Version;
            // Choosing an older version pins the group so the hourly auto-update
            // can't immediately replace it again.
            if (version != latest)
                group.AutoUpdate = false;
            group.ActiveEntry = idx;
            group = await _bridgeManager.LocalExtensionManager.SetActiveExtensionVersionAsync(group, token).ConfigureAwait(false);
            DropName(name); // drop the stale cached interop
            return group;
        }

        public async Task<RepositoryGroup> SetExtensionAutoUpdateAsync(string name, bool enabled, CancellationToken token = default)
        {
            RepositoryGroup group = _bridgeManager.LocalExtensionManager.FindExtension(name)
                ?? throw new KeyNotFoundException($"Extension '{name}' not found");
            group.AutoUpdate = enabled;
            if (enabled)
            {
                // Un-pinning re-activates the newest installed version.
                var lastEntry = group.Entries.OrderByDescending(e => e.Extension.VersionCode).First();
                group.ActiveEntry = group.Entries.IndexOf(lastEntry);
            }
            group = await _bridgeManager.LocalExtensionManager.SetActiveExtensionVersionAsync(group, token).ConfigureAwait(false);
            DropName(name);
            return group;
        }

        public async Task<RepositoryGroup?> SideloadExtensionAsync(byte[] apk, CancellationToken token = default)
        {
            RepositoryGroup? group = await _bridgeManager.LocalExtensionManager.AddExtensionAsync(apk, true, token).ConfigureAwait(false);
            if (group == null)
                return null;
            // The sideloaded entry is appended last; make it active and pin the
            // group so auto-update can't replace the manual build.
            group.ActiveEntry = group.Entries.Count - 1;
            group.AutoUpdate = false;
            group = await _bridgeManager.LocalExtensionManager.SetActiveExtensionVersionAsync(group, token).ConfigureAwait(false);
            DropName(group.Name);
            return group;
        }

        private async Task<IExtensionInterop> GetFromNameAsync(string name, CancellationToken token = default)
        {
            DropInteropsIfSidecarRestarted();
            Lazy<Task<IExtensionInterop>> value = extOps.GetOrAdd(OpKey(name), _ =>
            {
                string nam = name;
                var allLocal = _bridgeManager.LocalExtensionManager.ListExtensions();
                var repo = allLocal.FirstOrDefault(a => a.Name.Equals(nam, StringComparison.OrdinalIgnoreCase));
                if (repo == null)
                    throw new InvalidOperationException($"Extension '{nam}' not found");
                return new Lazy<Task<IExtensionInterop>>(_bridgeManager.LocalExtensionManager.GetInteropAsync(repo, token));
            });
            return await value.Value.ConfigureAwait(false);
        }
        private async Task<IExtensionInterop> GetFromPackageAsync(string package, CancellationToken token = default)
        {
            DropInteropsIfSidecarRestarted();
            var allLocal = _bridgeManager.LocalExtensionManager.ListExtensions();
            var repo = allLocal.FirstOrDefault(a => a.GetActiveEntry().Extension.Package.Equals(package, StringComparison.OrdinalIgnoreCase));
            if (repo==null)
            {
                throw new InvalidOperationException("Package not found");
            }
            string repoName = repo.Name;
            Lazy<Task<IExtensionInterop>> value = extOps.GetOrAdd(OpKey(repoName), _ =>
            {
                var current = _bridgeManager.LocalExtensionManager.ListExtensions();
                var found = current.FirstOrDefault(a => a.Name.Equals(repoName, StringComparison.OrdinalIgnoreCase));
                if (found == null)
                    throw new InvalidOperationException($"Extension '{repoName}' not found");
                return new Lazy<Task<IExtensionInterop>>(_bridgeManager.LocalExtensionManager.GetInteropAsync(found, token));
            });
            return await value.Value.ConfigureAwait(false);
        }
        private async Task<ISourceInterop> GetFromNameAndSourceAsync(string nameandsource, CancellationToken token = default)
        {
            string[] split = nameandsource.Split("|");
            if (split.Length < 2)
                throw new InvalidOperationException("Invalid Name And Source");
            long source = 0;
            if (!long.TryParse(split[1], out source))
                throw new InvalidOperationException("Invalid Source Id");
            string name = split[0];
            IExtensionInterop extOp = await GetFromNameAsync(name, token).ConfigureAwait(false);
            if (extOp == null)
                throw new InvalidOperationException($"Extension '{name}' not found for source '{source}'");
            ISourceInterop? src = extOp.Sources.FirstOrDefault(a => a.Id == source);
            if (src == null)
                throw new InvalidOperationException($"Source '{source}' not found in extension '{name}'");
            return src!;
        }
        private async Task<ISourceInterop> GetFromMihonProviderIdAsync(string mihonproviderId, CancellationToken token = default)
        {
            string[] split = mihonproviderId.Split("|");
            if (split.Length < 2)
                throw new InvalidOperationException("Invalid Package And Source");
            long source = 0;
            if (!long.TryParse(split[1], out source))
                throw new InvalidOperationException("Invalid Source Id");
            string package = split[0];
            IExtensionInterop extOp = await GetFromPackageAsync(package, token).ConfigureAwait(false);
            if (extOp == null)
                throw new InvalidOperationException($"Extension '{package}' not found for source '{source}'");
            ISourceInterop? src = extOp.Sources.FirstOrDefault(a => a.Id == source);
            if (src == null)
                throw new InvalidOperationException($"Source '{source}' not found in extension '{package}'");
            return src!;
        }


        public Task<ISourceInterop> SourceFromProviderIdAsync(string mihonProviderName, CancellationToken token = default)
        {
            return GetFromMihonProviderIdAsync(mihonProviderName, token);
        }

        /// <summary>
        /// The source as <paramref name="actingUser"/> reaches it: on that account's
        /// own sidecar when it has site logins, else the shared one. Work on a series
        /// passes the series' OWNER, whoever triggered it (an Owner opening a user's
        /// series runs on that user's sign-ins, never their own).
        /// </summary>
        public async Task<ISourceInterop> SourceFromProviderIdAsync(string mihonProviderName, Guid actingUser, CancellationToken token = default)
        {
            using (Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarScope.Enter(actingUser))
                return await GetFromMihonProviderIdAsync(mihonProviderName, token).ConfigureAwait(false);
        }

        public Task<RepositoryGroup?> AddExtensionAsync(TachiyomiExtension extension, bool force = false, CancellationToken token = default)
        {
            return _bridgeManager.LocalExtensionManager.AddExtensionAsync(extension, force, token);
        }

        public Task<RepositoryGroup?> AddExtensionAsync(TachiyomiRepository repository, TachiyomiExtension extension, bool force = false, CancellationToken token = default)
        {
            return _bridgeManager.LocalExtensionManager.AddExtensionAsync(repository, extension, force, token);
        }

        public Task<RepositoryGroup?> AddExtensionAsync(byte[] apk, bool force = false, CancellationToken token = default)
        {
            return _bridgeManager.LocalExtensionManager.AddExtensionAsync(apk, force, token);
        }

        public Task<IExtensionInterop> GetInteropAsync(RepositoryGroup entry, CancellationToken token = default)
        {
            return GetFromNameAsync(entry.Name, token);
        }

        /// <summary>
        /// Extension settings are server-wide and Owner-only: read and written on
        /// the shared instance (every account instance copies them from there when
        /// it starts) and, on a save, also pushed into account instances running now.
        /// </summary>
        public async Task<IExtensionInterop> GetSharedInteropAsync(RepositoryGroup entry, CancellationToken token = default)
        {
            using (Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarScope.Enter(Guid.Empty))
                return await GetFromNameAsync(entry.Name, token).ConfigureAwait(false);
        }

        public async Task SavePreferencesEverywhereAsync(RepositoryGroup entry, List<Mihon.ExtensionsBridge.Models.Extensions.UniquePreference> prefs, CancellationToken token = default)
        {
            await (await GetSharedInteropAsync(entry, token).ConfigureAwait(false)).SavePreferencesAsync(prefs, token).ConfigureAwait(false);
            foreach (var mgr in Pool?.Running.Where(m => m.InstanceKey != Guid.Empty).ToList() ?? [])
            {
                try
                {
                    using (Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarScope.Enter(mgr.InstanceKey))
                        await (await GetFromNameAsync(entry.Name, token).ConfigureAwait(false)).SavePreferencesAsync(prefs, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Extension settings for {Name} not pushed to sidecar {Instance}; it gets them on its next start.", entry.Name, mgr.Name);
                }
            }
        }

        public List<RepositoryGroup> ListExtensions()
        {
            return _bridgeManager.LocalExtensionManager.ListExtensions();
        }

        public RepositoryGroup? FindExtension(string name)
        {
            return _bridgeManager.LocalExtensionManager.FindExtension(name);
        }

        public Task<bool> RemoveExtensionAsync(RepositoryGroup group, CancellationToken token = default)
        {
            return _bridgeManager.LocalExtensionManager.RemoveExtensionAsync(group, token);
        }

        public Task<RepositoryGroup?> RemoveExtensionVersionAsync(RepositoryEntry entry, CancellationToken token = default)
        {
            return _bridgeManager.LocalExtensionManager.RemoveExtensionVersionAsync(entry, token);
        }

        public Task<RepositoryGroup> SetActiveExtensionVersionAsync(RepositoryGroup group, CancellationToken token = default)
        {
            return _bridgeManager.LocalExtensionManager.SetActiveExtensionVersionAsync(group, token);
        }

        public Task<TachiyomiRepository> AddOnlineRepositoryAsync(TachiyomiRepository repository, CancellationToken token = default)
        {
            return _bridgeManager.OnlineRepositoryManager.AddOnlineRepositoryAsync(repository, token);
        }

        public List<TachiyomiRepository> ListOnlineRepositories()
        {
            return _bridgeManager.OnlineRepositoryManager.ListOnlineRepositories();
        }

        public Task RefreshAllRepositoriesAsync(CancellationToken token = default)
        {
            return _bridgeManager.OnlineRepositoryManager.RefreshAllRepositoriesAsync(token);
        }

        public Task<bool> RemoveOnlineRespositoryAsync(TachiyomiRepository repository, CancellationToken token = default)
        {
            return _bridgeManager.OnlineRepositoryManager.RemoveOnlineRespositoryAsync(repository, token);
        }
    }
}
