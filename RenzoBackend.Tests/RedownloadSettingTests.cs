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

    [Fact]
    public void Replace_permanent_copies_is_off_by_default_and_survives_an_old_client_save()
    {
        Assert.False(new SettingsDto().ReplacePermanentCopies);
        var stored = new SettingsDto { ReplacePermanentCopies = true };
        SettingsDto old = JsonSerializer.Deserialize<SettingsDto>("{\"autoDownloadNewChapters\":true}")!;
        old.KeepStoredSecrets(stored);
        Assert.True(old.ReplacePermanentCopies);

        SettingsDto sent = JsonSerializer.Deserialize<SettingsDto>("{\"replacePermanentCopies\":false}")!;
        sent.KeepStoredSecrets(stored);
        Assert.False(sent.ReplacePermanentCopies);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("{}", false)]
    [InlineData("{\"replacePermanentCopies\":true}", true)]
    [InlineData("{\"replacePermanentCopies\":1}", false)]
    public void The_users_own_replace_permanent_pref_defaults_to_off(string? prefs, bool expected)
        => Assert.Equal(expected, new UserEntity { Preferences = prefs }.GetReplacePermanentCopies());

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
