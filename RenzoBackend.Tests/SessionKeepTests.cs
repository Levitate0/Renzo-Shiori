using RenzoBackend.Services.SiteAuth;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>Automatic sign-ins keep a working session instead of posting the password (EZmanga flagged ~20 a day as a bot).</summary>
public class SessionKeepTests
{
    [Theory]
    [InlineData(true, false, false, true)]   // site says signed in: keep, however long ago the password was used
    [InlineData(false, true, true, false)]   // site says it ended: sign in again
    [InlineData(false, false, true, true)]   // can't tell, password used today: keep
    [InlineData(false, false, false, false)] // can't tell, password not used for a day: sign in again
    public void Keep_or_sign_in(bool signedIn, bool ended, bool recent, bool keep) =>
        Assert.Equal(keep, SiteAuthService.ShouldKeepSession(signedIn, ended, recent));
}
