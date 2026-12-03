using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Mihon.ExtensionsBridge.Core.Runtime.Sidecar;
using RenzoBackend.Data;
using RenzoBackend.Extensions;
using RenzoBackend.Models;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.SiteAuth;

namespace RenzoBackend.Services.Reader.AutoBuy;

public sealed class AutoBuyResultDto
{
    /// <summary>"running" | "bought" | "failed" | "off" ("dry-run" for the diagnostic run).</summary>
    [JsonPropertyName("status")] public string Status { get; set; } = "failed";
    /// <summary>On failure: "no-login" | "signed-out" | "no-coins" | "no-button" | "not-confirmed" | "not-owner" | "unavailable".</summary>
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("provider")] public string? Provider { get; set; }
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    [JsonPropertyName("balance")] public decimal? Balance { get; set; }
    /// <summary>How the browser sign-in went, when one was needed (for the log).</summary>
    [JsonIgnore] public string? LoginOutcome { get; set; }
}

/// <summary>
/// Buys a paid chapter the owner has just reached in the reader, when auto-buy
/// is on for the series (or for the account, which a series can override).
///
/// Nothing here knows a site. The chapter page is opened in the extension
/// host's browser, which shares the extensions' cookie store and so the site
/// login; autobuy.js then does what a person would: finds the site's own
/// unlock/buy button for this one chapter, reads the price (and the balance,
/// when the page shows it), clicks, and confirms the site's dialog. A site
/// that keeps its sign-in outside cookies is signed in by filling its own form
/// with the saved login, unless a captcha is on it. Whether it worked is then
/// decided the same way as everywhere else: the reader asks the source for the
/// pages again, and pages coming back is the purchase.
///
/// Every requirement that isn't met comes back as a reason and a sentence for
/// the manual purchase screen.
/// </summary>
public class ChapterAutoBuyService
{
    // One purchase at a time across the server, and a failed chapter isn't
    // retried for a while: reopening it shows the same answer instead of
    // another browser run.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<(Guid, decimal), (DateTime At, AutoBuyResultDto Result)> RecentFailures = new();
    private static readonly TimeSpan FailureMemory = TimeSpan.FromMinutes(10);

    private readonly AppDbContext _db;
    private readonly ReaderPreviewService _reader;
    private readonly SiteCredentialProtector _protector;
    private readonly CoinSiteRegistry _registry;
    private readonly IServiceProvider _services;
    private readonly ILogger<ChapterAutoBuyService> _logger;

    public ChapterAutoBuyService(AppDbContext db, ReaderPreviewService reader, SiteCredentialProtector protector,
        CoinSiteRegistry registry, IServiceProvider services, ILogger<ChapterAutoBuyService> logger)
    {
        _db = db;
        _reader = reader;
        _protector = protector;
        _registry = registry;
        _services = services;
        _logger = logger;
    }

    /// <summary>What a purchase needs once the checks pass.</summary>
    private sealed record Plan(SeriesEntity Series, Guid OwnerId, SeriesProviderEntity Source, Chapter Chapter,
        SiteCredentialEntity? Cred, SidecarProcessManager Sidecar, Guid SpenderId, int MaxCoins);

    /// <summary>
    /// The answer that needs no browser, or null when there is a purchase to try:
    /// auto-buy off, not the owner, a failure remembered, no source to buy from,
    /// no login for it, no browser. The reader gets these at once (AutoBuyRunner),
    /// so it never shows "buying" for a chapter that won't be bought.
    /// </summary>
    public async Task<AutoBuyResultDto?> PrecheckAsync(Guid seriesId, decimal chapterNumber, UserEntity? requester, CancellationToken token, bool dryRun = false) =>
        (await PlanAsync(seriesId, chapterNumber, requester, dryRun, token).ConfigureAwait(false)).Answer;

