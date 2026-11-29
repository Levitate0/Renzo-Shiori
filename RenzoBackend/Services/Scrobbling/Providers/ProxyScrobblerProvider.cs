using System.Net.Http.Json;
using RenzoBackend.Data;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Scrobbling.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace RenzoBackend.Services.Scrobbling.Providers;

/// <summary>
/// Abstract base class for scrobbler providers that use the central OAuth proxy
/// for authorization (token exchange/refresh) but call provider APIs directly
/// for search, read-state, and tracking operations.
/// </summary>
public abstract class ProxyScrobblerProvider : IScrobblerProvider
{
    protected readonly HttpClient _proxyHttpClient;
    protected HttpClient _apiHttpClient = null!; // Set by subclass constructors
    protected readonly ILogger _logger;
    protected readonly string _instanceKey;
    protected readonly string _proxyBaseUrl;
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

    // Cached across all provider instances so the key file is read/generated once.
    private static string? _resolvedInstanceKey;
    private static readonly object _instanceKeyLock = new();

    /// <summary>
    /// The identifier this instance presents to the scrobbler OAuth proxy. It only
    /// needs to be non-empty and STABLE (the proxy rejects an empty key and isolates
    /// tokens per key) — it is NOT pre-registered anywhere. So rather than making
    /// every deployer configure one, we honor an explicit Scrobbling:InstanceKey /
    /// Scrobbling__InstanceKey override, else read a persisted key from the config
    /// dir, else generate one and save it. Zero setup for a fresh container.
    /// </summary>
    private static string ResolveInstanceKey(IConfiguration configuration, ILogger logger)
    {
        string? configured = configuration.GetValue<string>("Scrobbling:Proxy:InstanceKey")
                             ?? configuration.GetValue<string>("Scrobbling:InstanceKey");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        lock (_instanceKeyLock)
        {
            if (!string.IsNullOrEmpty(_resolvedInstanceKey))
                return _resolvedInstanceKey;

            string dir = configuration["runtimeDirectory"] ?? ".";
            string path = Path.Combine(dir, "scrobbler-instance.key");
            try
            {
                if (File.Exists(path))
                {
                    string existing = File.ReadAllText(path).Trim();
                    if (!string.IsNullOrWhiteSpace(existing))
                        return _resolvedInstanceKey = existing;
                }
                string generated = Guid.NewGuid().ToString("N");
                File.WriteAllText(path, generated);
                logger.LogInformation("Scrobbler: generated a persistent instance key at {Path} (no manual config needed).", path);
                return _resolvedInstanceKey = generated;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Scrobbler: couldn't persist an instance key; using a per-session one.");
                return _resolvedInstanceKey = Guid.NewGuid().ToString("N");
            }
        }
    }

