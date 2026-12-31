using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Text;
using Mihon.ExtensionsBridge.Core.Runtime;
using Mihon.ExtensionsBridge.Core.Services;
using Mihon.ExtensionsBridge.Models.Abstractions;
using Mihon.ExtensionsBridge.Core.Abstractions;

namespace Mihon.ExtensionsBridge.Core.Extensions
{
    public static class Extensions
    {
        public static IServiceCollection AddExtensionsBridge(this IServiceCollection services)
        {
            services.AddSingleton<IWorkingFolderStructure, WorkingFolderStructure>();
            services.AddSingleton<IDex2JarConverter, Dex2JarConverter>();
            services.AddScoped<IRepositoryDownloader, RepositoryDownloader>();
            services.AddHttpClient(nameof(RepositoryDownloader));
            services.AddSingleton<IInternalRepositoryManager, RepositoryManager>();
            services.AddSingleton<IInternalExtensionManager, ExtensionManager>();
            services.AddSingleton<IRepositoryManager, PublicProxyRepositoryManager>();
            services.AddSingleton<IExtensionManager, PublicProxyExtensionManager>();
            services.AddSingleton<IBridgeManager, BridgeManager>();
            services.AddHostedService<BridgeHost>();

            // The JVM sidecar is THE extension engine — the cutover is complete, so it is
            // no longer gated behind RENZO_USE_SIDECAR. Registered after BridgeHost so the
            // working folder is initialized before the sidecar starts.
            // One instance per account with site logins plus the shared one (SidecarPool).
            // SidecarProcessManager resolves to the SHARED instance, which holds no
            // logins: code that has not been made account-aware fails closed.
            services.AddSingleton(sp => new Runtime.Sidecar.SidecarPool(
                sp.GetRequiredService<IWorkingFolderStructure>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Sidecar")));
            services.AddSingleton(sp => sp.GetRequiredService<Runtime.Sidecar.SidecarPool>().Default);
            services.AddHostedService<Runtime.Sidecar.SidecarHostedService>();
            return services;
        }
    }
}
