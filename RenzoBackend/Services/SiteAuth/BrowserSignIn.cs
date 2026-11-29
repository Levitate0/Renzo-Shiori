using System.Reflection;
using System.Text.Json;
using Mihon.ExtensionsBridge.Core.Runtime.Sidecar;

namespace RenzoBackend.Services.SiteAuth;

/// <summary>
/// Signs in on a site's own sign-in form in the extensions' browser, with no
/// site-specific code: open the site, follow its "Sign in" link or button,
/// fill the form, submit, and wait for the form to go away. The browser shares
/// the extensions' cookie store, so the session lands where they read it.
///
/// For sites whose sign-in never takes a plain POST (a Next.js server action,
/// a client-side SDK), and for sites that keep the sign-in in page storage
/// rather than cookies. A captcha on the form ends the attempt: only a person
/// gets past one.
/// </summary>
public static class BrowserSignIn
{
    internal static readonly Lazy<string> Script = new(() =>
    {
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("autobuy.js")!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    });

    /// <summary>The steps' index whose result says which cookies were dropped first.</summary>
    public const int ClearedStep = 0;

    /// <summary>The steps' index whose result says how the form submit went.</summary>
    public const int SubmitStep = 5;

    /// <summary>The steps' index holding what the site showed after the submit.</summary>
    public const int SaidStep = 7;

    internal static string Call(string fn, params object?[] args) =>
        Script.Value + "\n;window." + fn + "(" + string.Join(",", args.Select(a => JsonSerializer.Serialize(a))) + ")";

    internal static SidecarClient.PageScriptStep Ready() =>
        new("document.readyState=='complete'&&!!document.body&&document.body.innerText.length>200", 30_000);

    /// <summary>
    /// The sign-in, as page-script steps to run on any page of the site.
    /// <paramref name="siteHost"/> is the only host (with its subdomains) the
    /// script will follow a sign-in link to or type the password on.
    /// </summary>
    public static List<SidecarClient.PageScriptStep> Steps(string user, string pass, string siteHost) => new()
    {
        // From a clean slate: opening the page pushed the server's own login
        // into Chromium, and signing in on top of it left two sessions there.
        // A one-session-per-account site (EZmanga) ends the older one at this
        // sign-in, and Chromium kept sending it: login accepted, then 401.
        new("", 0, Action: "clearSiteCookies"),
        Ready(),
        new("", 3_000),
        new(Call("__rzLogin", "open", siteHost), 2_000),
        new(Call("__rzLogin", "form"), 20_000),
        new(Call("__rzLogin", "submit", user, pass, siteHost), 2_000),
        new(Call("__rzLogin", "done"), 15_000),
        new(Call("__rzLogin", "said"), 1_000),
        new("", 3_000),
        // The new session into the server's jar too: the per-page copy covers
        // only the page's host, not the site's API host, so the server kept
        // reading with the session this sign-in had just ended. Only when the
        // site took the login: after a refused one, the browser's signed-out
        // cookies would replace the server's still-valid session.
        new("", 0, Action: "syncSiteCookiesToJar", IfStep: SubmitStep + 1, IfResult: "done"),
    };

    /// <summary>
    /// How a sign-in run went, for a log line: what stopped it ("captcha",
    /// "noform", …), or whether the site took the login — "signed in" when the
    /// form went away, "refused" when it stayed up — with whatever the site
    /// showed. Logging only "submitted" hid every refusal (EZmanga, 2026-11-17).
    /// </summary>
    internal static string Describe(Func<int, string?> result)
    {
        string? submit = result(SubmitStep);
        if (submit == null) return "no form";
        if (submit != "submitted") return submit;
        string? said = result(SaidStep);
        string outcome = result(SubmitStep + 1) == "done" ? "signed in" : "refused";
        if (said is not (null or "-")) outcome += $", site said \"{said}\"";
        string? cleared = result(ClearedStep);
        return cleared is null or "none" ? outcome : $"{outcome}; cleared first: {cleared}";
    }

    /// <summary>
    /// Runs the sign-in from <paramref name="url"/>. Returns "done" when the
    /// form was sent and went away, "rejected" when it stayed up (the site
    /// refused the login), or what stopped it: "captcha", "noform", "nouser",
    /// "nosubmit", "none" (no sign-in on the page).
    /// </summary>
    public static async Task<string> RunAsync(SidecarProcessManager sidecar, string url, string user, string pass, CancellationToken token)
    {
        await sidecar.EnsureStartedAsync().ConfigureAwait(false);
        List<string?> r = await sidecar.Client.RunPageScriptAsync(url, null, Steps(user, pass, new Uri(url).Host), token).ConfigureAwait(false);
        string? Result(int i) => i < r.Count ? Unwrap(r[i]) : null;
        string? submit = Result(SubmitStep);
        if (submit == null)
            return Result(SubmitStep - 2) == "none" ? "none" : "noform";
        if (submit != "submitted")
            return submit;
        return Result(SubmitStep + 1) == "done" ? "done" : "rejected";
    }

    /// <summary>evaluateJavascript hands back JSON: a returned string arrives quoted.</summary>
    internal static string? Unwrap(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw == "null") return null;
        if (raw.StartsWith('"'))
        {
            try { return JsonSerializer.Deserialize<string>(raw); }
            catch (JsonException) { return raw; }
        }
        return raw;
    }
}