    public async Task<AutoBuyResultDto> TryBuyAsync(Guid seriesId, decimal chapterNumber, UserEntity? requester, CancellationToken token, bool dryRun = false)
    {
        var (answer, plan) = await PlanAsync(seriesId, chapterNumber, requester, dryRun, token).ConfigureAwait(false);
        if (answer != null || plan == null)
            return answer ?? Fail("unavailable", "Couldn't work out where to buy this chapter.");

        if (!await IsOnSourceSiteAsync(plan.Source.Provider, plan.Chapter.Url!, token).ConfigureAwait(false))
        {
            _logger.LogWarning("Auto-buy {Series} ch {Chapter}: not opening the chapter link, it isn't an https page on {Provider}'s site.",
                plan.Series.Title, chapterNumber, plan.Source.Provider);
            return Fail("unavailable", $"This chapter's link isn't on {plan.Source.Provider}'s own site, so it can't be bought automatically.", plan.Source.Provider);
        }

        if (!await Gate.WaitAsync(TimeSpan.FromMinutes(3), token).ConfigureAwait(false))
            return Fail("unavailable", "Another chapter is being bought right now. Try again in a moment.", plan.Source.Provider);
        try
        {
            AutoBuyResultDto result = await BuyAsync(plan, seriesId, chapterNumber, plan.Source.Provider, plan.Chapter.Url!, dryRun, token)
                .ConfigureAwait(false);
            _logger.LogInformation("Auto-buy {Series} ch {Chapter} on {Provider}: {Status} {Reason}{Login}",
                plan.Series.Title, chapterNumber, plan.Source.Provider, result.Status, result.Reason ?? "",
                result.LoginOutcome == null ? "" : $" (browser sign-in: {result.LoginOutcome})");
            return result.Status == "bought" || dryRun ? result : Remember(seriesId, chapterNumber, result);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<(AutoBuyResultDto? Answer, Plan? Plan)> PlanAsync(Guid seriesId, decimal chapterNumber, UserEntity? requester, bool dryRun, CancellationToken token)
    {
        SeriesEntity? series = await _db.Series.AsNoTracking().Include(s => s.Sources)
            .FirstOrDefaultAsync(s => s.Id == seriesId, token).ConfigureAwait(false);
        if (series == null)
            return (Fail("unavailable", "Series not found."), null);

        // Coins and site logins belong to the series' owner.
        Guid ownerId = series.OwnerId;
        if (ownerId != Guid.Empty && requester != null && requester.Id != ownerId)
            return (new AutoBuyResultDto { Status = "off", Reason = "not-owner" }, null);
        // A legacy series nobody owns is in every library. Buying on it spends the
        // Owner's coins with the Owner's logins and only when the Owner asks; it
        // used to take ANY user's saved login, so anyone opening the chapter could
        // spend someone else's coins. No requester is guest mode (auth off), which
        // counts as the Owner everywhere else too.
        if (ownerId == Guid.Empty && requester != null && requester.Level != UserLevel.Owner)
            return (new AutoBuyResultDto { Status = "off", Reason = "not-owner" }, null);
        UserEntity? owner = ownerId != Guid.Empty
            ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == ownerId, token).ConfigureAwait(false)
            : requester ?? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Level == UserLevel.Owner, token).ConfigureAwait(false);
        Guid credUserId = owner?.Id ?? Guid.Empty;
        // The extension browser has ONE cookie jar per site, shared by every
        // account: the buy first runs on whatever session it already holds (and a
        // pasted cookie replaces it for everyone). So only the Owner's coins can be
        // safely spent through it; another user's "buy" would run on the Owner's
        // session. Until sessions are kept per user, auto-buy is the Owner's.
        if (owner != null && owner.Level != UserLevel.Owner)
            return (new AutoBuyResultDto { Status = "off", Reason = "not-owner" }, null);
        bool enabled = series.AutoBuyPaidChapters ?? owner?.GetAutoBuyPaidChapters() ?? false;
        if (!enabled && !dryRun)
            return (new AutoBuyResultDto { Status = "off" }, null);

        if (!dryRun && RecentFailures.TryGetValue((seriesId, chapterNumber), out var recent) && DateTime.UtcNow - recent.At < FailureMemory)
            return (recent.Result, null);

        // The owner's limits (finding 89): purchases per 24 hours, counted in
        // the database so a restart doesn't reset them, and coins per chapter
        // (checked by the page script before it presses anything).
        int maxPerDay = owner?.GetAutoBuyMaxPerDay() ?? UserPriorityPrefsExtensions.DefaultAutoBuyMaxPerDay;
        int maxCoins = owner?.GetAutoBuyMaxCoins() ?? UserPriorityPrefsExtensions.DefaultAutoBuyMaxCoins;
        if (!dryRun)
        {
            DateTime since = DateTime.UtcNow.AddDays(-1);
            int pressed = await _db.AutoBuyPurchases.AsNoTracking()
                .CountAsync(b => b.UserId == credUserId && b.At >= since, token).ConfigureAwait(false);
            if (pressed >= maxPerDay)
                return (Fail("limit", $"Auto-buy has bought {pressed} chapters in the last 24 hours, which is your daily limit. " +
                                      "Raise it under Account → Site Logins, or buy this chapter by hand."), null);
        }

        // Never press twice for one chapter: a press can spend coins without the
        // chapter ever opening here, and RecentFailures is lost on a restart
        // (2026-12-02: three presses on one Magus chapter across two deploys).
        if (!dryRun)
        {
            List<decimal> pressedHere = await _db.AutoBuyPurchases.AsNoTracking()
                .Where(b => b.SeriesId == seriesId)
                .Select(b => b.ChapterNumber).ToListAsync(token).ConfigureAwait(false);
            if (pressedHere.Contains(chapterNumber))
                return (Fail("already-pressed", "Auto-buy already pressed buy for this chapter once, so it won't spend coins on it again. " +
                                                "If the site shows it as yours, use \"I bought it — check again\"; otherwise buy it by hand."), null);
        }

        // Sources holding this chapter, paid ones first, then by priority.
        var holders = series.Sources
            .Where(p => !p.IsDisabled && !p.IsUninstalled && !p.IsLocal)
            .Select(p => (p, c: p.Chapters.FirstOrDefault(c => c.Number == chapterNumber && !c.IsDeleted
                                                               && Uri.IsWellFormedUriString(c.Url, UriKind.Absolute))))
            .Where(x => x.c != null)
            .ToList();
        if (holders.Count == 0)
            return (Remember(seriesId, chapterNumber, Fail("unavailable", "None of this series' sources has a link for this chapter to buy it from.")), null);
        // Only where a source says the chapter is paid: on a free copy the
        // only "Unlock" is a teaser for another chapter (finding 88).
        holders = holders
            .Where(x => x.c!.IsLocked || ModelExtensions.IsLockedChapterName(x.c.Name))
            .OrderByDescending(x => x.c!.IsLocked)
            .ThenBy(x => x.p.Priority)
            .ToList();
        if (holders.Count == 0)
            return (Remember(seriesId, chapterNumber, Fail("unavailable", "No source lists this chapter as paid, so there is nothing to buy.")), null);

        List<SiteCredentialEntity> creds = await _db.SiteCredentials.AsNoTracking()
            .Where(c => (c.Status == "ok" || c.Status == "manual_cookie") && c.UserId == credUserId)
            .ToListAsync(token).ConfigureAwait(false);
        // A source with a saved login first; otherwise the best holder, bought
        // on whatever session the browser already has there (a pasted cookie, a
        // sign-in made in the source's web view). Not tied to a list of sites.
        var withCred = holders.Select(h => (h.p, h.c, cred: LoginFor(creds, credUserId, h.p.Provider)));
        var pick = withCred.FirstOrDefault(x => x.cred != null);
        if (pick.cred == null)
            pick = withCred.First();

        if (_services.GetService(typeof(SidecarProcessManager)) is not SidecarProcessManager sidecar)
            return (Fail("unavailable", "Auto-buy needs the extension host's browser, which isn't running.", pick.p.Provider), null);

        return (null, new Plan(series, ownerId, pick.p, pick.c!, pick.cred, sidecar, credUserId, maxCoins));
    }

