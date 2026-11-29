using System.Text.Json;
using RenzoBackend.Data;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Auth;
using RenzoBackend.Services.Scrobbling;
using RenzoBackend.Services.Scrobbling.Abstractions;
using RenzoBackend.Services.Scrobbling.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace RenzoBackend.Controllers;

[ApiController]
[Route("api/scrobbler")]
[RequireUserLevel(UserLevel.User)]
public class ScrobblerController : ControllerBase
{
    // Which user started each pending tracker sign-in, for ProxyCallback. In
    // memory: after a restart the user just starts the sign-in again.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Guid User, DateTime At)> PendingStates = new();
    private static readonly TimeSpan PendingStateTtl = TimeSpan.FromMinutes(30);

    internal static void RememberState(string? state, Guid userId)
    {
        if (string.IsNullOrEmpty(state)) return;
        DateTime now = DateTime.UtcNow;
        foreach (var kv in PendingStates)
            if (now - kv.Value.At > PendingStateTtl) PendingStates.TryRemove(kv.Key, out _);
        PendingStates[state] = (userId, now);
    }

    internal static bool StateBelongsTo(string? state, Guid userId) =>
        !string.IsNullOrEmpty(state) && PendingStates.TryGetValue(state, out var p)
        && p.User == userId && DateTime.UtcNow - p.At <= PendingStateTtl;

