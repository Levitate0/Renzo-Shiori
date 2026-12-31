using RenzoBackend.Services.SiteAuth;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>
/// Automatic sign-ins keep or refresh the saved session instead of posting the
/// password (EZmanga flagged ~25 sign-ins a day and asked for its refresh endpoint).
/// </summary>
public class SessionKeepTests
{
    [Theory]
    [InlineData(true, true, true)]    // the site says it ended: renew, however recent
    [InlineData(false, true, false)]  // can't tell, renewed today: keep as is
    [InlineData(false, false, true)]  // can't tell, renewed over a day ago: renew
    public void Renew_or_keep(bool ended, bool recent, bool renew) =>
        Assert.Equal(renew, SiteAuthService.NeedsRenewal(ended, recent));
}