    private async Task<AutoBuyResultDto> BuyAsync(Plan plan, Guid seriesId, decimal chapterNumber,
        string site, string url, bool dryRun, CancellationToken token)
    {
        var login = new StrongBox<string?>();
        AutoBuyResultDto result = await BuyCoreAsync(plan, seriesId, chapterNumber, site, url, dryRun, login, token).ConfigureAwait(false);
        result.LoginOutcome = login.Value;
        return result;
    }

    private async Task<AutoBuyResultDto> BuyCoreAsync(Plan plan, Guid seriesId, decimal chapterNumber,
        string site, string url, bool dryRun, StrongBox<string?> loginOutcome, CancellationToken token)
    {
        SidecarProcessManager sidecar = plan.Sidecar;
        Guid ownerId = plan.OwnerId;
        SiteCredentialEntity? cred = plan.Cred;
        int maxCoins = plan.MaxCoins;
        PageRun run = await RunAsync(sidecar, url, chapterNumber, maxCoins, login: null, dryRun, token).ConfigureAwait(false);

        // Nothing came back from the page at all: the embedded browser may have
        // stopped running scripts (it did for a whole day, 2026-11-15, and every
        // buy ended "unavailable"). Check it, restart it if so, and try once more.
        if (run.Inspect == null && await sidecar.RecoverBrowserIfWedgedAsync($"auto-buy on {site}", token).ConfigureAwait(false))
            run = await RunAsync(sidecar, url, chapterNumber, maxCoins, login: null, dryRun, token).ConfigureAwait(false);

        // Signed out in the browser although the server holds a session: sign
        // the browser in with the saved login, then try once more.
        if (run.Inspect is { SignedOut: true, Clicked: false })
        {
            if (cred == null)
                return Fail("no-login",
                    $"Renzo Shiori's browser isn't signed in to {site}. Add your {site} login under Settings → Site logins, or paste its cookie there, so chapters can be bought.", site);
            if (cred.PasswordRejected)
                return Fail("signed-out",
                    $"{site} refused your saved password, so Renzo Shiori won't sign in with it again until you save or test the login under Settings → Site logins.", site);
            string? password = _protector.TryDecrypt(cred.EncryptedPassword);
            CoinSiteDefinition? def = await _registry.GetDefinitionAsync(site, token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(cred.Username) || def is { CaptchaRequired: true })
                return Fail("signed-out",
                    $"Renzo Shiori's browser isn't signed in to {site}, and {site} needs a person to sign in (a pasted cookie or a captcha), so it can't buy there.", site);
            run = await RunAsync(sidecar, url, chapterNumber, maxCoins, login: (cred.Username, password), dryRun, token).ConfigureAwait(false);
            loginOutcome.Value = run.LoginOutcome ?? "no form";
            if (run.LoginOutcome is "captcha")
                return Fail("signed-out", $"{site}'s sign-in form has a captcha, so Renzo Shiori's browser can't sign in to buy this chapter.", site);
        }

        PageInspect? i = run.Inspect;
        if (i == null)
        {
            // The page told us nothing, but the source has the last word: the
            // chapter may be readable already (bought by hand, or by a click whose
            // answer was lost to the page reloading).
            if (!dryRun && await PagesNowAsync(seriesId, chapterNumber, ownerId, token).ConfigureAwait(false))
                return new AutoBuyResultDto { Status = "bought", Provider = site };
            return Fail("unavailable", $"Couldn't open the chapter on {site}.", site);
        }

        // Dry run (diagnostics): everything up to the click, reported.
        if (dryRun)
            return new AutoBuyResultDto
            {
                Status = "dry-run", Provider = site, Price = i.Price, Balance = i.Balance,
                Reason = i.SignedOut ? "signed-out" : i.Buttons.Count == 0 ? (i.Readable ? "readable" : "no-button") : null,
                Message = $"Buttons: [{string.Join(" | ", i.Buttons)}]; signed out: {i.SignedOut}; readable: {i.Readable}; login: {run.LoginOutcome ?? "not needed"}",
            };

        if (i.Clicked)
        {
            // Counted whatever comes of it: a press can spend coins without
            // the page ever confirming.
            _db.AutoBuyPurchases.Add(new AutoBuyPurchaseEntity
            {
                Id = Guid.NewGuid(), UserId = plan.SpenderId, SeriesId = seriesId, ChapterNumber = chapterNumber,
                Provider = site, Price = i.Price, At = DateTime.UtcNow,
            });
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (!i.Clicked)
        {
            if (i.Limit == "unknown-price")
                return Fail("limit", $"Couldn't read this chapter's price on {site}. Auto-buy only buys when it can see the price is within your limit of {maxCoins} coins.", site, null, i.Balance);
            if (i.Limit == "over-limit")
                return Fail("limit", $"This chapter costs {i.Price:0.##} coins on {site}, more than your auto-buy limit of {maxCoins}. Raise it under Account → Site Logins, or buy it by hand.",
                    site, i.Price, i.Balance);
            if (i.SignedOut)
                return Fail("signed-out", $"Renzo Shiori's browser couldn't sign in to {site} with your saved login, so it can't buy this chapter.", site);
            if (i.Price != null && i.Balance != null && i.Balance < i.Price)
                return Fail("no-coins", $"The account linked to {site} does not have enough coins to buy this chapter (it costs {i.Price:0.##}, the account has {i.Balance:0.##}).",
                    site, i.Price, i.Balance);
            // No button but the page reads: maybe owned already. The recheck below decides.
            if (!i.Readable)
                return Fail("no-button", $"Couldn't find a button on {site}'s chapter page to buy this chapter with coins, so it has to be bought by hand.", site);
        }

        // The definitive test: does the source hand over the pages now? After a
        // press, a site can take a few seconds to hand out a chapter it has just
        // sold (Magus Manga: ~15 s), so a press gets a few more looks before
        // the buy is called failed.
        for (int look = 0; ; look++)
        {
            if (await PagesNowAsync(seriesId, chapterNumber, ownerId, token).ConfigureAwait(false))
                return new AutoBuyResultDto { Status = "bought", Provider = site, Price = i.Price, Balance = i.Balance };
            if (!i.Clicked || look >= PostBuyRechecks.Length) break;
            await Task.Delay(PostBuyRechecks[look], token).ConfigureAwait(false);
        }

        if (run.NoCoins)
            return Fail("no-coins", $"The account linked to {site} does not have enough coins to buy this chapter." +
                                    (string.IsNullOrEmpty(run.SiteText) ? "" : $" {site} said: \"{run.SiteText}\""), site, i.Price, i.Balance);
        if (run.SignedOutAfter)
            return Fail("signed-out", $"{site} asked to sign in when the chapter was bought, so the login Renzo Shiori holds isn't accepted there any more.", site);
        // What the page did after the click, so a site's confirm box can be diagnosed from the log.
        _logger.LogInformation("Auto-buy on {Site} not confirmed: pressed \"{Button}\", confirm step: {Confirm}, outcome step: {Outcome}",
            site, i.Buttons.FirstOrDefault(), run.ConfirmStep ?? "no confirm box answered", run.OutcomeStep ?? "the button was still there");
        return Fail("not-confirmed", i.Clicked
            ? $"Pressed \"{i.Buttons.FirstOrDefault()}\" on {site}, but the chapter still doesn't open. {site} may need a step only a person can do."
            : $"The chapter page on {site} opened without a buy button, yet the chapter still doesn't load here.", site, i.Price, i.Balance);
    }

    /// <summary>Waits between page checks after a press: about 30 s in all.</summary>
    internal static readonly TimeSpan[] PostBuyRechecks = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15)];

    /// <summary>
    /// The spender's own working login for a site, never anyone else's: coins
    /// and logins belong to one account (review CR-3 tests this directly).
    /// </summary>
    internal static SiteCredentialEntity? LoginFor(IEnumerable<SiteCredentialEntity> creds, Guid spender, string provider) =>
        creds.FirstOrDefault(c => c.UserId == spender && (c.Status == "ok" || c.Status == "manual_cookie")
                                  && c.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The chapter link is opened in the extension host's browser, which holds
    /// every site login's cookies and sits on the host network. A stored link is
    /// data anyone who can add a series could have set, so only an https page on
    /// the source's own site (or a subdomain of it) is ever opened there.
    /// </summary>
    private async Task<bool> IsOnSourceSiteAsync(string provider, string url, CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u) || u.Scheme != Uri.UriSchemeHttps)
            return false;
        CoinSiteDefinition? def = await _registry.GetDefinitionAsync(provider, token).ConfigureAwait(false);
        return def != null && IsOnSiteHost(u.Host, def.Domain);
    }

    /// <summary>True when <paramref name="host"/> is <paramref name="siteDomain"/> or a subdomain of it ("www." ignored).</summary>
    public static bool IsOnSiteHost(string host, string? siteDomain)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(siteDomain))
            return false;
        // Domain is a bare host, but tolerate a stray scheme, path or port.
        string d = siteDomain.Trim();
        int scheme = d.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) d = d[(scheme + 3)..];
        d = d.Split('/', 2)[0].Split(':', 2)[0];
        d = Providers.SourceHostsService.Normalize(d);
        string h = Providers.SourceHostsService.Normalize(host);
        return d.Length > 0 && (h == d || h.EndsWith("." + d, StringComparison.Ordinal));
    }

    /// <summary>Does the source hand over the chapter's pages now? Pages coming back is the purchase.</summary>
    private async Task<bool> PagesNowAsync(Guid seriesId, decimal chapterNumber, Guid ownerId, CancellationToken token)
    {
        try
        {
            PreviewPagesDto? pages = await _reader.GetLibraryStreamPagesAsync(seriesId, chapterNumber, ownerId == Guid.Empty ? null : ownerId,
                forceRefresh: true, refreshChapterList: true, token).ConfigureAwait(false);
            return pages is { PageCount: > 0 };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Auto-buy recheck failed for {SeriesId} ch {Chapter}", seriesId, chapterNumber);
            return false;
        }
    }

    private sealed class PageInspect
    {
        [JsonPropertyName("readable")] public bool Readable { get; set; }
        [JsonPropertyName("signedOut")] public bool SignedOut { get; set; }
        [JsonPropertyName("buttons")] public List<string> Buttons { get; set; } = [];
        [JsonPropertyName("price")] public decimal? Price { get; set; }
        [JsonPropertyName("balance")] public decimal? Balance { get; set; }
        [JsonPropertyName("clicked")] public bool Clicked { get; set; }
        /// <summary>Why the script held back although it would have pressed: "unknown-price" or "over-limit".</summary>
        [JsonPropertyName("limit")] public string? Limit { get; set; }
    }

    private sealed record PageRun(PageInspect? Inspect, bool NoCoins, string? SiteText, bool SignedOutAfter, string? LoginOutcome,
        string? ConfirmStep, string? OutcomeStep);

    private static string Call(string fn, params object?[] args) => BrowserSignIn.Call(fn, args);

    private static SidecarClient.PageScriptStep Ready() => BrowserSignIn.Ready();

    private static async Task<PageRun> RunAsync(SidecarProcessManager sidecar, string url, decimal chapterNumber, int maxCoins, (string User, string Pass)? login, bool dryRun, CancellationToken token)
    {
        var steps = new List<SidecarClient.PageScriptStep>();
        int inspectAt;
        if (login is { } l)
        {
            steps.AddRange(BrowserSignIn.Steps(l.User, l.Pass, new Uri(url).Host));
            steps.Add(new("location.href=" + JsonSerializer.Serialize(url) + ";true", 2_000));
            steps.Add(new("", 2_000));
        }
        steps.Add(Ready());
        steps.Add(new("", 2_000));
        steps.Add(new(Call("__rzStep", "settle"), 20_000, 500));
        inspectAt = steps.Count;
        // The chapter number goes in so the script presses only this chapter's
        // button, not the first "Unlock" on a page listing several (finding 88).
        steps.Add(new(Call("__rzStep", "inspect", dryRun, chapterNumber, maxCoins), 1_000, 200));
        if (!dryRun)
        {
            steps.Add(new(Call("__rzStep", "confirm"), 8_000));
            steps.Add(new(Call("__rzStep", "outcome"), 20_000, 1_500));
        }

        List<string?> r = await sidecar.Client.RunPageScriptAsync(url, null, steps, token).ConfigureAwait(false);
        string? Result(int idx) => idx < r.Count ? Unwrap(r[idx]) : null;

        PageInspect? inspect = null;
        try
        {
            string? json = Result(inspectAt);
            if (!string.IsNullOrEmpty(json))
                inspect = JsonSerializer.Deserialize<PageInspect>(json);
        }
        catch (JsonException) { }

        bool noCoins = false, signedOutAfter = false;
        string? siteText = null;
        foreach (string? o in new[] { Result(inspectAt + 1), Result(inspectAt + 2) })
        {
            if (o == "signedOut") signedOutAfter = true;
            else if (o != null && o.StartsWith('{'))
            {
                try
                {
                    using JsonDocument d = JsonDocument.Parse(o);
                    if (d.RootElement.TryGetProperty("noCoins", out var nc) && nc.ValueKind == JsonValueKind.True)
                    {
                        noCoins = true;
                        siteText = d.RootElement.TryGetProperty("text", out var t) ? t.GetString() : null;
                    }
                }
                catch (JsonException) { }
            }
        }
        string? loginOutcome = login != null ? BrowserSignIn.Describe(Result) : null;
        return new PageRun(inspect, noCoins, siteText?.Length > 200 ? siteText[..200] : siteText, signedOutAfter, loginOutcome,
            Result(inspectAt + 1), Result(inspectAt + 2));
    }

    private static string? Unwrap(string? raw) => BrowserSignIn.Unwrap(raw);

    private static AutoBuyResultDto Fail(string reason, string message, string? site = null, decimal? price = null, decimal? balance = null) =>
        new() { Status = "failed", Reason = reason, Message = message, Provider = site, Price = price, Balance = balance };

    private static AutoBuyResultDto Remember(Guid seriesId, decimal chapter, AutoBuyResultDto r)
    {
        if (r.Status == "failed" && r.Reason is not ("unavailable" or "no-login"))
            RecentFailures[(seriesId, chapter)] = (DateTime.UtcNow, r);
        return r;
    }
}
