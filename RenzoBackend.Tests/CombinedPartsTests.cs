using RenzoBackend.Extensions;
using RenzoBackend.Models;
using RenzoBackend.Models.Database;
using RenzoBackend.Services.Downloads;
using Xunit;
using ParsedChapter = Mihon.ExtensionsBridge.Models.Extensions.ParsedChapter;

namespace RenzoBackend.Tests;

/// <summary>
/// Philia posts a chapter in parts (6.1 … 6.5) and, once 7.1 is out, swaps the
/// parts for one combined "Chapter 6". The downloaded parts are kept; the
/// combined copy is neither downloaded nor listed.
/// </summary>
public class CombinedPartsTests
{
    private static readonly DateTime Then = new(2026, 11, 10);
    private static readonly DateTime Now = new(2026, 12, 29);

    private static Chapter Ch(decimal n, DateTime found, bool file = true) => new()
    {
        Number = n, Name = $"Chapter {n}", DateFetched = found,
        Filename = file ? $"x {n}.cbz" : null,
    };

    private static SeriesEntity Series(bool hideDecimal, params Chapter[] chapters) => new()
    {
        HideDecimalChapters = hideDecimal,
        StoragePath = "x",
        Sources = [new SeriesProviderEntity { Id = Guid.NewGuid(), Provider = "Philia Scans", Scanlator = "Philia Scans", MihonProviderId = "philia|1", Chapters = [.. chapters] }],
    };

    private static ParsedChapter P(decimal n) => new() { ParsedNumber = n, Name = $"Chapter {n}", ParsedName = $"Chapter {n}" };

    private static List<decimal> Listed(SeriesEntity s) => s.ListedChapterGroups().Select(g => g.Key).ToList();

    [Fact]
    public void The_combined_whole_found_after_its_parts_is_not_listed()
    {
        var s = Series(false, Ch(5, Then), Ch(6.1m, Then), Ch(6.2m, Then), Ch(6, Now), Ch(7.1m, Now));
        Assert.Equal([5m, 6.1m, 6.2m, 7.1m], Listed(s));
    }

    [Fact]
    public void A_whole_listed_beside_its_parts_from_the_start_stays()
    {
        var s = Series(false, Ch(6, Then), Ch(6.1m, Then), Ch(6.2m, Then));
        Assert.Equal([6m, 6.1m, 6.2m], Listed(s));
    }

    [Fact]
    public void A_whole_after_a_single_extra_stays()
    {
        var s = Series(false, Ch(6.5m, Then), Ch(6, Now));
        Assert.Equal([6m, 6.5m], Listed(s));
    }

    [Fact]
    public void Parts_never_downloaded_leave_the_whole_listed()
    {
        var s = Series(false, Ch(6.1m, Then, file: false), Ch(6.2m, Then, file: false), Ch(6, Now, file: false));
        s.Sources.First().Chapters.ForEach(c => c.ShouldDownload = true);
        Assert.Contains(6m, Listed(s));
    }

    [Fact]
    public void With_decimals_hidden_the_whole_is_the_chapter()
    {
        var s = Series(true, Ch(6.1m, Then), Ch(6.2m, Then), Ch(6, Now));
        Assert.Equal([6m], Listed(s));
    }

    [Fact]
    public void The_combined_whole_is_not_downloaded_once_the_site_drops_the_parts()
    {
        var s = Series(false, Ch(5, Then), Ch(6.1m, Then), Ch(6.2m, Then));
        var queued = s.GenerateDownloadsFromChapterData(s.Sources.First(), [P(5), P(6), P(7.1m)], downloadAll: true)
            .Select(d => d.Chapter.ParsedNumber).ToList();
        Assert.Equal([7.1m], queued);
    }

    [Fact]
    public void A_whole_the_site_lists_beside_its_parts_is_still_downloaded()
    {
        var s = Series(false, Ch(6.1m, Then), Ch(6.2m, Then));
        var queued = s.GenerateDownloadsFromChapterData(s.Sources.First(), [P(6), P(6.1m), P(6.2m)], downloadAll: true)
            .Select(d => d.Chapter.ParsedNumber).ToList();
        Assert.Equal([6m], queued);
    }

    [Fact]
    public void A_second_source_numbering_the_chapter_whole_keeps_it_listed()
    {
        var s = Series(false, Ch(6.1m, Then), Ch(6.2m, Then), Ch(6, Now));
        s.Sources.Add(new SeriesProviderEntity { Id = Guid.NewGuid(), Provider = "MangaK", MihonProviderId = "mangak|1", Chapters = [Ch(6, Now)] });
        Assert.Contains(6m, Listed(s));
    }
}
