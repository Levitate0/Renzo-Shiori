using RenzoBackend.Data;
using RenzoBackend.Services.Providers;
using Microsoft.EntityFrameworkCore;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RenzoBackend.Services.SiteAuth;

/// <summary>
/// A discovered coin/paid site: its display name, the web + API hosts pulled
/// from the extension itself, the login endpoint, and the form fields. Fields
/// marked <see cref="Confirmed"/> came from a login that actually worked and are
/// persisted locally; everything else is auto-discovered / best-effort.
/// </summary>
public class CoinSiteDefinition
{
    public string Provider { get; set; } = "";
    public string Domain { get; set; } = "";           // web host, e.g. ezmanga.org
    public string? ApiBase { get; set; }               // API host+base, e.g. https://vapi.ezmanga.org/api/v1
    public string LoginUrl { get; set; } = "";
    public string UsernameField { get; set; } = "email";
    public string PasswordField { get; set; } = "password";
    public string? CsrfPageUrl { get; set; }
    public string? CsrfField { get; set; }
    // Some login forms gate on the clicked <input type="submit" name="..." value="...">
    // being present in the POST body (e.g. to tell which of several forms on the
    // page was submitted) — a real browser includes it automatically, so a plain
    // username+password POST that omits it can get silently ignored server-side
    // while still returning 200 with a baseline session cookie, looking like
    // success. Optional: most sites don't need this.
    public string? SubmitField { get; set; }
    public string? SubmitValue { get; set; }
    public string SessionCookieName { get; set; } = "";
    public bool Confirmed { get; set; }
    /// <summary>
    /// The site answered the sign-in with "complete the captcha". The endpoint is
    /// right, but only a person can sign in, on the site itself; Renzo Shiori
    /// then works from the session cookie they paste.
    /// </summary>
    public bool CaptchaRequired { get; set; }
    /// <summary>
    /// No endpoint takes a sign-in POST (the site signs in from its own script,
    /// e.g. a Next.js server action), so the extensions' browser fills the
    /// site's own form instead (BrowserSignIn).
    /// </summary>
    public bool BrowserForm { get; set; }
}

/// <summary>
/// Builds the coin-site login list AT RUNTIME instead of from a hardcoded table:
///
///  1. A source is a coin site if its own preferences mention coins/locked/
///     premium/paid chapters (the extension advertises this itself).
///  2. Its web + API hosts are extracted from the extension APK on disk (the
///     URLs the extension talks to), with the series URL in the DB as a fallback.
///  3. A confirmed login definition (endpoint + field names that actually
///     worked) is persisted to a LOCAL file under the config dir —
///     site-logins.local.json — never committed to the repo. So new installable
///     sources light up automatically, and per-instance login details stay local.
/// </summary>
public class CoinSiteRegistry
{
    private readonly AppDbContext _db;
    private readonly ProviderCacheService _providerCache;
    private readonly SourceHostsService _hosts;
    private readonly ILogger _logger;
    private readonly string _localFile;
    private readonly string _extensionsDir;

