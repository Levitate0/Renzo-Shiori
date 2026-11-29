using System.Text.Json.Serialization;

namespace RenzoBackend.Models.Dto;

public class ReaderChaptersDto
{
    [JsonPropertyName("seriesId")]
    public Guid SeriesId { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>Series type (manga/manhwa/…): drives the default paged direction.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("chapters")]
    public List<ReaderChapterDto> Chapters { get; set; } = [];
}

public class ReaderChapterDto
{
    [JsonPropertyName("number")]
    public decimal Number { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Archive filename when downloaded; null = not on disk (not readable locally).</summary>
    [JsonPropertyName("filename")]
    public string? Filename { get; set; }

    [JsonPropertyName("pageCount")]
    public int? PageCount { get; set; }

    [JsonPropertyName("progress")]
    public float Progress { get; set; }

    [JsonPropertyName("isCompleted")]
    public bool IsCompleted { get; set; }

    [JsonPropertyName("bookmarked")]
    public bool Bookmarked { get; set; }

    [JsonPropertyName("lastReadAt")]
    public DateTime? LastReadAt { get; set; }

    /// <summary>Paid/locked chapter that must be purchased on the source site.</summary>
    [JsonPropertyName("locked")]
    public bool Locked { get; set; }

    /// <summary>Absolute source-site URL for the chapter (purchase/unlock page).</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

public class ReaderChapterInfoDto
{
    [JsonPropertyName("filename")]
    public string Filename { get; set; } = string.Empty;

    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }

    /// <summary>"webtoon" | "longstrip" | "paged" (see ReaderService heuristics).</summary>
    [JsonPropertyName("suggestedMode")]
    public string SuggestedMode { get; set; } = "paged";

    [JsonPropertyName("pages")]
    public List<ReaderPageDimsDto> Pages { get; set; } = [];
}

public class ReaderPageDimsDto
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    /// <summary>Tall panel (≥3× taller than wide) — native webtoon artwork.</summary>
    [JsonPropertyName("isStrip")]
    public bool IsStrip { get; set; }

    /// <summary>
    /// Short horizontal band (≥2× wider than tall) — an off-cut left behind when
    /// a long strip was sliced into "pages". Only reads correctly when stitched
    /// edge-to-edge at a matched width.
    /// </summary>
    [JsonPropertyName("isSliver")]
    public bool IsSliver { get; set; }
}

public class ReaderProgressRequestDto
{
    [JsonPropertyName("seriesId")]
    public Guid SeriesId { get; set; }

    [JsonPropertyName("chapterNumber")]
    public decimal ChapterNumber { get; set; }

    [JsonPropertyName("filename")]
    public string? Filename { get; set; }

    /// <summary>1-based last page the user has seen.</summary>
    [JsonPropertyName("lastReadPage")]
    public int LastReadPage { get; set; }

    [JsonPropertyName("totalPages")]
    public int TotalPages { get; set; }

    /// <summary>
    /// False when the reader's "mark read on last page" is off: reaching the
    /// end then records the position without completing the chapter. The
    /// server completed it regardless (review finding 52). Absent = true, for
    /// clients that don't send it.
    /// </summary>
    [JsonPropertyName("autoComplete")]
    public bool? AutoComplete { get; set; }
}

public class ReaderMarkRequestDto
{
    [JsonPropertyName("seriesId")]
    public Guid SeriesId { get; set; }

    [JsonPropertyName("chapterNumbers")]
    public List<decimal> ChapterNumbers { get; set; } = [];

    [JsonPropertyName("read")]
    public bool Read { get; set; }
}

public class ReaderBookmarkRequestDto
{
    [JsonPropertyName("seriesId")]
    public Guid SeriesId { get; set; }

    [JsonPropertyName("chapterNumber")]
    public decimal ChapterNumber { get; set; }

    [JsonPropertyName("bookmarked")]
    public bool Bookmarked { get; set; }
}

public class PreviewChapterDto
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("number")]
    public decimal? Number { get; set; }

    [JsonPropertyName("dateUpload")]
    public DateTime? DateUpload { get; set; }
}

public class PreviewChaptersDto
{
    [JsonPropertyName("mihonId")]
    public string MihonId { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("chapters")]
    public List<PreviewChapterDto> Chapters { get; set; } = [];
}

public class PreviewPagesDto
{
    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }

    /// <summary>
    /// True when the source refused the pages because the chapter must be
    /// purchased/unlocked (0 pages, or a "requires purchase / log in via webview"
    /// error). The reader shows its locked screen and keeps polling.
    /// </summary>
    [JsonPropertyName("locked")]
    public bool Locked { get; set; }

    /// <summary>The source that served a streamed chapter (library reader only).</summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    /// <summary>How many of the series' sources list this chapter; "Switch source" shows when more than one.</summary>
    [JsonPropertyName("sourceCount")]
    public int SourceCount { get; set; }
}

public class BackupImportResultDto
{
    [JsonPropertyName("backupSeries")]
    public int BackupSeries { get; set; }

    [JsonPropertyName("matchedSeries")]
    public int MatchedSeries { get; set; }

    [JsonPropertyName("updatedChapters")]
    public int UpdatedChapters { get; set; }

    [JsonPropertyName("bookmarks")]
    public int Bookmarks { get; set; }

    [JsonPropertyName("unmatched")]
    public List<string> Unmatched { get; set; } = [];
}
