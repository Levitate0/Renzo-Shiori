using System.Net.Http.Json;
using RenzoBackend.Data;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Scrobbling.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace RenzoBackend.Services.Scrobbling.Providers;

/// <summary>
/// Base for the OAuth trackers (AniList, MyAnimeList). Both use public clients,
/// as Suwayomi and Mihon do: AniList's implicit grant and a MAL "other" app with
/// PKCE have no client secret, so this server talks to them directly with no
/// broker. Both send the browser back to one static relay page
/// (<see cref="RelayUrl"/>), which forwards to the server named in the state.
/// </summary>
public abstract class ProxyScrobblerProvider : IScrobblerProvider
{
    protected HttpClient _apiHttpClient = null!; // Set by subclass constructors
    protected readonly ILogger _logger;
    protected readonly string _providerName;
    protected string? _accessToken;
    protected Guid? _userId;
    protected readonly ITokenStorageService _tokenStorage;
    protected readonly ScrobblerTokenProtector _tokenProtector;

    public ScrobblerProvider ProviderType { get; }
    public string DisplayName { get; }
    public string? Icon { get; }
    public string? Link => null;
    public string? LinkDescription => null;
    public virtual string? SeriesUrlTemplate => null;
    public virtual string? ImageTemplateUrl => null;
    public bool RequiresOAuth => true;
    public bool SupportsDirectAuth => false;

    public Task<ScrobblerTokenResult> AuthenticateDirectAsync(DirectAuthRequest request)
        => throw new NotSupportedException("Proxy providers do not support direct authentication.");

    public void SetAccessToken(string accessToken, Guid useruid)
    {
        _accessToken = accessToken;
        _userId = useruid;
    }

    protected ProxyScrobblerProvider(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ScrobblerProvider providerType,
        ILogger logger,
        ITokenStorageService tokenStorage,
        ScrobblerTokenProtector tokenProtector)
    {
        _logger = logger;
        _tokenStorage = tokenStorage;
        _tokenProtector = tokenProtector;

        ProviderType = providerType;
        DisplayName = providerType switch
        {
            ScrobblerProvider.AniList => "AniList",
            ScrobblerProvider.MyAnimeList => "MyAnimeList",
            ScrobblerProvider.Kitsu => "Kitsu",
            ScrobblerProvider.MangaDex => "MangaDex",
            _ => providerType.ToString()
        };
        Icon = providerType switch
        {
            ScrobblerProvider.MyAnimeList => ProviderIcons.MyAnimeList,
            ScrobblerProvider.AniList => ProviderIcons.AniList,
            ScrobblerProvider.Kitsu => ProviderIcons.Kitsu,
            ScrobblerProvider.MangaDex => ProviderIcons.MangaDex,
            _ => ProviderIcons.Placeholder
        };
        _providerName = providerType switch
        {
            ScrobblerProvider.AniList => "anilist",
            ScrobblerProvider.MyAnimeList => "myanimelist",
            ScrobblerProvider.Kitsu => "kitsu",
            ScrobblerProvider.MangaDex => "mangadex",
            _ => providerType.ToString().ToLowerInvariant()
        };
    }


    // ── OAuth (public clients, no secret) ──

    /// <summary>Static page both providers return to; it forwards to the server in the state.</summary>
    public const string RelayUrl = "https://renzo-ecosystem.levitatemedia.top/oauth/";
    // Public client ids: every sign-in shows them in the address bar anyway.
    internal const string AniListClientId = "60947";
    internal const string MalClientId = "5bc1cb61797bd992feb55dcfe0be064d";

    /// <summary>The provider's sign-in page. <paramref name="verifier"/> is the PKCE code (MAL only; MAL accepts only "plain").</summary>
    public string BuildAuthUrl(string state, string verifier) => ProviderType == ScrobblerProvider.AniList
        ? $"https://anilist.co/api/v2/oauth/authorize?client_id={AniListClientId}&response_type=token&state={Uri.EscapeDataString(state)}"
        : $"https://myanimelist.net/v1/oauth2/authorize?response_type=code&client_id={MalClientId}"
          + $"&code_challenge={verifier}&code_challenge_method=plain&state={Uri.EscapeDataString(state)}";

