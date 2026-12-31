using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using extension.bridge;
using Mihon.ExtensionsBridge.Core.Extensions;
using Mihon.ExtensionsBridge.Models;
using Mihon.ExtensionsBridge.Models.Abstractions;
using Mihon.ExtensionsBridge.Core.Abstractions;

namespace Mihon.ExtensionsBridge.Core.Runtime
{


    public class BridgeManager : IBridgeManager
    {
        private readonly IWorkingFolderStructure _workingFolderStructure;
        private readonly ILogger _logger;

        private readonly IExtensionManager _extensionsManager;
        private readonly IRepositoryManager _repositoryManager;
        private readonly IInternalExtensionManager _internalExtensionsManager;
        private readonly IInternalRepositoryManager _internalRepositoryManager;
        private readonly IServiceProvider _serviceProvider;
        private bool _initialized = false;

        public BridgeManager(IServiceProvider serviceProvider,
            IWorkingFolderStructure workingFolderStructure,
            IRepositoryManager repositoryManager,
            IExtensionManager extensionsManager,
            IInternalRepositoryManager internalRepositoryManager,
            IInternalExtensionManager internalExtensionsManager,
            ILogger<BridgeManager> logger)
        {
            _workingFolderStructure = workingFolderStructure;
            _repositoryManager = repositoryManager;
            _logger = logger;
            _extensionsManager = extensionsManager;
            _serviceProvider = serviceProvider;
            _internalExtensionsManager = internalExtensionsManager;
            _internalRepositoryManager = internalRepositoryManager;
        }

