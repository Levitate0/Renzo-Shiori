using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using RenzoBackend.Services.Settings;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>Review finding 116: saving content preferences pinned untouched fields.</summary>
public class ContentPreferencesSaveTests
{
    [Fact]
    public void Saving_one_change_leaves_the_other_fields_inherited()
    {
        var user = new UserEntity { Id = Guid.NewGuid(), Username = "u" };
        var now = new ContentPreferences(["en"], NsfwVisibility.HideByDefault, false);

        // The client sends all three, but only the 18+ choice changed.
        UserContentPreferencesService.ApplyChanged(user, now, ["en"], NsfwVisibility.Show, false);

        Assert.Equal((int)NsfwVisibility.Show, user.NsfwVisibility);
        Assert.Null(user.PreferredLanguages);
        Assert.Null(user.DownloadAllChapters);
    }

    [Fact]
    public void A_changed_language_order_is_stored()
    {
        var user = new UserEntity { Id = Guid.NewGuid(), Username = "u" };
        var now = new ContentPreferences(["en", "ja"], NsfwVisibility.HideByDefault, false);
        UserContentPreferencesService.ApplyChanged(user, now, ["ja", " en "], null, null);
        Assert.Equal("ja,en", user.PreferredLanguages);
    }
}
