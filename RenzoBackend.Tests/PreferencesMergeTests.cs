using System.Text.Json.Nodes;
using RenzoBackend.Services.Users;
using Xunit;

namespace RenzoBackend.Tests;

// Review finding 7 (2026-11-28): a preferences write replaced the whole blob,
// so a client with an older copy switched auto-buy back on.
public class PreferencesMergeTests
{
    private static JsonObject Obj(string? s) => (JsonObject)JsonNode.Parse(s!)!;

    [Fact]
    public void A_write_of_one_key_keeps_the_others()
    {
        string? r = UserCommandService.MergePreferences(
            """{"autoBuyPaidChapters":false,"preset":"renzo","onboardedVersion":2}""",
            """{"preset":"amoled"}""");
        JsonObject o = Obj(r);
        Assert.False(o["autoBuyPaidChapters"]!.GetValue<bool>());
        Assert.Equal("amoled", o["preset"]!.GetValue<string>());
        Assert.Equal(2, o["onboardedVersion"]!.GetValue<int>());
    }

    [Fact]
    public void A_null_value_removes_the_key()
    {
        JsonObject o = Obj(UserCommandService.MergePreferences("""{"a":1,"b":2}""", """{"a":null}"""));
        Assert.False(o.ContainsKey("a"));
        Assert.Equal(2, o["b"]!.GetValue<int>());
    }

    [Fact]
    public void Blank_clears_and_unparseable_input_is_kept_as_sent()
    {
        Assert.Null(UserCommandService.MergePreferences("""{"a":1}""", " "));
        Assert.Equal("not json", UserCommandService.MergePreferences("""{"a":1}""", "not json"));
        Assert.Equal(1, Obj(UserCommandService.MergePreferences("garbage", """{"a":1}"""))["a"]!.GetValue<int>());
    }
}
