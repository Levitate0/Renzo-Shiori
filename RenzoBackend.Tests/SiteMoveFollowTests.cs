using System.Net;
using RenzoBackend.Services.SiteAuth;
using Xunit;

namespace RenzoBackend.Tests;

// Review findings 5 and 106 (2026-11-28): any redirect to another host was
// taken as "the site moved", and a 307/308 carried the password with it.
public class SiteMoveFollowTests
{
    [Fact]
    public void Only_the_sources_own_host_counts_as_a_move()
    {
        Assert.True(SiteAuthService.IsOwnSiteHost("violetscans.org", "violetscans.org"));
        Assert.True(SiteAuthService.IsOwnSiteHost("www.ezmanga.org", "ezmanga.org"));
        Assert.False(SiteAuthService.IsOwnSiteHost("parked-domains.example", "violetscans.org"));
        Assert.False(SiteAuthService.IsOwnSiteHost("othersource.example", "violetscans.org"));
        Assert.False(SiteAuthService.IsOwnSiteHost("violetscans.org", null));
    }

    private sealed class Scripted(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<(HttpMethod, Uri, bool)> Seen = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken t)
        {
            Seen.Add((r.Method, r.RequestUri!, r.Content != null));
            return Task.FromResult(answer(r));
        }
    }

    private static HttpResponseMessage Redirect(int code, string to)
    {
        var m = new HttpResponseMessage((HttpStatusCode)code);
        m.Headers.Location = new Uri(to);
        return m;
    }

    private static async Task<(HttpResponseMessage, Scripted)> Post(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var inner = new Scripted(answer);
        using var http = new HttpClient(new SameSiteRedirectHandler(inner));
        var resp = await http.PostAsync("https://site.example/login", new StringContent("password=secret"));
        return (resp, inner);
    }

    [Fact]
    public async Task A_307_to_another_host_is_not_followed()
    {
        var (resp, inner) = await Post(r => r.RequestUri!.Host == "site.example"
            ? Redirect(307, "https://elsewhere.example/login") : new HttpResponseMessage(HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.TemporaryRedirect, resp.StatusCode);
        Assert.Single(inner.Seen);
    }

    [Fact]
    public async Task A_307_within_the_site_keeps_the_body()
    {
        var (resp, inner) = await Post(r => r.RequestUri!.Host == "site.example"
            ? Redirect(307, "https://api.site.example/login") : new HttpResponseMessage(HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal((HttpMethod.Post, new Uri("https://api.site.example/login"), true), inner.Seen[1]);
    }

    [Fact]
    public async Task A_302_anywhere_becomes_a_get_without_the_body()
    {
        var (resp, inner) = await Post(r => r.RequestUri!.Host == "site.example"
            ? Redirect(302, "https://elsewhere.example/home") : new HttpResponseMessage(HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal((HttpMethod.Get, new Uri("https://elsewhere.example/home"), false), inner.Seen[1]);
    }
}

// Review finding 105: the login POST host could come from any URL string in
// the extension's code.
public class ScannedApiHostTests
{
    [Fact]
    public void The_sites_own_api_host_is_kept()
    {
        Assert.Equal("https://vapi.ezmanga.org/api/v1", CoinSiteRegistry.SameSiteApi("https://vapi.ezmanga.org/api/v1", "ezmanga.org"));
        Assert.Equal("https://api.site.example", CoinSiteRegistry.SameSiteApi("https://api.site.example", "www.site.example"));
    }

    [Fact]
    public void Another_companys_or_a_plain_http_host_is_dropped()
    {
        Assert.Null(CoinSiteRegistry.SameSiteApi("https://api.unrelated-analytics.example/v2", "ezmanga.org"));
        Assert.Null(CoinSiteRegistry.SameSiteApi("http://vapi.ezmanga.org", "ezmanga.org"));
        Assert.Null(CoinSiteRegistry.SameSiteApi("https://ezmanga.org.evil.io", "ezmanga.org"));
        Assert.Null(CoinSiteRegistry.SameSiteApi(null, "ezmanga.org"));
    }
}
