using Microsoft.EntityFrameworkCore;
using RenzoBackend.Data;
using RenzoBackend.Models.Database;
using System.Security.Claims;

namespace RenzoBackend.Services.Auth;

/// <summary>
/// Authentication middleware that handles both JWT-based auth and header-based user selection.
/// </summary>
public class AuthMiddleware
{
    private readonly RequestDelegate _next;

    public AuthMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IServiceProvider serviceProvider)
    {
        //string pathStr = context.Request.Path.Value?.TrimEnd('/') ?? "";

        // Always allow routes that use path-based user resolution (OPDS, MCP)
        if (IsBypassRoute(context.Request.Path))
        {
            await _next(context);
            return;
        }

        // Skip auth for public endpoints
        if (IsPublicRoute(context.Request.Path, context.Request.Method))
        {
            await _next(context);
            return;
        }
        /*
        if (!pathStr.StartsWith("/api/"))
        {
            await _next(context);
            return;
        }*/
        using var scope = serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = scope.ServiceProvider.GetRequiredService<Services.Settings.SettingsService>();
        var jwtService = scope.ServiceProvider.GetRequiredService<JwtTokenService>();

        // Fail CLOSED: if the settings can't be read (a busy database at startup),
        // treating sign-in as off would let an X-Renzo-User header pick any user.
        bool authEnabled;
        try
        {
            authEnabled = (await settings.GetSettingsAsync()).AuthenticationEnabled;
        }
        catch (Exception ex)
        {
            scope.ServiceProvider.GetRequiredService<ILogger<AuthMiddleware>>()
                .LogWarning(ex, "Settings unreadable; answering 503 rather than skipping sign-in");
            context.Response.StatusCode = 503;
            context.Response.Headers.RetryAfter = "5";
            return;
        }

        // SignalR hub connections (WebSocket upgrades) can't carry the
        // X-Renzo-User header the no-auth mode otherwise relies on — browsers
        // don't allow custom headers on a raw WS handshake. The frontend already
        // mints a short-lived image-scoped JWT for this (same one used for <img>
        // tags) and passes it as `?access_token=` regardless of whether full
        // password auth is toggled on, since image tokens are validated purely by
        // JWT signature and don't depend on that setting. Check it FIRST, before
        // branching on authEnabled, so hub connections resolve to a real user
        // (and therefore only see their own library's activity) in both auth
        // modes — previously this only worked when authEnabled was true, so every
        // hub connection in the (default) no-auth deployment was unattributed and
        // every user's download progress broadcast to everyone.
        if (IsHubRoute(context.Request.Path))
        {
            string? hubToken = context.Request.Query["access_token"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(hubToken))
            {
                string? hubAuthHeader = context.Request.Headers["Authorization"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(hubAuthHeader) && hubAuthHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    hubToken = hubAuthHeader["Bearer ".Length..].Trim();
            }
            if (!string.IsNullOrWhiteSpace(hubToken))
            {
                ClaimsPrincipal? hubPrincipal = jwtService.ValidateImageToken(hubToken);
                Guid? hubUserId = hubPrincipal == null ? null : jwtService.GetUserIdFromPrincipal(hubPrincipal);
                UserEntity? hubUser = hubUserId == null ? null : await db.Users.FindAsync(hubUserId.Value);
                if (hubUser != null && hubUser.IsActive)
                {
                    context.Items["User"] = hubUser;
                    context.Items["AuthEnabled"] = authEnabled;
                    using (Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarScope.Enter(hubUser.Id))
                        await _next(context);
                    return;
                }
            }
            // No valid hub token — fall through to the normal auth-mode branches
            // below (covers the negotiate POST, which CAN carry the
            // X-Renzo-User header, and the authEnabled JWT path).
        }

        if (authEnabled)
        {
            ClaimsPrincipal? principal = null;
            // Only the full-scope session token is checked against the security
            // stamp. Image/hub tokens live 15 minutes, can only read images and
            // progress events, and can only be minted with a live session token —
            // which the stamp does end — so after a password change the last of
            // them dies on its own within minutes instead of 401ing every cover
            // the web has already cached a URL for.
            bool fullScope = false;

            // Primary path: full-scope session token via the Authorization header.
            // This is what every apiClient.ts fetch() call uses.
            string? authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                string headerToken = authHeader["Bearer ".Length..].Trim();
                principal = jwtService.ValidateToken(headerToken);
                fullScope = principal != null;
            }
            else
            {
                // Fallback path: a short-lived, image-scoped token via `?token=`
                // query string, for requests that can't set custom headers
                // (<img src="...">, etc.). Deliberately validated with
                // ValidateImageToken (audience "RenzoImages"), NOT the main
                // ValidateToken (audience "Renzo") - a full-power session
                // token dropped into a URL by mistake or by an attacker is
                // rejected here, since only tokens minted by
                // GenerateImageAccessToken carry the right audience. This
                // keeps the powerful, long-lived token out of URLs (and
                // therefore out of browser history / server access logs /
                // any intermediate proxy or CDN logs) entirely.
                //
                // Only on the image routes (AcceptsImageToken). It used to be
                // honoured on every route, so a leaked image URL - and these do
                // end up in history and logs - opened the whole API to whoever
                // held it for 15 minutes.
                string? queryToken = context.Request.Query["token"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(queryToken) && AcceptsImageToken(context.Request.Path, context.Request.Method))
                {
                    principal = jwtService.ValidateImageToken(queryToken);
                }
            }

            // SignalR hub connections: browsers cannot set an Authorization header
            // on a WebSocket upgrade, so the client supplies the same short-lived,
            // narrowly-scoped token used for <img> requests — as `access_token`
            // query on the socket, or as a Bearer header on the negotiate POST
            // (where the full-token validation above already rejected it, since
            // it carries the image audience). Accepted for hub routes ONLY: an
            // image-scoped token must never authorize regular API calls, and hub
            // traffic (job progress events) matches the image token's low-value-
            // if-leaked threat model.
            if (principal == null && IsHubRoute(context.Request.Path))
            {
                string? hubToken = context.Request.Query["access_token"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(hubToken) &&
                    !string.IsNullOrWhiteSpace(authHeader) &&
                    authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    hubToken = authHeader["Bearer ".Length..].Trim();
                }
                if (!string.IsNullOrWhiteSpace(hubToken))
                {
                    principal = jwtService.ValidateImageToken(hubToken);
                }
            }

            var authLogger = scope.ServiceProvider.GetRequiredService<ILogger<AuthMiddleware>>();
            bool hadHeader = !string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
            bool hadQueryToken = !string.IsNullOrWhiteSpace(context.Request.Query["token"].FirstOrDefault());

            if (principal == null)
            {
                authLogger.LogWarning("AUTH 401 (no principal) path={Path} bearer={Bearer} queryToken={QT}",
                    context.Request.Path, hadHeader, hadQueryToken);
                context.Response.StatusCode = 401;
                return;
            }

            Guid? userId = jwtService.GetUserIdFromPrincipal(principal);
            if (userId == null)
            {
                authLogger.LogWarning("AUTH 401 (no userId claim) path={Path}", context.Request.Path);
                context.Response.StatusCode = 401;
                return;
            }

            UserEntity? user = await db.Users.FindAsync(userId.Value);
            if (user == null || !user.IsActive)
            {
                authLogger.LogWarning("AUTH 401 (user {UserId} null/inactive) path={Path}", userId, context.Request.Path);
                context.Response.StatusCode = 401;
                return;
            }

            // A password change/reset or level change bumps the stamp, so access
            // tokens minted before it stop working now rather than at expiry.
            if (fullScope && !JwtTokenService.MatchesSecurityStamp(principal, user))
            {
                authLogger.LogInformation("AUTH 401 (stale security stamp for user {UserId}) path={Path}", userId, context.Request.Path);
                context.Response.StatusCode = 401;
                return;
            }

            context.Items["User"] = user;
            context.Items["AuthEnabled"] = true;
        }
        else
        {
            // Header-based user selection (auth disabled)
            string? username = context.Request.Headers["X-Renzo-User"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(username))
            {
                UserEntity? user = await db.Users.FirstOrDefaultAsync(u => u.Username == username && u.IsActive);
                if (user != null)
                {
                    context.Items["User"] = user;
                }
            }

            context.Items["AuthEnabled"] = false;
        }

        // Source calls in this request run as the signed-in account, on its own
        // sidecar when it has site logins (SidecarPool); nobody = the shared one.
        Guid acting = (context.Items["User"] as UserEntity)?.Id ?? Guid.Empty;
        using (Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarScope.Enter(acting))
            await _next(context);
    }

    private static bool IsHubRoute(PathString path) =>
        path.StartsWithSegments("/progress");

    /// <summary>
    /// Where the `?token=` image token may stand in for a session: plain reads of
    /// the URLs a client puts in an &lt;img src&gt; and so cannot send a header for.
    /// Those are the cached covers and icons (/api/image/{key}) and the three
    /// reader page images. Only the web uses this; Hub sends a header. Anything
    /// new loaded the same way has to be added here, or it 401s with sign-in on.
    /// </summary>
    internal static bool AcceptsImageToken(PathString path, string method)
    {
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
            return false;
        if (path.StartsWithSegments("/api/image", StringComparison.OrdinalIgnoreCase))
            return true;
        string p = (path.Value?.TrimEnd('/') ?? "").ToLowerInvariant();
        return p is "/api/reader/page" or "/api/reader/stream/page" or "/api/reader/preview/page";
    }

    internal static bool IsBypassRoute(PathString path)
    {
        // OPDS and MCP (/{opdsPath}/…) resolve the user from the path itself:
        // reader apps and AI tools can't send a JWT. Only an unguessable path
        // skips sign-in. Any "x/mcp" used to, and a two-word path was guessable.
        var first = (path.Value?.TrimStart('/') ?? "").Split('/')[0];
        if (OpdsPathGenerator.IsStrong(first))
            return true;
        // Container-hosted OAuth: the provider redirects the user's browser to
        // /oauth/{provider}/callback with no Renzo JWT — it must be reachable
        // unauthenticated. The forwarder + bundled proxy validate state/instance-key.
        if (path.StartsWithSegments("/oauth"))
            return true;
        return false;
    }

    internal static bool IsPublicRoute(PathString path, string method)
    {
        // EXACT match (after trimming a trailing slash), not prefix match: a loose
        // StartsWith let a crafted path like "/api/auth/statusX" or
        // "/api/auth/login/../users" slip past auth. These are all single, fixed
        // endpoints with no children, so exact matching loses nothing.
        string pathStr = (path.Value?.TrimEnd('/') ?? "").ToLowerInvariant();

        switch (pathStr)
        {
            // Public auth endpoints
            case "/api/auth/login":
            case "/api/auth/status":
            case "/api/auth/select-user":
            case "/api/auth/refresh":
            case "/api/auth/set-password":
            // Self-service password reset: rate-limited, non-enumerating, and
            // only act on a valid emailed token.
            case "/api/auth/forgot-password":
            case "/api/auth/reset-password":
            // Server discovery — lets clients validate an entered server address
            // (Jellyfin-style) before any credentials exist. Nothing sensitive.
            case "/api/system/info/public":
            // Build fingerprint for the clients' silent auto-refresh poller —
            // no auth so it works on the login screen and stays cheap to poll.
            case "/api/system/version":
            // TV pairing: the device has no credentials yet — that is the whole
            // point. Only these two are public; approve/deny/pending all require
            // a signed-in user, because the approver's identity is what gets
            // granted. Both are rate-limited, the user code is short-lived and
            // locks after a few misses, and possession of the user code alone
            // can never mint a session — only the secret device code can.
            case "/api/auth/tv/code":
            case "/api/auth/tv/poll":
                return true;
        }

        // Tracker sign-in return (AniList/MAL via the static relay page). Opened
        // in whatever browser did the sign-in, often not one signed in here; it
        // only accepts a one-time random state this server minted.
        if (method == "GET" && pathStr == "/api/scrobbler/oauth/return") return true;

        // First-user creation (only when no users exist)
        if (method == "POST" && pathStr == "/api/users/first") return true;

        // PUT /api/users/{id}/claim — exact 5-segment shape ["", api, users, {id}, claim]
        if (method == "PUT")
        {
            string[] seg = pathStr.Split('/');
            if (seg.Length == 5 && seg[1] == "api" && seg[2] == "users" && seg[4] == "claim")
                return true;
        }

        return false;
    }
}

public static class AuthMiddlewareExtensions
{
    public static IApplicationBuilder UseAuthMiddleware(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<AuthMiddleware>();
    }
}