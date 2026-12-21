using System.Net;
using Microsoft.AspNetCore.Mvc;
using RenzoBackend.Services.Scrobbling;
using RenzoBackend.Services.Scrobbling.Abstractions;
using RenzoBackend.Services.Scrobbling.Providers;

namespace RenzoBackend.Controllers;

/// <summary>
/// GET /api/scrobbler/oauth/return — where the static relay page sends the browser
/// after an AniList or MyAnimeList sign-in. Public (AuthMiddleware.IsPublicRoute):
/// the sign-in often finishes in a browser that isn't signed in here (Hub opens the
/// system browser), so the one-time random nonce in the state is what identifies
/// the user who started it. The client polls ScrobblerController.ProxyCallback.
/// </summary>
[ApiController]
[Route("api/scrobbler/oauth")]
public class ScrobblerOAuthReturnController : ControllerBase
{
    private readonly ScrobblerProviderFactory _providerFactory;
    private readonly ITokenStorageService _tokenStorage;
    private readonly ILogger<ScrobblerOAuthReturnController> _logger;

    public ScrobblerOAuthReturnController(ScrobblerProviderFactory providerFactory, ITokenStorageService tokenStorage,
        ILogger<ScrobblerOAuthReturnController> logger)
    {
        _providerFactory = providerFactory;
        _tokenStorage = tokenStorage;
        _logger = logger;
    }

    [HttpGet("return")]
    public async Task<ContentResult> Return()
    {
        var query = Request.Query.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        var pending = ScrobblerController.FindPending(NonceOf(query.GetValueOrDefault("state")));
        if (pending == null || pending.Done || pending.Error != null)
            return Page("This sign-in link has expired or was already used. Start it again from the app.", 400);

        var provider = _providerFactory.GetProvider(pending.Provider) as ProxyScrobblerProvider;
        if (provider == null)
            return Page("This tracker can't be connected here.", 400);

        if (query.TryGetValue("error", out var error))
        {
            pending.Error = $"{provider.DisplayName} sign-in was cancelled ({query.GetValueOrDefault("error_description") ?? error}).";
            return Page(pending.Error, 400);
        }

        var result = await provider.CompleteAsync(query, pending.Verifier);
        if (!result.Success || string.IsNullOrEmpty(result.AccessToken))
        {
            pending.Error = result.ErrorMessage ?? $"{provider.DisplayName} sign-in failed.";
            return Page(pending.Error, 502);
        }

        await _tokenStorage.StoreTokenResultAsync(pending.User, pending.Provider, result);
        pending.Done = true;
        _logger.LogInformation("Scrobbler {Provider} connected for user {User} (expires {Exp}).",
            provider.DisplayName, pending.User, result.ExpiresAt);
        return Page($"{provider.DisplayName} is connected. You can close this tab and go back to Renzo Shiori.", 200);
    }

    /// <summary>The nonce inside the base64url JSON state ({"r","n","p"}), or null.</summary>
    internal static string? NonceOf(string? state)
    {
        if (string.IsNullOrEmpty(state)) return null;
        try
        {
            string b64 = state.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Convert.FromBase64String(b64));
            return json?.GetValueOrDefault("n");
        }
        catch
        {
            return null;
        }
    }

    private ContentResult Page(string message, int status) => new()
    {
        StatusCode = status,
        ContentType = "text/html; charset=utf-8",
        Content = "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
                  + "<title>Renzo Shiori</title><style>body{font-family:system-ui,sans-serif;background:#0b0b0f;color:#e6e6ea;display:grid;place-items:center;min-height:100vh;margin:0}"
                  + "main{max-width:28rem;padding:2rem;text-align:center}a{color:#9ab4ff}</style></head><body><main><p>"
                  + WebUtility.HtmlEncode(message) + "</p><p><a href=\"/\">Open Renzo Shiori</a></p></main></body></html>",
    };
}