    protected ProxyScrobblerProvider(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ScrobblerProvider providerType,
        ILogger logger,
        ITokenStorageService tokenStorage,
        ScrobblerTokenProtector tokenProtector)
    {
        _proxyHttpClient = httpClientFactory.CreateClient("Scrobbler_Proxy");
        _logger = logger;
        _tokenStorage = tokenStorage;
        _tokenProtector = tokenProtector;

        _proxyBaseUrl = configuration.GetValue<string>("Scrobbling:ProxyUrl")?.TrimEnd('/')
                        ?? "https://renzo-apps.levitatemedia.top/auth";
        _instanceKey = ResolveInstanceKey(configuration, logger);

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


    // ── OAuth Proxy Methods (concrete) ──

    public async Task<ScrobblerAuthUrlResult> GetAuthorizationUrlAsync(string redirectUri, string state, string? requester = null)
    {
        // Headers on this request only: setting them on the shared client's
        // defaults let two concurrent sign-ins swap them.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_proxyBaseUrl}/api/oauth/{_providerName}/url");
        request.Headers.Add("X-Instance-Key", _instanceKey);
        // Tell the (now container-hosted) proxy the PUBLIC base URL so the OAuth
        // redirect_uri it registers matches the admin's provider app. Derived from the
        // caller's public request host (passed as redirectUri by ScrobblerController).
        if (Uri.TryCreate(redirectUri, UriKind.Absolute, out var pubUri))
            request.Headers.Add("X-Public-Base", $"{pubUri.Scheme}://{pubUri.Authority}");
        // Per user, so the broker never hands two of this install's users the
        // same pending sign-in (review findings 12, 24).
        if (!string.IsNullOrEmpty(requester))
            request.Headers.Add("X-Instance-User", requester);

        // Proxy generates its own state and redirectUri — no body needed
        var response = await _proxyHttpClient.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ProxyAuthUrlResponse>();

        return new ScrobblerAuthUrlResult
        {
            AuthUrl = result?.AuthUrl ?? string.Empty,
            State = result?.State ?? state
        };
    }

    public async Task<ScrobblerTokenResult> ExchangeCodeAsync(string code, string redirectUri)
    {
        // ExchangeCodeAsync is called by ProxyCallback with the OAuth STATE as
        // the "code" (the proxy already exchanged the real code). It used to read
        // a [ThreadStatic] set by the caller, which doesn't follow an await: the
        // continuation could see another request's state and fetch another
        // user's tokens (review finding 24).
        var state = code;

        var request = new { state, instanceKey = _instanceKey };

        var response = await _proxyHttpClient.PostAsJsonAsync(
            $"{_proxyBaseUrl}/api/oauth/{_providerName}/token", request);

        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<ProxyErrorResponse>();
            return new ScrobblerTokenResult
            {
                Success = false,
                ErrorMessage = error?.Error ?? "Failed to retrieve tokens from proxy"
            };
        }

        var result = await response.Content.ReadFromJsonAsync<ProxyTokenResponse>();
        return new ScrobblerTokenResult
        {
            Success = true,
            AccessToken = result?.AccessToken,
            RefreshToken = result?.RefreshToken,
            ExpiresAt = result?.ExpiresAt
        };
    }

    public async Task<ScrobblerTokenResult> RefreshTokenAsync(string refreshToken)
    {
        var request = new { refreshToken };

        _proxyHttpClient.DefaultRequestHeaders.Remove("X-Instance-Key");
        _proxyHttpClient.DefaultRequestHeaders.Add("X-Instance-Key", _instanceKey);

        var response = await _proxyHttpClient.PostAsJsonAsync(
            $"{_proxyBaseUrl}/api/oauth/{_providerName}/refresh", request);

        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<ProxyErrorResponse>();
            return new ScrobblerTokenResult
            {
                Success = false,
                ErrorMessage = error?.Error ?? "Failed to refresh token via proxy"
            };
        }

        var result = await response.Content.ReadFromJsonAsync<ProxyTokenResponse>();
        return new ScrobblerTokenResult
        {
            Success = true,
            AccessToken = result?.AccessToken,
            RefreshToken = result?.RefreshToken,
            ExpiresAt = result?.ExpiresAt
        };
    }
    public string GetUserExternalKey(string externalSeriesId) => $"{_userId}:{externalSeriesId}";

    public Task<bool> ValidateApiKeyAsync(string apiKey) => Task.FromResult(false);

    public async Task<bool> ValidateTokenAsync(CancellationToken token = default)
    {
        try
        {
            _proxyHttpClient.DefaultRequestHeaders.Remove("X-Instance-Key");
            _proxyHttpClient.DefaultRequestHeaders.Add("X-Instance-Key", _instanceKey);

            var response = await _proxyHttpClient.GetAsync(
                $"{_proxyBaseUrl}/api/oauth/{_providerName}/validate", token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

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

    private class ProxyAuthUrlResponse
    {
        public string AuthUrl { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
    }

    private class ProxyTokenResponse
    {
        public string AccessToken { get; set; } = string.Empty;
        public string? RefreshToken { get; set; }
        public DateTime? ExpiresAt { get; set; }
    }

    private class ProxyErrorResponse
    {
        public string Error { get; set; } = string.Empty;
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