    // A coin/paid source describes gated chapters with these words. Matched on
    // WORD BOUNDARIES — naive substring matching mis-fired ("bLOCKED uploader",
    // "genre BLOCK" contain "locked"/"block"). "coin(s)" also requires a
    // chapter/read context so a stray "coin" in flavor text can't trip it.
    private static readonly Regex CoinPattern =
        new(@"\b(locked|premium|paid|unlock|purchase|subscription|coins?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Preference phrases that are filters/blocklists, not coin gates — skipped.
    private static readonly Regex FilterPattern =
        new(@"\b(block|blocked|genre|genres|group|groups|uploader|uploaders|uuid|tag|tags|scanlator)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Field-name hints by login shape, applied when we can only discover the host.
    private static readonly string[] UserFieldGuesses = { "email", "username", "login", "log" };

    // Process-wide. The registry is per request, and each instance used to load
    // its own copy of the local file and write that whole copy back, so a long
    // refresh pass overwrote a login the owner saved meanwhile (review finding
    // 31). The lock also guards the scan caches below, which were already static.
    private static readonly object _lock = new();
    private static Dictionary<string, CoinSiteDefinition> _local = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (string? web, string? api)> _extractCache = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<long, string>? _coinScan;
    private static Dictionary<long, string>? _allScan;
    // The install's stamp the two scans above were taken at. They used to be
    // kept for the whole process, so an extension installed after startup
    // (Vortex Scans, 2026-10-24) wasn't recognised as a coin site until the
    // next restart.
    private static DateTime _scanStamp;
    private static bool _loaded;

    public CoinSiteRegistry(AppDbContext db, ProviderCacheService providerCache, SourceHostsService hosts,
        IConfiguration config, ILogger<CoinSiteRegistry> logger)
    {
        _db = db;
        _providerCache = providerCache;
        _hosts = hosts;
        _logger = logger;
        string runtimeDir = config["runtimeDirectory"] ?? ".";
        _localFile = Path.Combine(runtimeDir, "site-logins.local.json");
        _extensionsDir = Path.Combine(runtimeDir, config.GetValue("BridgeFolder", "mihon"), "extensions");
    }

    private void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_loaded)
                return;
            _loaded = true;
            try
            {
                if (File.Exists(_localFile))
                {
                    var list = JsonSerializer.Deserialize<List<CoinSiteDefinition>>(File.ReadAllText(_localFile));
                    if (list != null)
                        _local = list.ToDictionary(d => d.Provider, d => d, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read local site-logins file");
            }
        }
    }

    /// <summary>Persists a confirmed (or updated) login definition to the local file.</summary>
    public void SaveLocal(CoinSiteDefinition def)
    {
        EnsureLoaded();
        lock (_lock)
        {
            _local[def.Provider] = def;
            try
            {
                File.WriteAllText(_localFile,
                    JsonSerializer.Serialize(_local.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not write local site-logins file");
            }
        }
    }

    /// <summary>
    /// Every installed source that gates chapters behind coins, each with the
    /// best login definition we can assemble (local-confirmed > extracted >
    /// heuristic). Detection reads each source's own preferences, so a newly
    /// installed coin source appears automatically.
    /// </summary>
    public async Task<List<CoinSiteDefinition>> GetCoinSitesAsync(CancellationToken token = default)
    {
        EnsureLoaded();

        // Coin-detection is read from each extension's on-disk preferences.json
        // (keyed by SourceId) — NOT by loading every extension through the JVM
        // bridge, which took ~30s for the whole install and hung the UI.
        Dictionary<long, string> coinSourceDirs = ScanCoinSourceDirs();

        var result = new Dictionary<string, CoinSiteDefinition>(StringComparer.OrdinalIgnoreCase);
        List<Models.Database.ProviderStorageEntity> providers =
            await _providerCache.GetCachedProvidersAsync(token).ConfigureAwait(false);

        foreach (var p in providers)
        {
            if (result.ContainsKey(p.Name))
                continue;
            if (!long.TryParse(p.SourceSourceId, out long sid) || !coinSourceDirs.TryGetValue(sid, out string? extDir))
                continue;

            CoinSiteDefinition def = await BuildDefinitionAsync(p.Name, extDir, token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(def.Domain))
                result[p.Name] = def;
        }

        return result.Values.OrderBy(d => d.Provider).ToList();
    }

    /// <summary>
    /// Scans every extension's on-disk preferences.json for coin/paid-chapter
    /// language and returns SourceId -> extension directory for the matches.
    /// Cheap (filesystem + regex) and cached for the process lifetime keyed by
    /// the extensions dir's last-write time.
    /// </summary>
    private Dictionary<long, string> ScanCoinSourceDirs()
    {
        lock (_lock)
        {
            InvalidateScansIfInstallChanged();
            if (_coinScan != null)
                return _coinScan;
        }

        var map = new Dictionary<long, string>();
        try
        {
            if (Directory.Exists(_extensionsDir))
            {
                foreach (string prefFile in Directory.EnumerateFiles(_extensionsDir, "preferences.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(prefFile));
                        foreach (JsonElement src in doc.RootElement.EnumerateArray())
                        {
                            if (!src.TryGetProperty("SourceId", out JsonElement idEl))
                                continue;
                            long sid = idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64()
                                : long.TryParse(idEl.GetString(), out long s) ? s : 0;
                            if (sid == 0 || !src.TryGetProperty("Preferences", out JsonElement prefs))
                                continue;
                            if (PrefsLookCoinGated(prefs))
                                map[sid] = Path.GetDirectoryName(prefFile)!;
                        }
                    }
                    catch { /* skip an unreadable prefs file */ }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Coin-source scan failed");
        }

        lock (_lock) { _coinScan = map; }
        return map;
    }

    /// <summary>
    /// SourceId -> extension directory for EVERY installed source (no coin
    /// filter). Backs login support for sources that gate chapters without
    /// advertising it in their preferences (Keyoapp/Madara/WordPress themes).
    /// </summary>
    private Dictionary<long, string> ScanAllSourceDirs()
    {
        lock (_lock)
        {
            InvalidateScansIfInstallChanged();
            if (_allScan != null)
                return _allScan;
        }

        var map = new Dictionary<long, string>();
        try
        {
            if (Directory.Exists(_extensionsDir))
            {
                foreach (string prefFile in Directory.EnumerateFiles(_extensionsDir, "preferences.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(prefFile));
                        foreach (JsonElement src in doc.RootElement.EnumerateArray())
                        {
                            if (!src.TryGetProperty("SourceId", out JsonElement idEl))
                                continue;
                            long sid = idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64()
                                : long.TryParse(idEl.GetString(), out long s) ? s : 0;
                            if (sid == 0)
                                continue;
                            map[sid] = Path.GetDirectoryName(prefFile)!;
                        }
                    }
                    catch { /* skip an unreadable prefs file */ }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Source dir scan failed");
        }

        lock (_lock) { _allScan = map; }
        return map;
    }

    /// <summary>Called under <c>_lock</c>. Every install, update or removal rewrites the repository file.</summary>
    private void InvalidateScansIfInstallChanged()
    {
        DateTime stamp;
        try
        {
            string repo = Path.Combine(_extensionsDir, "local_repository.json");
            stamp = File.Exists(repo) ? File.GetLastWriteTimeUtc(repo) : DateTime.MinValue;
        }
        catch { return; }
        if (stamp == _scanStamp)
            return;
        _scanStamp = stamp;
        _coinScan = null;
        _allScan = null;
    }

    private static bool PrefsLookCoinGated(JsonElement prefs)
    {
        foreach (JsonElement pref in prefs.EnumerateArray())
        {
            string title = pref.TryGetProperty("Title", out var t) ? (t.GetString() ?? "") : "";
            string summary = pref.TryGetProperty("Summary", out var s) ? (s.GetString() ?? "") : "";
            string blob = title + " " + summary;
            if (FilterPattern.IsMatch(blob))
                continue;
            if (CoinPattern.IsMatch(blob))
                return true;
        }
        return false;
    }

    public async Task<CoinSiteDefinition?> GetDefinitionAsync(string provider, CancellationToken token = default)
    {
        var live = await LiveSiteAsync(provider, token).ConfigureAwait(false);
        CoinSiteDefinition? local = FreshLocal(provider, live);
        if (local is { Confirmed: true })
            return local;
        var all = await GetCoinSitesAsync(token).ConfigureAwait(false);
        var coin = all.FirstOrDefault(d => d.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase));
        if (coin != null)
            return coin;
        // Not auto-detected as a coin site — still resolve a definition for any
        // installed source so its login/cookie-paste works (many sites gate
        // chapters without saying so in their extension preferences).
        return await BuildForAnyProviderAsync(provider, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a best-effort login definition for any installed source by name,
    /// resolving its host from the extension APK or, failing that, a stored series
    /// URL. Returns null when no domain can be determined.
    /// </summary>
    private async Task<CoinSiteDefinition?> BuildForAnyProviderAsync(string provider, CancellationToken token)
    {
        string extDir = "";
        var providers = await _providerCache.GetCachedProvidersAsync(token).ConfigureAwait(false);
        var p = providers.FirstOrDefault(x => x.Name.Equals(provider, StringComparison.OrdinalIgnoreCase));
        if (p != null && long.TryParse(p.SourceSourceId, out long sid))
            ScanAllSourceDirs().TryGetValue(sid, out extDir!);
        CoinSiteDefinition def = await BuildDefinitionAsync(provider, extDir ?? "", token).ConfigureAwait(false);
        return string.IsNullOrEmpty(def.Domain) ? null : def;
    }

    /// <summary>
    /// Sites the user can add a login for: every auto-detected coin site, every
    /// enabled installed source, and any source they have series from (so gated
    /// chapters on Keyoapp/Madara/WordPress-style sites like Violet Scans can be
    /// unlocked even though those don't advertise a coin gate). Installed sources
    /// count on their own because coin detection reads preferences.json, which
    /// the sidecar never writes: Manta (2026-11-07, sign-in by Google, so pasted
    /// cookie only) was installed after the cutover and could not be chosen.
    /// Each entry is flagged as coin-detected or not.
    /// </summary>
    public async Task<List<(CoinSiteDefinition def, bool coin)>> GetLoginableSitesAsync(CancellationToken token = default)
    {
        var byName = new Dictionary<string, (CoinSiteDefinition def, bool coin)>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in await GetCoinSitesAsync(token).ConfigureAwait(false))
            byName[d.Provider] = (d, true);

        List<string> providersWithSeries = await _db.SeriesProviders
            .Where(a => a.Url != null && a.Url != "" && !a.IsLocal && !a.IsUnknown)
            .Select(a => a.Provider)
            .Distinct()
            .ToListAsync(token).ConfigureAwait(false);
        IEnumerable<string> installed = (await _providerCache.GetCachedProvidersAsync(token).ConfigureAwait(false))
            .Where(p => p.IsActive)
            .Select(p => p.Name);

        foreach (string name in providersWithSeries.Concat(installed).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (byName.ContainsKey(name))
                continue;
            CoinSiteDefinition? def = await BuildForAnyProviderAsync(name, token).ConfigureAwait(false);
            if (def != null)
                byName[name] = (def, false);
        }

        return byName.Values
            .OrderByDescending(x => x.coin)
            .ThenBy(x => x.def.Provider, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary><paramref name="api"/> when its host is <paramref name="domain"/> or a subdomain of it, else null.</summary>
    internal static string? SameSiteApi(string? api, string domain) =>
        api != null && Uri.TryCreate(api, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttps
            && Reader.AutoBuy.ChapterAutoBuyService.IsOnSiteHost(u.Host, domain)
            ? api
            : null;

    private async Task<CoinSiteDefinition> BuildDefinitionAsync(string provider, string extDir, CancellationToken token)
    {
        // Local confirmed definition wins outright (moved to the site's current
        // host first, if the extension has moved on).
        var site = await LiveSiteAsync(provider, token).ConfigureAwait(false);
        string? live = site.Host;
        CoinSiteDefinition? local = FreshLocal(provider, site);
        if (local is { Confirmed: true })
            return local;

        (string? web, string? api) = ExtractHosts(extDir);
        // The extension's own base URL beats a scan of its code (which can still
        // carry the old domain) and a stored series URL (which certainly does).
        if (live != null)
            web = "https://" + live;
        // Fall back to the domain of a series URL for this source.
        if (string.IsNullOrEmpty(web))
            web = await DomainFromSeriesUrlAsync(provider, token).ConfigureAwait(false);

        string domain = (web ?? "").Replace("https://", "").Replace("http://", "").TrimEnd('/');
        // The API host comes from a scan of strings in the extension's code,
        // and older builds carried other companies' API hosts (review finding
        // 105). The password is posted there, so only the site's own host or a
        // subdomain of it is accepted.
        api = SameSiteApi(api, domain);
        // Prefer the API host for the login POST (that's where these SPAs auth);
        // otherwise the web host.
        string loginBase = api ?? (string.IsNullOrEmpty(domain) ? "" : "https://" + domain);

        var def = new CoinSiteDefinition
        {
            Provider = provider,
            Domain = domain,
            ApiBase = api,
            LoginUrl = string.IsNullOrEmpty(loginBase) ? "" : loginBase.TrimEnd('/') + "/auth/login",
            UsernameField = "email",
            PasswordField = "password",
            CsrfPageUrl = string.IsNullOrEmpty(domain) ? null : "https://" + domain + "/",
            CsrfField = "_token",
            SessionCookieName = "",   // unknown until a login succeeds; empty = accept any new cookie
            Confirmed = false,
        };

        // Merge any locally-saved (unconfirmed) tweaks the user/system stored.
        lock (_lock)
        {
            if (_local.TryGetValue(provider, out var saved))
            {
                def.LoginUrl = string.IsNullOrEmpty(saved.LoginUrl) ? def.LoginUrl : saved.LoginUrl;
                def.UsernameField = saved.UsernameField;
                def.PasswordField = saved.PasswordField;
                def.SessionCookieName = saved.SessionCookieName;
                def.SubmitField = saved.SubmitField;
                def.SubmitValue = saved.SubmitValue;
                def.CaptchaRequired = saved.CaptchaRequired;
                def.BrowserForm = saved.BrowserForm;
                // Already moved to the live host by FreshLocal.
                if (!string.IsNullOrEmpty(saved.Domain)) def.Domain = saved.Domain;
                if (saved.ApiBase != null) def.ApiBase = saved.ApiBase;
            }
        }
        return def;
    }

    /// <summary>
    /// The host the installed extension uses for this provider now (its own base
    /// URL), or null when it isn't installed.
    /// </summary>
    /// <summary>
    /// The installed extension's current host for this provider, and the hosts
    /// earlier versions of the same source used.
    /// </summary>
    internal async Task<(string? Host, IReadOnlyCollection<string> Previous)> LiveSiteAsync(string provider, CancellationToken token)
    {
        List<Models.Database.ProviderStorageEntity> providers =
            await _providerCache.GetCachedProvidersAsync(token).ConfigureAwait(false);
        foreach (var p in providers.Where(x => x.Name.Equals(provider, StringComparison.OrdinalIgnoreCase)))
        {
            if (!long.TryParse(p.SourceSourceId, out long sid))
                continue;
            Uri? u = _hosts.CurrentBaseUrl(sid);
            if (u != null && !string.IsNullOrEmpty(u.Host))
                return (u.Host.ToLowerInvariant(), _hosts.PreviousHosts(sid));
        }
        return (null, Array.Empty<string>());
    }

    /// <summary>
    /// The locally saved definition for a provider, moved to the site's current
    /// host first when the extension has moved on. The move is saved, so the
    /// local file follows the site too: violetscans.org → violetmanga.com left
    /// every Violet Scans login POSTing to the old host, where the redirect
    /// turned the POST into a GET and the credentials never arrived.
    /// </summary>
    private CoinSiteDefinition? FreshLocal(string provider, (string? Host, IReadOnlyCollection<string> Previous) live)
    {
        EnsureLoaded();
        CoinSiteDefinition? saved;
        lock (_lock)
            _local.TryGetValue(provider, out saved);
        string? liveHost = live.Host;
        // Only off a host the extension itself has left. A login that followed
        // the site's own redirect ahead of an extension update is newer than
        // the extension, and must not be moved back.
        if (saved == null || string.IsNullOrEmpty(liveHost) || string.IsNullOrEmpty(saved.Domain) ||
            SourceHostsService.Normalize(saved.Domain) == SourceHostsService.Normalize(liveHost) ||
            !live.Previous.Contains(SourceHostsService.Normalize(saved.Domain)))
            return saved;
        string old = saved.Domain;
        RebaseTo(saved, liveHost);
        SaveLocal(saved);
        _logger.LogInformation("Site login {Provider}: the site moved from {Old} to {New}; its login settings now point there.",
            provider, old, liveHost);
        return saved;
    }

    /// <summary>
    /// Moves a definition from its domain to <paramref name="newHost"/>: the
    /// site's own URLs, and its subdomains (api.old → api.new). What was learned
    /// on the old host is tried first but no longer trusted until it works again,
    /// so discovery can still find a login that changed shape with the move.
    /// </summary>
    public static void RebaseTo(CoinSiteDefinition def, string newHost)
    {
        string oldHost = def.Domain;
        def.LoginUrl = RebaseUrl(def.LoginUrl, oldHost, newHost) ?? "";
        def.ApiBase = RebaseUrl(def.ApiBase, oldHost, newHost);
        def.CsrfPageUrl = RebaseUrl(def.CsrfPageUrl, oldHost, newHost);
        def.Domain = newHost;
        def.Confirmed = false;
        // A session cookie's name can be tied to the address: WordPress names it
        // wordpress_logged_in_ + md5(site URL), so Violet Scans' became a
        // different cookie on violetmanga.com, and logins that worked were
        // rejected for "not setting" the old one. Learn it again.
        def.SessionCookieName = "";
    }

    private static string? RebaseUrl(string? url, string oldHost, string newHost)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
            return url;
        string host = u.Host.ToLowerInvariant();
        string o = SourceHostsService.Normalize(oldHost);
        string target;
        if (SourceHostsService.Normalize(host) == o)
            target = newHost;
        else if (host.EndsWith("." + o, StringComparison.Ordinal))
            target = host[..^o.Length] + SourceHostsService.Normalize(newHost);
        else
            return url;
        return new UriBuilder(u) { Host = target }.Uri.AbsoluteUri;
    }

    /// <summary>Login/candidate URLs to try, in order, for a discovered site.</summary>
    public IEnumerable<string> CandidateLoginUrls(CoinSiteDefinition def)
    {
        var bases = new List<string>();
        if (def.ApiBase != null) bases.Add(def.ApiBase.TrimEnd('/'));
        if (!string.IsNullOrEmpty(def.Domain)) bases.Add("https://" + def.Domain);
        var seen = new HashSet<string>();
        // The confirmed/stored URL first.
        if (!string.IsNullOrEmpty(def.LoginUrl) && seen.Add(def.LoginUrl))
            yield return def.LoginUrl;
        foreach (string b in bases)
            foreach (string path in new[]
            {
                "/auth/login", "/login", "/api/auth/login", "/api/login", "/user/login", "/sign-in",
                // better-auth (the "vcomics"/Astro coin platform, e.g. Magus Manga)
                // — its sign-in endpoint doesn't match any of the classic shapes,
                // so without these a new site on that platform can't be discovered.
                "/api/auth/sign-in/email", "/auth/sign-in/email", "/sign-in/email",
            })
                if (seen.Add(b + path))
                    yield return b + path;
    }

    /// <summary>
    /// Pulls the web host and API base URL from the extension APK by scanning
    /// its dex for https URLs. Cached per package (the APK doesn't change).
    /// </summary>
    private (string? web, string? api) ExtractHosts(string extDir)
    {
        // Keyed by the APK and its timestamp, not the folder: an update replaces
        // the APK in place, and the folder key kept the old version's hosts.
        string? apk = null;
        string key = extDir;
        try
        {
            apk = Directory.Exists(extDir)
                ? Directory.EnumerateFiles(extDir, "*.apk", SearchOption.AllDirectories)
                    .OrderByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault()
                : null;
            if (apk != null)
                key = apk + "|" + File.GetLastWriteTimeUtc(apk).Ticks;
        }
        catch { /* fall back to the folder key */ }
        lock (_lock)
        {
            if (_extractCache.TryGetValue(key, out var cached))
                return cached;
        }

        string? web = null, api = null;
        try
        {
            if (apk != null)
            {
                var urls = new List<string>();
                using ZipArchive zip = ZipFile.OpenRead(apk);
                foreach (ZipArchiveEntry e in zip.Entries.Where(e => e.Name.EndsWith(".dex")))
                {
                    using Stream s = e.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    string text = System.Text.Encoding.Latin1.GetString(ms.ToArray());
                    urls.AddRange(Regex.Matches(text, @"https://[a-zA-Z0-9.]+(?:/[a-zA-Z0-9./_-]*)?")
                        .Select(m => m.Value));
                }
                // The API base is the shortest URL on an api./vapi.* host or one
                // that contains /api/. The web host is the most common bare host.
                api = urls.Where(u => Regex.IsMatch(u, @"https://(?:v?api|api-)\.", RegexOptions.IgnoreCase) || u.Contains("/api"))
                    .OrderBy(u => u.Length)
                    .FirstOrDefault();
                web = urls.Select(u => Regex.Match(u, @"https://[a-zA-Z0-9.]+").Value)
                    .Where(h => !h.Contains("api.") && !h.Contains("vapi.") &&
                                !h.Contains("github") && !h.Contains("gstatic") && !h.Contains("googleapis"))
                    .GroupBy(h => h).OrderByDescending(g => g.Count())
                    .Select(g => g.Key).FirstOrDefault();
                if (api != null)
                {
                    // Trim a trailing endpoint fragment to the base (…/api/v1).
                    Match b = Regex.Match(api, @"^(https://[a-zA-Z0-9.]+(?:/api(?:/v\d+)?)?)", RegexOptions.IgnoreCase);
                    if (b.Success) api = b.Groups[1].Value;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Host extraction failed for {Dir}", extDir);
        }

        var pair = (web, api);
        lock (_lock) { _extractCache[key] = pair; }
        return pair;
    }

    private async Task<string?> DomainFromSeriesUrlAsync(string provider, CancellationToken token)
    {
        string? url = await _db.LatestSeries.Where(a => a.Provider == provider && a.Url != null)
            .Select(a => a.Url).FirstOrDefaultAsync(token).ConfigureAwait(false);
        url ??= await _db.SeriesProviders.Where(a => a.Provider == provider && a.Url != null)
            .Select(a => a.Url).FirstOrDefaultAsync(token).ConfigureAwait(false);
        if (url == null)
            return null;
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? u) ? "https://" + u.Host : null;
    }

    /// <summary>The username-field guesses, for the login engine to try in turn.</summary>
    public static IReadOnlyList<string> UsernameFieldGuesses => UserFieldGuesses;
}