        private Dictionary<string, Dictionary<string, string>> MapMapToDictionary(java.util.Map map)
        {
            Dictionary<string, Dictionary<string, string>> overrides = [];
            foreach (string n in map.keySet().toArray())
            {
                java.util.Map innerMap = (java.util.Map)map.get(n);
                foreach (string k in innerMap.keySet().toArray())
                {
                    if (!overrides.ContainsKey(n))
                    {
                        overrides[n] = [];
                    }
                    overrides[n][k] = (string)innerMap.get(k);
                }
            }
            return overrides;
        }
        private java.util.Map DictionaryToMapMap(Dictionary<string, Dictionary<string, string>> dict)
        {
            java.util.Map map = new java.util.HashMap();
            foreach (var n in dict)
            {
                java.util.Map innerMap = new java.util.HashMap();
                foreach (var k in n.Value)
                {
                    innerMap.put(k.Key, k.Value);
                }
                map.put(n.Key, innerMap);
            }
            return map;
        }
        public bool IsDictionaryEqual(Dictionary<string, Dictionary<string, string>> src, Dictionary<string, Dictionary<string, string>> dst)
        {
            if (src.Count != dst.Count)
                return false;
            foreach (var n in src)
            {
                if (!dst.ContainsKey(n.Key))
                    return false;
                var innerSrc = n.Value;
                var innerDst = dst[n.Key];
                if (innerSrc.Count != innerDst.Count)
                    return false;
                foreach (var k in innerSrc)
                {
                    if (!innerDst.ContainsKey(k.Key))
                        return false;
                    if (innerDst[k.Key] != k.Value)
                        return false;
                }
            }
            return true;
        }
        public async Task SetPreferencesAsync(Mihon.ExtensionsBridge.Models.Preferences prefs, CancellationToken cancellationToken)
        {
            // ((Action)(() => {
                SettingsConfig.Settings config = new SettingsConfig.Settings();
                try
                {
                    config = ConfigKt.getSettings();
                }
                catch 
                {
                    // If we fail to load the config, we can assume it's the default config and continue with that. This can happen if the config file is missing or corrupted.
                }
                Dictionary<string, Dictionary<string, string>> overrides = MapMapToDictionary(config.getInterceptorOverrides());
                bool update = false;
                if (!IsDictionaryEqual(prefs.Interceptors, overrides))
                {
                    config.setInterceptorOverrides(DictionaryToMapMap(prefs.Interceptors));
                    update = true;
                }
                if (prefs.FlareSolverr != null)
                {
                    if (prefs.FlareSolverr.Enabled != config.getFlareSolverrEnabled())
                    {
                        config.setFlareSolverrEnabled(prefs.FlareSolverr.Enabled);
                        update = true;
                    }
                    if (prefs.FlareSolverr.Url != config.getFlareSolverrUrl())
                    {
                        config.setFlareSolverrUrl(prefs.FlareSolverr.Url ?? "http://127.0.0.1:8189");
                        update = true;
                    }
                    if (prefs.FlareSolverr.Timeout != config.getFlareSolverrTimeout())
                    {
                        config.setFlareSolverrTimeout(prefs.FlareSolverr.Timeout);
                        update = true;
                    }
                    if (prefs.FlareSolverr.SessionName != config.getFlareSolverrSessionName())
                    {
                        config.setFlareSolverrSessionName(prefs.FlareSolverr.SessionName);
                        update = true;
                    }
                    if (prefs.FlareSolverr.SessionTtl != config.getFlareSolverrSessionTtl())
                    {
                        config.setFlareSolverrSessionTtl(prefs.FlareSolverr.SessionTtl);
                        update = true;
                    }
                    if (prefs.FlareSolverr.AsResponseFallback != config.getFlareSolverrAsResponseFallback())
                    {
                        config.setFlareSolverrAsResponseFallback(prefs.FlareSolverr.AsResponseFallback);
                        update = true;
                    }
                }
                if (prefs.SocksProxy != null)
                {
                    if (prefs.SocksProxy.Enabled != config.getSocksProxyEnabled())
                    {
                        config.setSocksProxyEnabled(prefs.SocksProxy.Enabled);
                        update = true;
                    }
                    int version = prefs.SocksProxy.Version == 4 ? 4 : 5;
                    if (version != config.getSocksProxyVersion())
                    {
                        config.setSocksProxyVersion(version);
                        update = true;
                    }
                    int port = 0;
                    string originalPort = (string)config.getSocksProxyPort();
                    int.TryParse(originalPort, out port);
                    if (prefs.SocksProxy.Port != port)
                    {
                        // The NEW port: this wrote the old one back, so a proxy set
                        // here was applied as "host:" with no port at all.
                        string set = prefs.SocksProxy.Port == 0 ? "" : prefs.SocksProxy.Port.ToString();
                        config.setSocksProxyPort(set);
                        update = true;
                    }
                    if (prefs.SocksProxy.Host != config.getSocksProxyHost())
                    {
                        config.setSocksProxyHost(prefs.SocksProxy.Host ?? "");
                        update = true;
                    }
                    if (prefs.SocksProxy.Username != config.getSocksProxyUsername())
                    {
                        config.setSocksProxyUsername(prefs.SocksProxy.Username);
                        update = true;
                    }
                    if (prefs.SocksProxy.Password != config.getSocksProxyPassword())
                    {
                        config.setSocksProxyPassword(prefs.SocksProxy.Password);
                        update = true;
                    }
                }
                if (update)
                {
                    ConfigKt.setSettings(config);
                }
              //  SettingsConfig.Settings config2 = ConfigKt.getSettings();
            //})).InvokeInJavaContext();

            // JVM sidecar path: mirror the same network settings to the out-of-process engine so
            // CloudflareInterceptor sees flareSolverrEnabled (else it throws "Cloudflare bypass ...
            // disabled") and SOCKS/proxy apply. The sidecar keeps unspecified keys at their current value.
            if (_serviceProvider.GetService(typeof(Runtime.Sidecar.SidecarPool)) is Runtime.Sidecar.SidecarPool pool)
            {
                // Same map each sidecar gets on every (re)start — see
                // SidecarNetworkSettings, which exists so these two cannot drift.
                // Every running instance now; a stopped one reads it when it starts.
                var settings = Runtime.Sidecar.SidecarNetworkSettings.Build(prefs);
                if (settings.Count > 0)
                {
                    await pool.Default.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
                    foreach (Runtime.Sidecar.SidecarProcessManager sidecar in pool.Running.ToList())
                    {
                        try { await sidecar.Client.ConfigAsync(settings, cancellationToken).ConfigureAwait(false); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Failed to push network settings to sidecar {Instance}.", sidecar.Name); }
                    }
                }
            }

            await _workingFolderStructure.SavePreferencesAsync(prefs, cancellationToken);
        }
        public async Task<Mihon.ExtensionsBridge.Models.Preferences> GetPreferencesAsync(CancellationToken cancellationToken)
        {
            Mihon.ExtensionsBridge.Models.Preferences? prefs = await _workingFolderStructure.LoadPreferencesAsync(cancellationToken);
            if (prefs == null)
                return new Mihon.ExtensionsBridge.Models.Preferences();
            return prefs;
        }



        public async Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            if (_initialized)
            {
                _logger.LogInformation("Bridge Manager is already initialized.");
                return;
            }
            _logger.LogInformation("Bridge Manager initializing...");
            await _internalRepositoryManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
            await _internalExtensionsManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
            List<RepositoryEntry> entries = _internalExtensionsManager.ListExtensions().SelectMany(a => a.Entries).ToList();
            await _internalExtensionsManager.ValidateAndRecompileAsync(entries, cancellationToken).ConfigureAwait(false);
            await _internalRepositoryManager.RefreshAllRepositoriesAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Bridge Manager initialized.");
            _initialized = true;
        }

