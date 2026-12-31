using Mihon.ExtensionsBridge.Core.Runtime.Sidecar;

namespace RenzoBackend.Services.SiteAuth;

/// <summary>
/// One harvested cookie ready to inject: name, value, and the domain/path it
/// scopes to.
/// </summary>
public record HarvestedCookie(string Name, string Value, string Domain, string Path = "/", bool Secure = true);

/// <summary>
/// Puts site login cookies into the cookie jar the extensions actually run
/// against: the account's OWN sidecar (SidecarPool). The shared instance, which
/// every account without logins uses, is never given a login cookie.
/// </summary>
public class CookieJarBridge
{
    private readonly ILogger _logger;
    private readonly SidecarPool _pool;

    public CookieJarBridge(ILogger<CookieJarBridge> logger, SidecarPool pool)
    {
        _logger = logger;
        _pool = pool;
    }

    /// <summary>The account's own instance, started; null for nobody or an account without logins.</summary>
    private SidecarProcessManager? Own(Guid userId)
    {
        if (!_pool.HasOwnInstance(userId))
        {
            _logger.LogWarning("Refused to touch the shared sidecar's cookies for account {User}: logins only go into the account's own instance.", userId);
            return null;
        }
        SidecarProcessManager mgr = _pool.For(userId);
        _pool.EnsureStartedAsync(mgr).GetAwaiter().GetResult();
        return mgr;
    }

    /// <summary>
    /// Injects cookies into the live jar for a site. Returns the number added,
    /// 0 on failure so the caller records a failure rather than a green login.
    /// A cookie with the same name+domain replaces the old one.
    /// </summary>
    public int Inject(Guid userId, IEnumerable<HarvestedCookie> cookies)
    {
        try
        {
            if (Own(userId) is not { } sidecar)
                return 0;
            int n = sidecar.Client.InjectCookiesAsync(
                cookies.Select(c => new SidecarCookie(c.Name, c.Value, c.Domain, c.Path, c.Secure))).GetAwaiter().GetResult();
            if (n > 0)
                _logger.LogInformation("Injected {Count} cookies into sidecar {Instance}", n, sidecar.Name);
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
    public List<HarvestedCookie> Snapshot(Guid userId, string host)
    {
        try
        {
            if (Own(userId) is not { } sidecar)
                return [];
            return sidecar.Client.SnapshotCookiesAsync(host.TrimStart('.')).GetAwaiter().GetResult()
                .Select(c => new HarvestedCookie(c.Name, c.Value, c.Domain, c.Path, c.Secure)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not snapshot cookies from the sidecar for {Host}", host);
            return [];
        }
    }

    /// <summary>Removes every cookie for a host (used on "log out"/delete).</summary>
    public void ClearHost(Guid userId, string host)
    {
        try
        {
            if (Own(userId) is not { } sidecar)
                return;
            sidecar.Client.ClearCookiesAsync(host.TrimStart('.')).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clear sidecar cookies for {Host}", host);
        }
    }
}
