using Microsoft.AspNetCore.Http;
using RenzoBackend.Controllers;
using Xunit;

namespace RenzoBackend.Tests;

// Review finding 8 (2026-11-28): the refresh cookie lived on /api/auth/refresh,
// so logout never received it and its deletes never matched it.
public class RefreshCookiePathTests
{
    private static string[] SetCookies(Action<HttpResponse> act)
    {
        var ctx = new DefaultHttpContext();
        act(ctx.Response);
        return ctx.Response.Headers.SetCookie.Select(v => v!.ToLowerInvariant()).ToArray();
    }

    [Fact]
    public void The_cookie_reaches_logout_and_the_old_path_copy_is_expired_after_it()
    {
        string[] h = SetCookies(r => AuthController.SetRefreshCookie(r, true, "abc", DateTime.UtcNow.AddDays(30)));
        Assert.Equal(2, h.Length);
        // First the live cookie, on /api/auth: Hub up to 1.6.21 keeps the
        // first refresh_token it sees, and an empty one signs it out.
        Assert.StartsWith("refresh_token=abc", h[0]);
        Assert.Contains("path=/api/auth;", h[0] + ";");
        Assert.Contains("httponly", h[0]);
        Assert.StartsWith("refresh_token=;", h[1]);
        Assert.Contains("path=/api/auth/refresh", h[1]);
    }

    [Fact]
    public void Sign_out_clears_both_paths()
    {
        string[] h = SetCookies(AuthController.ClearRefreshCookie);
        Assert.All(h, v => Assert.StartsWith("refresh_token=;", v));
        Assert.Contains(h, v => (v + ";").Contains("path=/api/auth;"));
        Assert.Contains(h, v => v.Contains("path=/api/auth/refresh"));
    }
}

// Review finding 18: the purchase-check progress went out PascalCase, and both
// clients read camelCase.
public class PurchaseCheckWireTests
{
    [Fact]
    public void Progress_is_camelCase_on_the_wire()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new RenzoBackend.Services.Series.PurchaseCheckService.Progress
            { Running = true, Total = 3, StillLocked = 1 });
        Assert.Contains("\"running\":true", json);
        Assert.Contains("\"total\":3", json);
        Assert.Contains("\"stillLocked\":1", json);
    }
}

// Review finding 19: nsfwVisibility went out as a number; both clients use the name.
public class ContentPreferencesWireTests
{
    [Fact]
    public void NsfwVisibility_round_trips_by_name()
    {
        var dto = new RenzoBackend.Models.Dto.ContentPreferencesDto { NsfwVisibility = RenzoBackend.Models.Dto.NsfwVisibility.Show };
        string json = System.Text.Json.JsonSerializer.Serialize(dto);
        Assert.Contains("\"nsfwVisibility\":\"Show\"", json);
        var back = System.Text.Json.JsonSerializer.Deserialize<RenzoBackend.Models.Dto.ContentPreferencesDto>("""{"nsfwVisibility":"AlwaysHide"}""");
        Assert.Equal(RenzoBackend.Models.Dto.NsfwVisibility.AlwaysHide, back!.NsfwVisibility);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<RenzoBackend.Models.Dto.ContentPreferencesDto>("{}")!.NsfwVisibility);
    }
}

// Review findings 12/24 on Shiori: any signed-in caller could collect the
// tokens of a tracker sign-in another user started.
public class TrackerSignInStateTests
{
    [Fact]
    public void Only_the_user_who_started_a_sign_in_may_collect_it()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        string state = Guid.NewGuid().ToString("N");
        ScrobblerController.RememberState(state, a);
        Assert.True(ScrobblerController.StateBelongsTo(state, a));
        Assert.False(ScrobblerController.StateBelongsTo(state, b));
        Assert.False(ScrobblerController.StateBelongsTo("never-started", a));
        Assert.NotEqual(ScrobblerController.RequesterTag(a), ScrobblerController.RequesterTag(b));
        Assert.DoesNotContain(a.ToString("N"), ScrobblerController.RequesterTag(a));
    }
}