    /// <summary>What the relay forwarded, as tokens: AniList sends the token itself, MAL a code to exchange.</summary>
    public async Task<ScrobblerTokenResult> CompleteAsync(IReadOnlyDictionary<string, string> query, string verifier)
    {
        if (ProviderType == ScrobblerProvider.AniList)
        {
            if (!query.TryGetValue("access_token", out var accessToken) || string.IsNullOrEmpty(accessToken))
                return new ScrobblerTokenResult { Success = false, ErrorMessage = "AniList didn't return a token." };
            int.TryParse(query.GetValueOrDefault("expires_in"), out var seconds);
            return new ScrobblerTokenResult
            {
                Success = true,
                AccessToken = accessToken,
                ExpiresAt = seconds > 0 ? DateTime.UtcNow.AddSeconds(seconds) : null,
            };
        }
        if (!query.TryGetValue("code", out var code) || string.IsNullOrEmpty(code))
            return new ScrobblerTokenResult { Success = false, ErrorMessage = "MyAnimeList didn't return a code." };
        return await MalTokenAsync(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier });
    }

    public Task<ScrobblerAuthUrlResult> GetAuthorizationUrlAsync(string redirectUri, string state, string? requester = null)
        => throw new NotSupportedException("Use BuildAuthUrl: the redirect is the fixed relay page.");

    public Task<ScrobblerTokenResult> ExchangeCodeAsync(string code, string redirectUri)
        => throw new NotSupportedException("Use CompleteAsync.");

    public async Task<ScrobblerTokenResult> RefreshTokenAsync(string refreshToken) =>
        ProviderType == ScrobblerProvider.MyAnimeList
            ? await MalTokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken })
            // AniList tokens last a year and can't be refreshed: the user connects again.
            : new ScrobblerTokenResult { Success = false, ErrorMessage = "AniList sign-in expired. Connect again." };

    private async Task<ScrobblerTokenResult> MalTokenAsync(Dictionary<string, string> form)
    {
        form["client_id"] = MalClientId;
        try
        {
            using var response = await _apiHttpClient.PostAsync("https://myanimelist.net/v1/oauth2/token", new FormUrlEncodedContent(form));
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("MyAnimeList token request ({Grant}) failed: HTTP {Status}", form["grant_type"], (int)response.StatusCode);
                return new ScrobblerTokenResult { Success = false, ErrorMessage = $"MyAnimeList refused the sign-in (HTTP {(int)response.StatusCode})." };
            }
            var t = await response.Content.ReadFromJsonAsync<MalTokenResponse>();
            if (string.IsNullOrEmpty(t?.AccessToken))
                return new ScrobblerTokenResult { Success = false, ErrorMessage = "MyAnimeList didn't return a token." };
            return new ScrobblerTokenResult
            {
                Success = true,
                AccessToken = t.AccessToken,
                RefreshToken = t.RefreshToken,
                ExpiresAt = t.ExpiresIn > 0 ? DateTime.UtcNow.AddSeconds(t.ExpiresIn) : null,
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MyAnimeList token request ({Grant}) failed", form["grant_type"]);
            return new ScrobblerTokenResult { Success = false, ErrorMessage = "Couldn't reach MyAnimeList. Try again shortly." };
        }
    }

    public string GetUserExternalKey(string externalSeriesId) => $"{_userId}:{externalSeriesId}";

    public Task<bool> ValidateApiKeyAsync(string apiKey) => Task.FromResult(false);

    public Task<bool> ValidateTokenAsync(CancellationToken token = default) => Task.FromResult(!string.IsNullOrEmpty(_accessToken));

    // ── Token Lifecycle ──

    public async Task EnsureAuthenticatedAsync(Guid userId, CancellationToken token = default)
    {
        var (accessToken, refreshToken, expiresAt) = await _tokenStorage.LoadTokensAsync(userId, ProviderType, token);
        if (accessToken == null) return;

        SetAccessToken(accessToken, userId);

        if (expiresAt.HasValue && expiresAt.Value < DateTime.UtcNow.AddMinutes(5))
        {
            if (string.IsNullOrEmpty(refreshToken)) return;

            var refreshResult = await RefreshTokenAsync(refreshToken);
            if (refreshResult.Success && refreshResult.AccessToken != null)
            {
                var encryptedAccess = _tokenProtector.Encrypt(refreshResult.AccessToken);
                var encryptedRefresh = refreshResult.RefreshToken != null
                    ? _tokenProtector.Encrypt(refreshResult.RefreshToken)
                    : null;

                await _tokenStorage.PersistRefreshedTokensAsync(userId, ProviderType,
                    encryptedAccess, encryptedRefresh, refreshResult.ExpiresAt, token);
                SetAccessToken(refreshResult.AccessToken, userId);
            }
        }
    }

    // ── Abstract API Methods (implemented by subclasses) ──

    public abstract Task<List<ScrobblerSearchResult>> SearchSeriesAsync(string query, CancellationToken token = default);
    public abstract Task<Dictionary<decimal, float>> GetReadChaptersAsync(string externalSeriesId, CancellationToken token = default);
    public abstract Task<bool> SetReadChaptersAsync(string externalSeriesId, Dictionary<decimal, float> chapterState, CancellationToken token = default);
        
    // ── JSON Models ──

    private class MalTokenResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    }
}


/// <summary>
/// Shared configuration model for scrobbler providers that use ClientId/ClientSecret/ApiKey.
/// </summary>
internal class ScrobblerConfiguration
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? ApiKey { get; set; }
}