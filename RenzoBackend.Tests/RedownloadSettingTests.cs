using System.Text.Json;
using RenzoBackend.Extensions;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>"Re-download from the top source": owner switch + per-user pref (2026-12-23).</summary>
public class RedownloadSettingTests
{
    [Fact]
    public void A_save_from_a_client_that_predates_the_switch_keeps_it_off()
    {
        var stored = new SettingsDto { RedownloadFromTopSource = false };
        SettingsDto old = JsonSerializer.Deserialize<SettingsDto>("{\"autoDownloadNewChapters\":true}")!;
        old.KeepStoredSecrets(stored);
        Assert.False(old.RedownloadFromTopSource);

        SettingsDto sent = JsonSerializer.Deserialize<SettingsDto>("{\"redownloadFromTopSource\":true}")!;
        sent.KeepStoredSecrets(stored);
        Assert.True(sent.RedownloadFromTopSource);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("{\"redownloadFromHigherPrioritySources\":false}", false)]
    [InlineData("{\"redownloadFromHigherPrioritySources\":\"x\"}", true)]
    [InlineData("{\"redownloadFromHigherPrioritySources\":[1]}", true)]
    [InlineData("[1,2]", true)]
    [InlineData("\"text\"", true)]
    public void The_user_pref_defaults_to_on_and_never_throws(string? prefs, bool expected)
    {
        var user = new UserEntity { Preferences = prefs };
        Assert.Equal(expected, user.GetRedownloadFromHigherPrioritySources());
        Assert.False(user.GetAutoBuyPaidChapters());
        Assert.Empty(new UserEntity { Preferences = "[1]" }.GetDefaultSourcePriorityOrder());
    }
}
