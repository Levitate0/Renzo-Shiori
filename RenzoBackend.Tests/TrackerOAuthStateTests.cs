using RenzoBackend.Controllers;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>The relay page and the return endpoint must agree on the state format.</summary>
public class TrackerOAuthStateTests
{
    static string Encode(string json) =>
        System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void Reads_the_nonce_from_a_base64url_state() =>
        Assert.Equal("abc123", ScrobblerOAuthReturnController.NonceOf(Encode("{\"r\":\"https://x.test/api/scrobbler/oauth/return?a=b\",\"n\":\"abc123\",\"p\":\"AniList\"}")));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64 at all!")]
    [InlineData("e30")] // {}
    public void Rejects_bad_states(string? state) => Assert.Null(ScrobblerOAuthReturnController.NonceOf(state));
}
