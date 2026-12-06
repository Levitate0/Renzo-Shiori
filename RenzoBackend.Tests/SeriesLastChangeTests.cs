using RenzoBackend.Extensions;
using RenzoBackend.Models;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using Xunit;

namespace RenzoBackend.Tests;

public class SeriesLastChangeTests
{
    [Fact]
    public void Series_updated_time_is_the_newest_download()
    {
        var when = new DateTime(2026, 7, 20, 22, 45, 20, DateTimeKind.Utc);
        var p = new SeriesProviderEntity { Provider = "A", Chapters = [new Chapter { Number = 1, Filename = "a.cbz", DownloadDate = when }] };
        var s = new SeriesEntity { Title = "X", Sources = [p], StoragePath = "x" };
        SeriesExtendedDto d = s.ToSeriesExtendedInfo(new SettingsDto());
        Assert.Equal(when, d.LastChangeUTC);
        Assert.Contains("2026-07-20", System.Text.Json.JsonSerializer.Serialize(d));
    }

    // Showed "Updated 2025y ago": DateTime.MinValue when nothing was downloaded yet.
    [Fact]
    public void Series_with_no_downloads_uses_the_last_source_check()
    {
        var fetched = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var p = new SeriesProviderEntity { Provider = "A", FetchDate = fetched, Chapters = [new Chapter { Number = 1 }] };
        var s = new SeriesEntity { Title = "X", Sources = [p], StoragePath = "x" };
        Assert.Equal(fetched, s.ToSeriesExtendedInfo(new SettingsDto()).LastChangeUTC);
    }
}
