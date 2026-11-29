using RenzoBackend.Services.SiteAuth;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>
/// The auto-buy log used to say only "browser sign-in: submitted", which hid
/// whether the site took the login (EZmanga, 2026-11-17: two failed buys with
/// no way to tell). The outcome now says which, and what the site showed.
/// </summary>
public class BrowserSignInOutcomeTests
{
    private static Func<int, string?> Steps(string? submit, string? done = null, string? said = null) => i =>
        i == BrowserSignIn.SubmitStep ? submit
        : i == BrowserSignIn.SubmitStep + 1 ? done
        : i == BrowserSignIn.SaidStep ? said
        : null;

    [Fact]
    public void Form_gone_is_signed_in() =>
        Assert.Equal("signed in", BrowserSignIn.Describe(Steps("submitted", "done", "-")));

    [Fact]
    public void Form_still_up_is_refused_with_the_sites_words() =>
        Assert.Equal("refused, site said \"Too many login attempts\"",
            BrowserSignIn.Describe(Steps("submitted", null, "Too many login attempts")));

    [Fact]
    public void Stopped_before_submitting_keeps_the_reason()
    {
        Assert.Equal("captcha", BrowserSignIn.Describe(Steps("captcha")));
        Assert.Equal("no form", BrowserSignIn.Describe(Steps(null)));
    }

    [Fact]
    public void Sign_in_starts_by_clearing_the_sites_cookies_and_logs_them()
    {
        var steps = BrowserSignIn.Steps("u", "p", "site.example");
        Assert.Equal("clearSiteCookies", steps[BrowserSignIn.ClearedStep].Action);
        Assert.Contains("\"submit\"", steps[BrowserSignIn.SubmitStep].Js);
        Func<int, string?> r = i =>
            i == BrowserSignIn.ClearedStep ? "accessToken@vapi.example.org/"
            : i == BrowserSignIn.SubmitStep ? "submitted"
            : i == BrowserSignIn.SubmitStep + 1 ? "done"
            : null;
        Assert.Equal("signed in; cleared first: accessToken@vapi.example.org/", BrowserSignIn.Describe(r));
    }

    [Fact]
    public void Said_step_comes_after_done_and_before_the_final_wait()
    {
        var steps = BrowserSignIn.Steps("u", "p", "site.example");
        Assert.Contains("\"done\"", steps[BrowserSignIn.SubmitStep + 1].Js);
        Assert.Contains("\"said\"", steps[BrowserSignIn.SaidStep].Js);
        Assert.Equal(BrowserSignIn.SaidStep + 3, steps.Count);
        Assert.Equal("syncSiteCookiesToJar", steps[^1].Action);
    }

    // Review CR-2 (2026-11-28): the sync ran after a refused sign-in too.
    [Fact]
    public void Cookie_sync_runs_only_when_the_sign_in_was_accepted()
    {
        var sync = BrowserSignIn.Steps("u", "p", "site.example")[^1];
        Assert.Equal("syncSiteCookiesToJar", sync.Action);
        Assert.Equal(BrowserSignIn.SubmitStep + 1, sync.IfStep);
        Assert.Equal("done", sync.IfResult);
    }

    // Review finding 4: the password may only be typed on the site itself.
    [Fact]
    public void Open_and_submit_carry_the_site_host()
    {
        var steps = BrowserSignIn.Steps("u", "p", "site.example");
        Assert.Contains("\"site.example\"", steps[BrowserSignIn.SubmitStep - 2].Js);
        Assert.EndsWith("\"submit\",\"u\",\"p\",\"site.example\")", steps[BrowserSignIn.SubmitStep].Js);
    }
}