    /// <summary>An opaque per-user tag for the OAuth broker (a hash, not the id).</summary>
    internal static string RequesterTag(Guid userId) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("shiori-oauth:" + userId)))[..32].ToLowerInvariant();

    private readonly AppDbContext _db;
    private readonly ScrobblerProviderFactory _providerFactory;
    private readonly ITokenStorageService _tokenStorage;
    private readonly ScrobblerSyncService _syncService;
    private readonly SeriesMatchingService _matchingService;
    private readonly ILogger<ScrobblerController> _logger;

    public ScrobblerController(
        AppDbContext db,
        ScrobblerProviderFactory providerFactory,
        ITokenStorageService tokenStorage,
        ScrobblerSyncService syncService,
        SeriesMatchingService matchingService,
        ILogger<ScrobblerController> logger)
    {
        _db = db;
        _providerFactory = providerFactory;
        _tokenStorage = tokenStorage;
        _syncService = syncService;
        _matchingService = matchingService;
        _logger = logger;
    }

    private bool TryGetUserId(out Guid userId)
    {
        var user = HttpContext.Items["User"] as UserEntity;
        if (user != null)
        {
            userId = user.Id;
            return true;
        }
        userId = Guid.Empty;
        return false;
    }

    // ── Provider Listing ──

    /// <summary>
    /// GET /api/scrobbler/providers
    /// List available scrobbler providers with connection status.
    /// </summary>
    [HttpGet("providers")]
    public async Task<ActionResult<List<ScrobblerConfigDto>>> GetProviders()
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var configs = await _db.UserScrobblerConfigs
            .Where(c => c.UserId == userId)
            .ToListAsync();

        var allProviders = _providerFactory.GetAllProviders();
        var result = new List<ScrobblerConfigDto>();

        foreach (var provider in allProviders)
        {
            var config = configs.FirstOrDefault(c => c.Provider == provider.ProviderType);
            // For ComicVine, check if the API key setting exists in the DB
            bool isConnected = provider.ProviderType switch
            {
                ScrobblerProvider.ComicVine => _db.Settings.Any(s => s.Name == "Scrobbler_ComicVine_ApiKey" && s.Value != ""),
                _ => config?.AccessToken != null
            };

            result.Add(new ScrobblerConfigDto
            {
                Provider = provider.ProviderType,
                DisplayName = provider.DisplayName,
                Icon = provider.Icon ?? "",
                Link = provider.Link,
                LinkDescription = provider.LinkDescription,
                SeriesUrlTemplate = provider.SeriesUrlTemplate,
                ImageTemplateUrl = provider.ImageTemplateUrl,
                IsEnabled = config?.IsEnabled ?? false,
                IsConnected = isConnected,
                AutoSync = config?.AutoSync ?? false,
                LastSyncAt = config?.LastSyncAt,
                LastUploadAt = config?.LastUploadAt,
                LastDownloadAt = config?.LastDownloadAt,
                SupportsDirectAuth = provider.SupportsDirectAuth
            });
        }

        return Ok(result);
    }

    // ── Config ──

    /// <summary>
    /// GET /api/scrobbler/config
    /// Get user's scrobbler configs (tokens excluded, only connection status).
    /// </summary>
    [HttpGet("config")]
    public async Task<ActionResult<List<ScrobblerConfigDto>>> GetConfigs()
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var configs = await _db.UserScrobblerConfigs
            .Where(c => c.UserId == userId)
            .ToListAsync();

        var allProviders = _providerFactory.GetAllProviders();
        var result = new List<ScrobblerConfigDto>();

        foreach (var provider in allProviders)
        {
            var config = configs.FirstOrDefault(c => c.Provider == provider.ProviderType);

            bool isConnected = provider.ProviderType switch
            {
                ScrobblerProvider.ComicVine => _db.Settings.Any(s => s.Name == "Scrobbler_ComicVine_ApiKey" && s.Value != ""),
                _ => config?.AccessToken != null
            };

            result.Add(new ScrobblerConfigDto
            {
                Provider = provider.ProviderType,
                DisplayName = provider.DisplayName,
                Icon = provider.Icon ?? "",
                Link = provider.Link,
                LinkDescription = provider.LinkDescription,
                SeriesUrlTemplate = provider.SeriesUrlTemplate,
                ImageTemplateUrl = provider.ImageTemplateUrl,
                IsEnabled = config?.IsEnabled ?? false,
                IsConnected = isConnected,
                AutoSync = config?.AutoSync ?? false,
                LastSyncAt = config?.LastSyncAt,
                LastUploadAt = config?.LastUploadAt,
                LastDownloadAt = config?.LastDownloadAt,
                SupportsDirectAuth = provider.SupportsDirectAuth
            });
        }
        result = result.OrderBy(a => a.DisplayName).ToList();
        return Ok(result);
    }

    /// <summary>
    /// PUT /api/scrobbler/config
    /// Update scrobbler config: enable/disable/auto-sync toggles.
    /// </summary>
    [HttpPut("config")]
    public async Task<ActionResult> UpdateConfig([FromBody] ScrobblerConfigUpdateDto update, [FromQuery] ScrobblerProvider provider)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var config = await _db.UserScrobblerConfigs
            .FirstOrDefaultAsync(c => c.UserId == userId && c.Provider == provider);

        if (config == null)
            return NotFound(new { message = "Provider config not found. Connect first." });

        if (update.IsEnabled.HasValue)
            config.IsEnabled = update.IsEnabled.Value;
        if (update.AutoSync.HasValue)
            config.AutoSync = update.AutoSync.Value;

        await _db.SaveChangesAsync();
        return Ok(new { message = "Config updated" });
    }

    // ── Direct Auth (Kitsu, MangaDex) ──

    /// <summary>
    /// POST /api/scrobbler/config/kitsu/direct
    /// Authenticate with Kitsu via email + password (public OAuth password grant).
    /// </summary>
    [HttpPost("config/kitsu/direct")]
    public async Task<ActionResult> KitsuDirectAuth([FromBody] KitsuDirectAuthDto dto)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var provider = _providerFactory.GetProvider(ScrobblerProvider.Kitsu);
        if (provider == null || !provider.SupportsDirectAuth)
            return BadRequest(new { message = "Kitsu direct auth not supported" });

        var tokenResult = await provider.AuthenticateDirectAsync(new DirectAuthRequest
        {
            Username = dto.Email,
            Password = dto.Password
        });

        if (!tokenResult.Success || tokenResult.AccessToken == null)
            return BadRequest(new { message = tokenResult.ErrorMessage ?? "Authentication failed" });

        // The token result from Kitsu has the refresh token as a raw token.
        // We need to wrap it in a ScrobblerRefreshPayload before storing.
        var kitsuTokenResult = new ScrobblerTokenResult
        {
            Success = tokenResult.Success,
            AccessToken = tokenResult.AccessToken,
            RefreshToken = JsonSerializer.Serialize(new ScrobblerRefreshPayload
            {
                RefreshToken = tokenResult.RefreshToken ?? string.Empty
            }),
            ExpiresAt = tokenResult.ExpiresAt
        };

        await _tokenStorage.StoreTokenResultAsync(userId, ScrobblerProvider.Kitsu, kitsuTokenResult);
        return Ok(new { connected = true });
    }

    /// <summary>
    /// POST /api/scrobbler/config/mangadex/direct
    /// Authenticate with MangaDex via username + password + personal client credentials.
    /// </summary>
    [HttpPost("config/mangadex/direct")]
    public async Task<ActionResult> MangaDexDirectAuth([FromBody] MangaDexDirectAuthDto dto)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var provider = _providerFactory.GetProvider(ScrobblerProvider.MangaDex);
        if (provider == null || !provider.SupportsDirectAuth)
            return BadRequest(new { message = "MangaDex direct auth not supported" });

        var tokenResult = await provider.AuthenticateDirectAsync(new DirectAuthRequest
        {
            Username = dto.Username,
            Password = dto.Password,
            ClientId = dto.ClientId,
            ClientSecret = dto.ClientSecret
        });

        if (!tokenResult.Success || tokenResult.AccessToken == null)
            return BadRequest(new { message = tokenResult.ErrorMessage ?? "Authentication failed" });

        // Pack the refresh token + personal client credentials into a JSON payload
        var mdTokenResult = new ScrobblerTokenResult
        {
            Success = tokenResult.Success,
            AccessToken = tokenResult.AccessToken,
            RefreshToken = JsonSerializer.Serialize(new ScrobblerRefreshPayload
            {
                RefreshToken = tokenResult.RefreshToken ?? string.Empty,
                ClientId = dto.ClientId,
                ClientSecret = dto.ClientSecret
            }),
            ExpiresAt = tokenResult.ExpiresAt
        };

        await _tokenStorage.StoreTokenResultAsync(userId, ScrobblerProvider.MangaDex, mdTokenResult);
        return Ok(new { connected = true });
    }

    // ── OAuth (AniList, MAL via proxy) ──

    /// <summary>
    /// POST /api/scrobbler/config/{provider}/authorize
    /// Get authorization URL for the provider.
    /// </summary>
    [HttpPost("config/{provider}/authorize")]
    public async Task<ActionResult<OAuthAuthorizeResponseDto>> Authorize(string provider)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();
        _logger.LogInformation("Scrobbler authorize requested for '{Provider}'.", provider);
        if (!Enum.TryParse<ScrobblerProvider>(provider, true, out var providerEnum))
            return BadRequest(new { message = "Invalid provider" });

        var scrobbler = _providerFactory.GetProvider(providerEnum);
        if (scrobbler == null)
            return BadRequest(new { message = "Provider not found" });

        if (!scrobbler.RequiresOAuth)
            return BadRequest(new { message = "Provider does not use OAuth. Use API key configuration instead." });

        if (scrobbler.SupportsDirectAuth)
            return BadRequest(new { message = "Provider uses direct authentication. Use the /direct endpoint instead." });

        var state = Guid.NewGuid().ToString("N");
        var redirectUri = $"{Request.Scheme}://{Request.Host}/api/scrobbler/config/{provider}/callback";

        try
        {
            var result = await scrobbler.GetAuthorizationUrlAsync(redirectUri, state, RequesterTag(userId));
            RememberState(result.State, userId);
            _logger.LogInformation("Scrobbler authorize for '{Provider}': got auth URL (len {Len}), state {State}.",
                provider, result.AuthUrl?.Length ?? 0, result.State);
            return Ok(new OAuthAuthorizeResponseDto
            {
                AuthUrl = result.AuthUrl,
                State = result.State
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scrobbler authorize for '{Provider}' failed building the auth URL (proxy unreachable / rejected?).", provider);
            return StatusCode(502, new { message = "Could not reach the OAuth service. Try again shortly." });
        }
    }

    /// <summary>
    /// GET /api/scrobbler/callback/{provider}
    /// Called by the OAuth proxy after successful code exchange (redirect).
    /// The proxy redirects here with ?state=xxx&provider=yyy.
    /// We retrieve the encrypted tokens from the proxy using the state.
    /// </summary>
    [HttpGet("callback/{provider}")]
    public async Task<ActionResult> ProxyCallback(string provider, [FromQuery] string state)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();
        // Only the user who started this sign-in may collect its tokens: any
        // signed-in caller could redeem any state (review findings 12, 24).
        if (!StateBelongsTo(state, userId))
            return StatusCode(403, new { message = "This sign-in was started by another session. Start it again." });

        if (!Enum.TryParse<ScrobblerProvider>(provider, true, out var providerEnum))
            return BadRequest(new { message = "Invalid provider" });

        var scrobbler = _providerFactory.GetProvider(providerEnum);
        if (scrobbler == null)
            return BadRequest(new { message = "Provider not found" });

        // The proxy already exchanged the code using its stored client_secret;
        // ExchangeCodeAsync gets the state as its "code" to fetch the tokens.
        var redirectUri = $"{Request.Scheme}://{Request.Host}/api/scrobbler/config/{provider}/callback";
        var tokenResult = await scrobbler.ExchangeCodeAsync(state, redirectUri);

        if (!tokenResult.Success || string.IsNullOrEmpty(tokenResult.AccessToken))
        {
            _logger.LogInformation("Scrobbler {Provider} callback for user {User}: proxy token retrieval not ready (state={State}): {Err}",
                provider, userId, state, tokenResult.ErrorMessage ?? "no access token");
            return BadRequest(new { message = tokenResult.ErrorMessage ?? "Failed to retrieve tokens from proxy" });
        }

        // Delegate encryption + storage to ITokenStorageService
        await _tokenStorage.StoreTokenResultAsync(userId, providerEnum, tokenResult);
        _logger.LogInformation("Scrobbler {Provider} connected for user {User} (token stored, expires {Exp}).",
            provider, userId, tokenResult.ExpiresAt);

        return Ok(new { connected = true });
    }

    /// <summary>
    /// POST /api/scrobbler/config/{provider}/callback
    /// Exchange OAuth code for tokens (native OAuth flow, no proxy — kept for compatibility).
    /// </summary>
    [HttpPost("config/{provider}/callback")]
    public async Task<ActionResult> Callback(string provider, [FromBody] OAuthCallbackRequestDto callback)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        if (!Enum.TryParse<ScrobblerProvider>(provider, true, out var providerEnum))
            return BadRequest(new { message = "Invalid provider" });

        var scrobbler = _providerFactory.GetProvider(providerEnum);
        if (scrobbler == null)
            return BadRequest(new { message = "Provider not found" });

        var redirectUri = $"{Request.Scheme}://{Request.Host}/api/scrobbler/config/{provider}/callback";
        var tokenResult = await scrobbler.ExchangeCodeAsync(callback.Code, redirectUri);

        if (!tokenResult.Success || tokenResult.AccessToken == null)
            return BadRequest(new { message = tokenResult.ErrorMessage ?? "Token exchange failed" });

        // Delegate encryption + storage to ITokenStorageService
        await _tokenStorage.StoreTokenResultAsync(userId, providerEnum, tokenResult);

        return Ok(new { connected = true });
    }

    /// <summary>
    /// DELETE /api/scrobbler/config/{provider}
    /// Disconnect provider: remove stored tokens, disable scrobbler.
    /// </summary>
    [HttpDelete("config/{provider}")]
    public async Task<ActionResult> Disconnect(string provider)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        if (!Enum.TryParse<ScrobblerProvider>(provider, true, out var providerEnum))
            return BadRequest(new { message = "Invalid provider" });

        var config = await _db.UserScrobblerConfigs
            .FirstOrDefaultAsync(c => c.UserId == userId && c.Provider == providerEnum);

        if (config != null)
        {
            config.AccessToken = null;
            config.RefreshToken = null;
            config.TokenExpiresAt = null;
            config.IsEnabled = false;
            config.AutoSync = false;
            await _db.SaveChangesAsync();
        }

        return Ok(new { message = "Disconnected" });
    }

    // ── Series Matching ──

    /// <summary>
    /// GET /api/scrobbler/matches
    /// Get series mapping status for all providers.
    /// </summary>
    [HttpGet("matches")]
    public async Task<ActionResult<List<SeriesMatchStatusDto>>> GetMatches()
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var result = await _matchingService.GetMatchStatusesAsync(userId);
        return Ok(result);
    }

    /// <summary>
    /// GET /api/scrobbler/matches/unmatched
    /// Get series that need manual matching, grouped by provider.
    /// </summary>
    [HttpGet("matches/unmatched")]
    public async Task<ActionResult<List<SeriesMatchStatusDto>>> GetUnmatched()
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var result = await _matchingService.GetUnmatchedSeriesAsync(userId);
        return Ok(result);
    }

    /// <summary>
    /// POST /api/scrobbler/matches/search
    /// Search external service for series.
    /// </summary>
    [HttpPost("matches/search")]
    public async Task<ActionResult<SeriesMatchSearchResultDto>> SearchExternal([FromBody] SeriesMatchSearchDto search)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var results = await _matchingService.SearchExternalSeriesAsync(userId, search.Provider, search.Query);
        return Ok(new SeriesMatchSearchResultDto
        {
            Provider = search.Provider,
            Results = results
        });
    }

    /// <summary>
    /// POST /api/scrobbler/matches/auto
    /// Trigger auto-matching for a provider.
    /// </summary>
    [HttpPost("matches/auto")]
    public async Task<ActionResult<AutoMatchResultDto>> AutoMatchAll([FromQuery] ScrobblerProvider provider)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var result = await _matchingService.AutoMatchAllAsync(userId, provider);
        return Ok(result);
    }

    /// <summary>
    /// POST /api/scrobbler/matches/auto/{seriesId}
    /// Trigger auto-matching for a single series.
    /// </summary>
    [HttpPost("matches/auto/{seriesId}")]
    public async Task<ActionResult> AutoMatchSeries(Guid seriesId)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        if (!await _matchingService.CanMatchAsync(userId, seriesId))
            return NotFound();

        await _matchingService.AutoMatchSeriesAsync(userId, seriesId);
        return Ok(new { message = "Auto-match completed" });
    }

    /// <summary>
    /// POST /api/scrobbler/matches/confirm
    /// User confirms a series match.
    /// </summary>
    [HttpPost("matches/confirm")]
    public async Task<ActionResult> ConfirmMatch([FromBody] ConfirmMatchRequestDto request)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        if (!await _matchingService.CanMatchAsync(userId, request.SeriesId))
            return NotFound();

        await _matchingService.ConfirmMatchAsync(userId, request.SeriesId,
            request.Provider, request.ExternalSeriesId, request.ExternalSeriesTitle);

        // Backfill: push the series' CURRENT read progress to the tracker right
        // away (IsEnabled-gated, explicit action), so linking a series reflects
        // what you've already read instead of waiting for the next chapter read.
        try
        {
            await _syncService.SyncForUserAndSeriesAsync(userId, request.SeriesId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Post-confirm backfill sync failed for series {SeriesId}", request.SeriesId);
        }

        return Ok(new { message = "Match confirmed" });
    }

    /// <summary>
    /// POST /api/scrobbler/matches/disable
    /// Mark series as ignored/disabled for a provider.
    /// </summary>
    [HttpPost("matches/disable")]
    public async Task<ActionResult> DisableLink([FromBody] DisableLinkRequestDto request)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        await _matchingService.DisableSeriesLinkAsync(userId, request.SeriesId, request.Provider);
        return Ok(new { message = "Link disabled" });
    }

    /// <summary>
    /// DELETE /api/scrobbler/matches/{seriesId}/{provider}
    /// Remove mapping, reset to Unmatched.
    /// </summary>
    [HttpDelete("matches/{seriesId}/{provider}")]
    public async Task<ActionResult> RemoveMapping(Guid seriesId, string provider)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        if (!Enum.TryParse<ScrobblerProvider>(provider, true, out var providerEnum))
            return BadRequest(new { message = "Invalid provider" });

        await _matchingService.RemoveMappingAsync(userId, seriesId, providerEnum);
        return Ok(new { message = "Mapping removed" });
    }

    // ── API Key Management (ComicVine) ──

    /// <summary>
    /// POST /api/scrobbler/config/comicvine/apikey
    /// Save the ComicVine API key to the database settings table.
    /// Owner only: it is ONE server-wide key every user's lookups run on.
    /// </summary>
    [HttpPost("config/comicvine/apikey")]
    [RequireUserLevel(UserLevel.Owner)]
    public async Task<ActionResult> SaveComicVineApiKey([FromBody] ComicVineApiKeyDto dto)
    {
        var setting = await _db.Settings
            .FirstOrDefaultAsync(s => s.Name == "Scrobbler_ComicVine_ApiKey");

        if (setting != null)
        {
            setting.Value = dto.ApiKey;
        }
        else
        {
            _db.Settings.Add(new SettingEntity
            {
                Name = "Scrobbler_ComicVine_ApiKey",
                Value = dto.ApiKey
            });
        }

        await _db.SaveChangesAsync();
        return Ok(new { message = "API key saved" });
    }

    // ── Sync ──

    /// <summary>
    /// POST /api/scrobbler/sync
    /// Trigger full manual sync for user.
    /// </summary>
    [HttpPost("sync")]
    public async Task<ActionResult> TriggerSync()
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        await _syncService.SyncForUserAsync(userId);
        return Ok(new { message = "Sync completed" });
    }

    /// <summary>
    /// GET /api/scrobbler/sync/status
    /// Get last sync timestamps per provider.
    /// </summary>
    [HttpGet("sync/status")]
    public async Task<ActionResult<List<SyncStatusDto>>> GetSyncStatus()
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();

        var result = await _matchingService.GetSyncStatusAsync(userId);
        return Ok(result);
    }
}