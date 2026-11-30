using Mihon.ExtensionsBridge.Core.Runtime.Sidecar;

namespace RenzoBackend.Services.SiteAuth;

/// <summary>
/// One harvested cookie ready to inject: name, value, and the domain/path it
/// scopes to.
/// </summary>
public record HarvestedCookie(string Name, string Value, string Domain, string Path = "/", bool Secure = true);

/// <summary>
/// Puts site login cookies into the cookie jar the extensions actually run
/// against: the JVM sidecar's. (The old in-process IKVM jar is read by no source
/// since the sidecar cutover, so it is no longer written or read here.)
/// </summary>
public class CookieJarBridge
{
    private readonly ILogger _logger;
    private readonly SidecarProcessManager _sidecar;

    public CookieJarBridge(ILogger<CookieJarBridge> logger, SidecarProcessManager sidecar)
    {
        _logger = logger;
        _sidecar = sidecar;
    }

    /// <summary>
    /// Injects cookies into the live jar for a site. Returns the number added,
    /// 0 on failure so the caller records a failure rather than a green login.
    /// A cookie with the same name+domain replaces the old one.
    /// </summary>
    public int Inject(IEnumerable<HarvestedCookie> cookies)
    {
        try
        {
            _sidecar.EnsureStartedAsync().GetAwaiter().GetResult();
            int n = _sidecar.Client.InjectCookiesAsync(
                cookies.Select(c => new SidecarCookie(c.Name, c.Value, c.Domain, c.Path, c.Secure))).GetAwaiter().GetResult();
            if (n > 0)
                _logger.LogInformation("Injected {Count} cookies into the sidecar jar", n);
            return n;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inject cookies into the sidecar jar");
            return 0;
        }
    }

    /// <summary>
    /// Snapshots the cookies currently in the jar for a host, so a successful
    /// login's cookies can be persisted and re-injected after a restart.
    /// </summary>
    public List<HarvestedCookie> Snapshot(string host)
    {
        try
        {
            _sidecar.EnsureStartedAsync().GetAwaiter().GetResult();
            return _sidecar.Client.SnapshotCookiesAsync(host.TrimStart('.')).GetAwaiter().GetResult()
                .Select(c => new HarvestedCookie(c.Name, c.Value, c.Domain, c.Path, c.Secure)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not snapshot cookies from the sidecar for {Host}", host);
            return [];
        }
    }

    /// <summary>Removes every cookie for a host (used on "log out"/delete).</summary>
    public void ClearHost(string host)
    {
        try
        {
            _sidecar.EnsureStartedAsync().GetAwaiter().GetResult();
            _sidecar.Client.ClearCookiesAsync(host.TrimStart('.')).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clear sidecar cookies for {Host}", host);
        }
    }
}