        public IExtensionManager LocalExtensionManager => _initialized ? _extensionsManager : throw new InvalidOperationException("Bridge Manager is not initialized.");
        public IRepositoryManager OnlineRepositoryManager => _initialized ? _repositoryManager : throw new InvalidOperationException("Bridge Manager is not initialized.");

        public bool Initialized => _initialized;

        public void SetMaxRequestsPerHost(int maxRequestsPerHost)
        {
            // 5 is OkHttp's default; 12 keeps per-host load short of what typically
            // trips rate-limiting on strict sources. Refuse to go below 5.
            int perHost = Math.Clamp(maxRequestsPerHost, 5, 12);

            // The JVM sidecar is what actually runs extensions now. The in-process
            // client tuned below stopped serving them at the cutover, so until this
            // push existed the setting changed nothing: the sidecar stayed on
            // OkHttp's default of 5 whatever the user chose (the log still said
            // "tuned"). The value also sizes the .NET-side image gate, and rides
            // the startup /config so a recycled JVM keeps it.
            Runtime.Sidecar.SidecarNetworkSettings.MaxRequestsPerHost = perHost;
            if (_serviceProvider.GetService(typeof(Runtime.Sidecar.SidecarPool)) is Runtime.Sidecar.SidecarPool pool)
            {
                _ = Task.Run(async () =>
                {
                    try { await pool.Default.EnsureStartedAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Shared sidecar did not start for the maxRequestsPerHost push."); }
                    foreach (Runtime.Sidecar.SidecarProcessManager sidecar in pool.Running.ToList())
                    {
                        try
                        {
                            await sidecar.Client.ConfigAsync(
                                new Dictionary<string, object?> { ["maxRequestsPerHost"] = perHost.ToString() },
                                CancellationToken.None).ConfigureAwait(false);
                            _logger.LogInformation("Sidecar {Instance} OkHttp maxRequestsPerHost set to {PerHost}.", sidecar.Name, perHost);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Could not push maxRequestsPerHost to sidecar {Instance}; it applies on the next start.", sidecar.Name);
                        }
                    }
                });
            }

            try
            {
                // Every extension shares one NetworkHelper (a Koin `single`) and thus
                // one OkHttpClient + Dispatcher. Reach that singleton via the Injekt
                // facade the bridge already uses, then mutate the live Dispatcher —
                // OkHttp applies both limits immediately, no client rebuild or restart.
                java.lang.Class nhClass = java.lang.Class.forName("eu.kanade.tachiyomi.network.NetworkHelper");
                object nhObj = uy.kohesive.injekt.InjektKt.getInjekt().getInstance(nhClass);
                var networkHelper = (eu.kanade.tachiyomi.network.NetworkHelper)nhObj;
                okhttp3.OkHttpClient client = networkHelper.getClient();
                okhttp3.Dispatcher dispatcher = client.dispatcher();
                // Lift the global ceiling (OkHttp default 64) so a raised per-host
                // limit isn't throttled by the total when many hosts are active.
                dispatcher.setMaxRequests(128);
                dispatcher.setMaxRequestsPerHost(perHost);
                _logger.LogInformation(
                    "OkHttp dispatcher tuned: maxRequestsPerHost={PerHost}, maxRequests=128", perHost);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not tune OkHttp maxRequestsPerHost; downloads keep OkHttp's default of 5.");
            }
        }

        public void Shutdown()
        {
            try
            {
                _logger.LogInformation("BridgeManager is shuting down.");
                // Best-effort: shutdown all extension interops via the internal manager
                try
                {
                    _internalExtensionsManager.ShutdownAsync(CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error while shutting down extension interops.");
                }
              
                _logger.LogInformation("BridgeManager shut down.");
            }
            catch
            {
                // swallow to avoid throwing during host shutdown
            }
        }
    }
}
