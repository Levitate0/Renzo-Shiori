using RenzoBackend.Services.SiteAuth;
using Xunit;

namespace RenzoBackend.Tests;

// Review finding 5 (2026-11-28): any redirect to another host was taken as
// "the site moved", and the saved password was then posted there.
public class SiteMoveFollowTests
{
    private static readonly Uri[] Installed = [new("https://violetscans.org/"), new("https://www.ezmanga.org/")];

    [Fact]
    public void A_redirect_to_a_host_an_extension_uses_is_a_move()
    {
        Assert.True(SiteAuthService.IsKnownSiteHost("violetscans.org", Installed));
        Assert.True(SiteAuthService.IsKnownSiteHost("ezmanga.org", Installed));
    }

    [Fact]
    public void A_redirect_to_a_parking_page_is_not()
    {
        Assert.False(SiteAuthService.IsKnownSiteHost("parked-domains.example", Installed));
        Assert.False(SiteAuthService.IsKnownSiteHost("violetscans.org.evil.io", Installed));
    }
}
