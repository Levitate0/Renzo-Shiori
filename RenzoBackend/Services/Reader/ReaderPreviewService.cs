using RenzoBackend.Data;
using RenzoBackend.Extensions;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Dto;
using RenzoBackend.Services.Bridge;
using RenzoBackend.Services.Downloads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Mihon.ExtensionsBridge.Models;
using Mihon.ExtensionsBridge.Models.Abstractions;
using Mihon.ExtensionsBridge.Models.Extensions;
using RenzoBackend.Services.Search;
using System.Text.RegularExpressions;

namespace RenzoBackend.Services.Reader;

/// <summary>
/// Preview reading for Browse items that are NOT in the library: fetches
/// chapter lists and page images live from the source through the Mihon
/// bridge, holding nothing on disk. Chapter/page lists are memory-cached for
/// 30 minutes so paging through a chapter doesn't re-hit the source's
/// list endpoints for every image.
/// </summary>
public class ReaderPreviewService
{
    private readonly AppDbContext _db;
    private readonly MihonBridgeService _mihon;
    private readonly IMemoryCache _cache;
    private readonly SiteAuth.SiteAuthService _siteAuth;
    private readonly Series.VComicsContentService _vcomics;
    private readonly Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarPool? _pool;
    private readonly Downloads.DownloadCommandService _downloads;
    private readonly SourceHealthService _health;
    private readonly ILogger _logger;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    // A single page image must not be able to hang forever: an un-timed source
    // fetch holds the browser's connection open, and once a few stall the reader
    // stops loading images entirely until it's re-opened. Bounding each fetch lets
    // a slow page fail fast (the client just retries) instead of freezing.
    private static readonly TimeSpan StreamImageTimeout = TimeSpan.FromSeconds(30);

    // Each source's chapter-list / page-list fetch is bounded so a slow or dead
    // source is skipped quickly and the next permanent source is tried.
    private static readonly TimeSpan StreamSourceTimeout = TimeSpan.FromSeconds(20);

    // Validation probe (page 0 image) when picking the source to stream from: a
    // source can return a page LIST but have a dead/timing-out image host, so we
    // fetch page 0 to confirm images actually load before committing to it. Kept
    // shorter than StreamImageTimeout so a bad source falls through to the next
    // one quickly instead of stalling the chapter open.
    private static readonly TimeSpan StreamProbeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A REAL login POST is expensive and the locked-chapter poll retries fast,
    /// so this delegates to SiteAuthService's shared, single-flight relogin gate
    /// (once per user+provider/minute). It used to keep its OWN IMemoryCache gate,
    /// which (a) was a check-then-act race — several concurrent stream requests for
    /// the same locked chapter all missed the cache and each fired a login — and
    /// (b) didn't share throttle state with the download path's gate, so a reader
    /// and a download relogin for the same site could still coincide. One shared
    /// gate fixes both.
    /// </summary>
    private Task<bool> RateLimitedReloginAsync(Guid userId, string provider, CancellationToken token) =>
        _siteAuth.EnsureLoggedInRateLimitedAsync(userId, provider, token);

    private readonly StreamImageCache _imageCache;

    /// <summary>
    /// Clears the in-memory cache of streamed (web-pulled) page images. Downloaded
    /// chapters are unaffected — they read from their CBZ on disk, not this cache.
    /// Returns the number of cached images dropped. With <paramref name="onlyUser"/>
    /// only that user's reads are dropped (the cache is shared between users).
    /// </summary>
    public long ClearStreamCache(Guid? onlyUser = null) =>
        onlyUser is Guid u ? _imageCache.ClearForUser(u) : _imageCache.Clear();

    /// <summary>Keeps only the given chapters' streamed pages for one series.</summary>
    public int TrimStreamCache(Guid seriesId, IReadOnlyCollection<decimal> keep, Guid? onlyUser = null) =>
        _imageCache.TrimSeries(seriesId, keep, onlyUser);

    public ReaderPreviewService(AppDbContext db, MihonBridgeService mihon, IMemoryCache cache,
        SiteAuth.SiteAuthService siteAuth, StreamImageCache imageCache,
        Series.VComicsContentService vcomics, Downloads.DownloadCommandService downloads,
        ILogger<ReaderPreviewService> logger, SourceHealthService health,
        Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarPool? pool = null)
    {
        _pool = pool;
        _health = health;
        _downloads = downloads;
        _db = db;
        _mihon = mihon;
        _cache = cache;
        _siteAuth = siteAuth;
        _imageCache = imageCache;
        _vcomics = vcomics;
        _logger = logger;
    }

    /// <summary>
    /// Preview caches are per sidecar instance: pages fetched on one account's
    /// site login must never be served from cache to another account.
    /// </summary>
    private string Inst =>
        (_pool?.KeyFor(Mihon.ExtensionsBridge.Core.Runtime.Sidecar.SidecarScope.Current) ?? Guid.Empty).ToString("N");

    private async Task<(LatestSerieEntity entity, ISourceInterop source)?> ResolveAsync(string mihonId, CancellationToken token)
    {
        LatestSerieEntity? entity = await _db.LatestSeries.AsNoTracking()
            .FirstOrDefaultAsync(a => a.MihonId == mihonId, token).ConfigureAwait(false);
        if (entity == null || string.IsNullOrEmpty(entity.MihonProviderId))
            return null;
        ISourceInterop src = await _mihon.SourceFromProviderIdAsync(entity.MihonProviderId, token).ConfigureAwait(false);
        if (src == null)
            return null;
        return (entity, src);
    }

    /// <summary>
    /// The source manga for a browse row. Prefers the stored bridge payload, which
    /// carries everything the extension parsed; falls back to rebuilding one from
    /// the row's own columns.
    ///
    /// The fallback matters because rows persisted by the live catalog/search paths
    /// were stored WITHOUT that payload, and <c>ToManga()</c> reads nothing else —
    /// so those rows were browsable but returned a bare 404 the moment they were
    /// opened. An extension only needs the URL to fetch a chapter list, so a row
    /// with a URL is readable whether or not the richer payload survived.
    /// </summary>
    private static Manga? ToSourceManga(LatestSerieEntity entity)
    {
        Manga? manga = entity.ToManga();
        if (manga != null)
            return manga;
        if (string.IsNullOrEmpty(entity.Url))
            return null;
        return new Manga
        {
            Url = entity.Url,
            Title = entity.Title,
            Artist = entity.Artist,
            Author = entity.Author,
            Description = entity.Description,
            Genre = entity.Genre.Count > 0 ? string.Join(", ", entity.Genre) : null,
            ThumbnailUrl = entity.ThumbnailUrl,
        };
    }

    public async Task<PreviewChaptersDto?> GetChaptersAsync(string mihonId, CancellationToken token = default)
    {
        var resolved = await ResolveAsync(mihonId, token).ConfigureAwait(false);
        if (resolved == null)
        {
            _logger.LogWarning(
                "Preview chapters: no browse row stored for {MihonId} — it can't be opened. "
                + "Rows only reachable through a live search were never persisted.", mihonId);
            return null;
        }
        (LatestSerieEntity entity, ISourceInterop src) = resolved.Value;

        Manga? manga = ToSourceManga(entity);
        if (manga == null)
        {
            _logger.LogWarning("Preview chapters: browse row {MihonId} ({Provider}) has no URL to fetch from.",
                mihonId, entity.Provider);
            return null;
        }

        List<ParsedChapter>? chapters = _cache.Get<List<ParsedChapter>>($"pv:{Inst}:ch:{mihonId}");
        if (chapters == null)
        {
            chapters = await src.GetChaptersAsync(manga, token).ConfigureAwait(false);
            if (chapters == null)
                return null;
            _cache.Set($"pv:{Inst}:ch:{mihonId}", chapters, CacheTtl);
        }

        return new PreviewChaptersDto
        {
            MihonId = mihonId,
            Title = entity.Title,
            Chapters = chapters.Select((c, i) => new PreviewChapterDto
            {
                Index = i,
                Name = string.IsNullOrEmpty(c.ParsedName) ? c.Name : c.ParsedName,
                Number = c.ParsedNumber != 0 ? c.ParsedNumber : (decimal?)null,
                DateUpload = c.DateUpload == default ? null : c.DateUpload.UtcDateTime
            }).ToList()
        };
    }

    public async Task<PreviewPagesDto?> GetPagesAsync(string mihonId, int chapterIndex, Guid? userId = null, CancellationToken token = default)
    {
        List<Page>? pages = await GetPageListAsync(mihonId, chapterIndex, userId, token).ConfigureAwait(false);
        return pages == null ? null : new PreviewPagesDto { PageCount = pages.Count };
    }

    public async Task<(Stream? stream, string contentType)> GetPageImageAsync(string mihonId, int chapterIndex, int pageIndex, Guid? userId = null, CancellationToken token = default)
    {
        // A Browse preview is someone reading: same priority as the library reader.
        Mihon.ExtensionsBridge.Core.Runtime.Sidecar.ImageFetchPriority.MarkInteractive();
        string imgKey = $"pv:{Inst}:img:{mihonId}:{chapterIndex}:{pageIndex}";
        if (_imageCache.TryGet(imgKey, out StreamImageCache.Entry cached))
            return (new MemoryStream(cached.Bytes, writable: false), cached.ContentType);

        List<Page>? pages = await GetPageListAsync(mihonId, chapterIndex, userId, token).ConfigureAwait(false);
        if (pages == null || pageIndex < 0 || pageIndex >= pages.Count)
            return (null, "");

        var resolved = await ResolveAsync(mihonId, token).ConfigureAwait(false);
        if (resolved == null)
            return (null, "");

        ContentTypeStream? img;
        try
        {
            img = await SourceTimeout
                .RunAsync(c => resolved.Value.source.GetPageImageAsync(pages[pageIndex], c), StreamImageTimeout, token)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Preview page image timed out for {MihonId} ch {Chapter} page {Page}", mihonId, chapterIndex, pageIndex);
            return (null, "");
        }
        if (img == null)
            return (null, "");

        string ct = string.IsNullOrEmpty(img.ContentType) ? "image/jpeg" : img.ContentType;
        byte[] bytes = img.ToArray();
        _imageCache.Set(imgKey, bytes, ct, userId);
        return (new MemoryStream(bytes, writable: false), ct);
    }

    private async Task<List<Page>?> GetPageListAsync(string mihonId, int chapterIndex, Guid? userId, CancellationToken token)
    {
        string key = $"pv:{Inst}:pg:{mihonId}:{chapterIndex}";
        List<Page>? pages = _cache.Get<List<Page>>(key);
        if (pages != null)
            return pages;

        // Every `return null` below surfaces to the caller as a bare 404 with no
        // body, which is indistinguishable from "that chapter doesn't exist" and
        // told us nothing when preview reading failed in the wild. Each one now
        // says which of them it was.
        var resolved = await ResolveAsync(mihonId, token).ConfigureAwait(false);
        if (resolved == null)
        {
            _logger.LogWarning("Preview: no usable source for {MihonId} — it may be uninstalled or disabled.", mihonId);
            return null;
        }
        (LatestSerieEntity entity, ISourceInterop src) = resolved.Value;

        string chapterKey = $"pv:{Inst}:ch:{mihonId}";
        List<ParsedChapter>? chapters = _cache.Get<List<ParsedChapter>>(chapterKey);
        bool fromCache = chapters != null;
        if (chapters == null)
        {
            Manga? manga = ToSourceManga(entity);
            if (manga == null)
            {
                _logger.LogWarning("Preview: browse row {MihonId} ({Provider}) has no URL to fetch from.", mihonId, entity.Provider);
                return null;
            }
            chapters = await src.GetChaptersAsync(manga, token).ConfigureAwait(false);
            if (chapters == null)
            {
                _logger.LogWarning("Preview: {Provider} returned no chapter list for {Title}.", entity.Provider, entity.Title);
                return null;
            }
            _cache.Set(chapterKey, chapters, CacheTtl);
        }

        // An index past the end of a CACHED list usually means the listing moved
        // under us — the source published or withdrew chapters after this list was
        // taken, and every index shifted. Re-ask once before giving up, rather
        // than 404ing until the 30-minute cache happens to expire.
        if (chapterIndex >= chapters.Count && fromCache)
        {
            Manga? manga = ToSourceManga(entity);
            List<ParsedChapter>? fresh = manga == null
                ? null
                : await src.GetChaptersAsync(manga, token).ConfigureAwait(false);
            if (fresh != null)
            {
                _logger.LogInformation(
                    "Preview: chapter index {Index} was past the cached list for {Provider} ({Old} chapters); re-fetched and got {New}.",
                    chapterIndex, entity.Provider, chapters.Count, fresh.Count);
                chapters = fresh;
                _cache.Set(chapterKey, chapters, CacheTtl);
            }
        }

        if (chapterIndex < 0 || chapterIndex >= chapters.Count)
        {
            _logger.LogWarning(
                "Preview: chapter index {Index} is out of range for {Provider} '{Title}', which lists {Count} chapter(s).",
                chapterIndex, entity.Provider, entity.Title, chapters.Count);
            return null;
        }

        pages = await src.GetPagesAsync(chapters[chapterIndex], token).ConfigureAwait(false);

        // A locked/paid chapter comes back empty when the site session has
        // lapsed. If the user has a login for this source, re-authenticate
        // (refreshing cookies in the shared jar) and try once more.
        if ((pages == null || pages.Count == 0) && userId != null)
        {
            bool relogged = await RateLimitedReloginAsync(userId.Value, entity.Provider, token).ConfigureAwait(false);
            if (relogged)
                pages = await src.GetPagesAsync(chapters[chapterIndex], token).ConfigureAwait(false);
        }

        if (pages != null)
            _cache.Set(key, pages, CacheTtl);
        return pages;
    }

    // ── Library streaming (read a not-yet-downloaded chapter live) ──────────
    // Same live-from-source mechanism as preview, but resolved from a library
    // series + chapter number instead of a Browse item. Lets the reader open
    // chapters that are still downloading or haven't been downloaded at all.

    // Paid/locked chapters surface as an exception at page-fetch time (the chapter
    // API has no lock field): "requires purchase", "log in via webview and
    // purchased this chapter to read", etc. Matched so genuine transient errors
    // (e.g. "Timed out waiting for page list") are NOT treated as locked.
    private static readonly Regex PurchaseError = new(
        @"(requires?\s+purchase|must\s+purchase|purchased?\s+this\s+chapter|log\s*in\s+via\s+webview|unlock\s+to\s+read|coins?\s+to\s+read|premium\s+chapter|chapter\s+locked|coins?\s+required)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Cache slot for "the sources said this chapter is paid".</summary>
    private static string LockedKey(Guid seriesId, decimal chapterNumber) =>
        $"lib:locked:{seriesId}:{chapterNumber}";

    private static bool IsPurchaseError(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
            if (!string.IsNullOrEmpty(e.Message) && PurchaseError.IsMatch(e.Message))
                return true;
        return false;
    }

    /// <param name="nextSource">
    /// The reader's "Switch source": reload the chapter from the next source down
    /// the list instead of the one that served it. Each press passes over one
    /// more; once every source has been passed over, it starts again from the top.
    /// </param>
    public async Task<PreviewPagesDto?> GetLibraryStreamPagesAsync(Guid seriesId, decimal chapterNumber, Guid? userId = null, bool forceRefresh = false, bool refreshChapterList = false, CancellationToken token = default,
        bool nextSource = false)
    {
        if (nextSource)
        {
            forceRefresh = true;
            string skipKey = SkipKey(seriesId, chapterNumber);
            HashSet<Guid> skip = _cache.Get<HashSet<Guid>>(skipKey) ?? [];
            if (_cache.TryGetValue($"lib:win:{seriesId}:{chapterNumber}", out Guid current))
            {
                int sources = (await GetCapableProvidersAsync(seriesId, chapterNumber, token).ConfigureAwait(false)).Count;
                skip.Add(current);
                // All passed over: back to the top, still moving off this one.
                if (skip.Count >= sources)
                    skip = [current];
            }
            _cache.Set(skipKey, skip, CacheTtl);
        }
        List<Page>? pages = await GetLibraryPageListAsync(seriesId, chapterNumber, userId, forceRefresh, refreshChapterList, token).ConfigureAwait(false);
        if (pages == null)
            return null;
        // Locked is what the sources SAID, not merely "no pages arrived". An empty
        // result with no paywall evidence is a failed read: reporting it as paid
        // tells someone to buy a chapter that is free and that they may already
        // be able to open a minute later.
        bool locked = pages.Count == 0
            && _cache.TryGetValue(LockedKey(seriesId, chapterNumber), out bool l)
            && l;
        // Which source served it, and how many could, for the reader's "Switch source".
        string? source = null;
        int sourceCount = 0;
        if (pages.Count > 0)
        {
            List<SeriesProviderEntity> capable = await GetCapableProvidersAsync(seriesId, chapterNumber, token).ConfigureAwait(false);
            sourceCount = capable.Count;
            if (_cache.TryGetValue($"lib:win:{seriesId}:{chapterNumber}", out Guid w))
                source = capable.FirstOrDefault(p => p.Id == w)?.Provider;
        }
        return new PreviewPagesDto { PageCount = pages.Count, Locked = locked, Source = source, SourceCount = sourceCount };
    }

    /// <summary>Sources the reader's "Switch source" has passed over for this chapter.</summary>
    private static string SkipKey(Guid seriesId, decimal chapterNumber) => $"lib:skip:{seriesId}:{chapterNumber}";

    public async Task<(Stream? stream, string contentType)> GetLibraryStreamPageImageAsync(Guid seriesId, decimal chapterNumber, int pageIndex, Guid? userId = null, CancellationToken token = default)
    {
        // The reader is waiting on this: it goes ahead of the download queue
        // for this source's image slots (SourceImageGate).
        Mihon.ExtensionsBridge.Core.Runtime.Sidecar.ImageFetchPriority.MarkInteractive();
        // Served from RAM on the way back / re-scroll — no source round-trip.
        string imgKey = $"lib:img:{seriesId}:{chapterNumber}:{pageIndex}";
        if (_imageCache.TryGet(imgKey, out StreamImageCache.Entry cached))
            return (new MemoryStream(cached.Bytes, writable: false), cached.ContentType);

        List<Page>? pages = await GetLibraryPageListAsync(seriesId, chapterNumber, userId, false, false, token).ConfigureAwait(false);
        if (pages == null || pageIndex < 0 || pageIndex >= pages.Count)
            return (null, "");

        // Use the source that produced the cached page list, so page indices match.
        var resolved = await ResolveWinningProviderAsync(seriesId, chapterNumber, token).ConfigureAwait(false);
        if (resolved == null)
            return (null, "");

        ContentTypeStream? img;
        try
        {
            img = await SourceTimeout
                .RunAsync(c => resolved.Value.src.GetPageImageAsync(pages[pageIndex], c), StreamImageTimeout, token)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Stream page image timed out for series {SeriesId} ch {Chapter} page {Page}", seriesId, chapterNumber, pageIndex);
            return (null, "");
        }
        if (img == null)
            return (null, "");

        string ct = string.IsNullOrEmpty(img.ContentType) ? "image/jpeg" : img.ContentType;
        byte[] bytes = img.ToArray();
        _imageCache.Set(imgKey, bytes, ct, userId);
        return (new MemoryStream(bytes, writable: false), ct);
    }

    /// <summary>
    /// Fetches page 0's image from a candidate source to confirm its image host is
    /// alive (a source can serve a page LIST but hang on the images). Caches the
    /// image so the first page then loads instantly. Returns false on timeout /
    /// failure so the caller falls through to the next source in priority order.
    /// </summary>
    private enum Probe { Failed, Live, Cached }

    /// <param name="trustCached">
    /// Page 0 already in the cache came from THIS source (it won last time). The
    /// cache key does not say which source an image came from, and with sources
    /// re-ranked by health another one can win now: trusting its cached page 0
    /// let a source win, and be reported healthy, on an image it never served.
    /// </param>
    /// <param name="onFailure">Told why when it fails, for SourceHealthService; not told for a client abort.</param>
    private async Task<Probe> ProbeAndCacheFirstImageAsync(
        Guid seriesId, decimal chapterNumber, ISourceInterop src, List<Page> pages, CancellationToken token,
        bool trustCached, Action<SourceFailureKind>? onFailure = null, Guid? userId = null)
    {
        // The reader is waiting on this: it goes ahead of the download queue
        // for this source's image slots (SourceImageGate).
        Mihon.ExtensionsBridge.Core.Runtime.Sidecar.ImageFetchPriority.MarkInteractive();
        if (pages.Count == 0)
            return Probe.Failed;
        string imgKey = $"lib:img:{seriesId}:{chapterNumber}:0";
        if (trustCached && _imageCache.TryGet(imgKey, out _))
            return Probe.Cached; // page 0 already cached from this source
        try
        {
            ContentTypeStream? img = await SourceTimeout
                .RunAsync(c => src.GetPageImageAsync(pages[0], c), StreamProbeTimeout, token)
                .ConfigureAwait(false);
            if (img == null)
            {
                onFailure?.Invoke(SourceFailureKind.Error);
                return Probe.Failed;
            }
            string ct = string.IsNullOrEmpty(img.ContentType) ? "image/jpeg" : img.ContentType;
            _imageCache.Set(imgKey, img.ToArray(), ct, userId);
            return Probe.Live;
        }
        // 15 s is a probe limit, not a source failing: an error, not a timeout step-down.
        catch (TimeoutException) { onFailure?.Invoke(SourceFailureKind.Error); return Probe.Failed; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }  // the reader went away
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stream: image probe errored for ch {Chapter}", chapterNumber);
            onFailure?.Invoke(SourceHealthService.Classify(ex));
            return Probe.Failed;
        }
    }

    /// <summary>
    /// Every capable, permanent source that carries this chapter, ENABLED ones first
    /// and in the user's priority order. Streaming tries them in order so a
    /// failing/locked/slow source falls through to the next instead of failing the read.
    /// </summary>
    /// <summary>
    /// Explains a "no capable provider" 404. Only runs on that path, so the extra
    /// query costs nothing in the normal case.
    /// </summary>
    private async Task LogNoCapableProviderAsync(Guid seriesId, decimal chapterNumber, CancellationToken token)
    {
        try
        {
            SeriesEntity? series = await _db.Series.Include(x => x.Sources).AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == seriesId, token).ConfigureAwait(false);
            if (series == null)
            {
                _logger.LogWarning("Stream: ch {Chapter} 404s — series {SeriesId} does not exist.", chapterNumber, seriesId);
                return;
            }

            int total = series.Sources.Count;
            int remote = series.Sources.Count(p =>
                !p.IsUnknown && !p.IsLocal && !p.IsUninstalled && !string.IsNullOrEmpty(p.MihonProviderId));
            int listing = series.Sources.Count(p => p.Chapters.Any(c => !c.IsDeleted && c.Number == chapterNumber));

            _logger.LogWarning(
                "Stream: ch {Chapter} of \"{Title}\" ({SeriesId}) 404s — no capable source. " +
                "{Total} source(s), {Remote} usable remotely, {Listing} listing this chapter. " +
                "A usable source that does not list the chapter means the chapter list is stale; " +
                "scan the series or let its source refresh.",
                chapterNumber, series.Title, seriesId, total, remote, listing);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stream: ch {Chapter} of series {SeriesId} 404s; could not describe why.", chapterNumber, seriesId);
        }
    }

    private async Task<List<SeriesProviderEntity>> GetCapableProvidersAsync(Guid seriesId, decimal chapterNumber, CancellationToken token)
    {
        // Every streamed page image resolves its source through here, and the
        // query loads the series with every source's whole chapter list: a
        // 100-page chapter was 100 such loads. A minute of reuse covers a
        // chapter being read; the source handles themselves are still looked
        // up per call, so a sidecar restart cannot strand a cached one.
        string key = $"lib:capable:{seriesId}:{chapterNumber}";
        if (_cache.TryGetValue(key, out List<SeriesProviderEntity>? hit) && hit != null)
            return hit;
        List<SeriesProviderEntity> found = await LoadCapableProvidersAsync(seriesId, chapterNumber, token).ConfigureAwait(false);
        if (found.Count > 0)
            _cache.Set(key, found, TimeSpan.FromSeconds(60));
        return found;
    }

    private async Task<List<SeriesProviderEntity>> LoadCapableProvidersAsync(Guid seriesId, decimal chapterNumber, CancellationToken token)
    {
        SeriesEntity? series = await _db.Series.Include(s => s.Sources).AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == seriesId, token).ConfigureAwait(false);
        if (series == null)
            return new List<SeriesProviderEntity>();

        // "Capable" = technically usable for streaming (a resolvable remote source
        // carrying this chapter). A user-disabled source is NOT excluded here — it's
        // still tried, just ranked last, so a dead active source falls through to
        // whatever can actually serve the chapter.
        bool Capable(SeriesProviderEntity p) =>
            !p.IsUnknown && !p.IsLocal && !p.IsUninstalled && !string.IsNullOrEmpty(p.MihonProviderId);
        // A row flagged deleted counts too, last: it is a copy that was cleaned up
        // (a duplicate download, a bad archive), and the source still has the
        // chapter. The chapter list keeps such numbers (ListedChapterGroups), so the
        // reader must be able to open them.
        bool HasChapter(SeriesProviderEntity p) => p.Chapters.Any(c => c.Number == chapterNumber);
        bool HasLiveRow(SeriesProviderEntity p) => p.Chapters.Any(c => !c.IsDeleted && c.Number == chapterNumber);

        // ENABLED first, then the user's per-series Priority (0 = highest), then storage.
        //
        // Enabled-ness is the primary key, not a tie-breaker. It used to sort third, behind
        // Priority, which meant a DISABLED source sitting at priority 0 was tried before every
        // enabled source below it — so the reader streamed from a source the user had switched
        // off, and only fell through to the green ones once it failed. Turning a source off in
        // the UI has to mean the reader stops reaching for it first.
        //
        // Disabled sources stay in the list, ranked last: they are the final fallback when no
        // enabled source can serve the chapter, which beats failing the read outright.
        //
        // Streaming walks this order and commits to the first source that serves the pages AND
        // their images, so one that times out or whose image host is dead steps down on its own.
        return series.Sources
            .Where(p => Capable(p) && HasChapter(p))
            .OrderByDescending(p => !p.IsDisabled)
            .ThenByDescending(HasLiveRow)
            .ThenBy(p => p.Priority)
            .ThenByDescending(p => p.IsStorage)
            .ToList();
    }

    /// <summary>
    /// A reader timeout is 20 s, against 120 s for a download, so one slow reader
    /// call (a Cloudflare solve, a big chapter list) is only a plain error, not
    /// the instant step-down a download timeout is: that step-down is shared with
    /// the downloads, which would have waited long enough.
    /// </summary>
    private static SourceFailureKind ForReader(SourceFailureKind k) =>
        k == SourceFailureKind.Timeout ? SourceFailureKind.Error : k;

    /// <summary>
    /// The streaming order with sources that failed recently (SourceHealthService,
    /// shared with the downloader) moved behind the other enabled ones. A stalled
    /// download queue does not count: it says nothing about reading. Applied on
    /// every read rather than cached with the list, so a step-down or a recovery
    /// shows at once. AllManga's captcha cost about 9 s on every open before.
    /// </summary>
    private List<SeriesProviderEntity> Ranked(List<SeriesProviderEntity> providers) =>
        providers
            .OrderByDescending(p => !p.IsDisabled)
            .ThenBy(p => _health.IsUnhealthy(p))
            .ToList();

    /// <summary>Resolves one specific source to its live chapter object.</summary>
    /// <returns>fromDb: rebuilt from the stored row because the live listing lacks it (a coin-gated chapter).</returns>
    private async Task<(SeriesProviderEntity provider, ISourceInterop src, ParsedChapter chapter, bool fromDb)?> ResolveProviderChapterAsync(
        SeriesProviderEntity target, decimal chapterNumber, bool forceRefresh, CancellationToken token)
    {
        ISourceInterop src;
        try
        {
            // Streaming a library chapter runs on the series owner's sidecar (their site logins).
            Guid owner = await _db.Series.AsNoTracking().Where(s => s.Id == target.SeriesId)
                .Select(s => s.OwnerId).FirstOrDefaultAsync(token).ConfigureAwait(false);
            src = await _mihon.SourceFromProviderIdAsync(target.MihonProviderId!, owner, token).ConfigureAwait(false);
        }
        catch (Exception e) { _logger.LogWarning(e, "Stream: could not resolve source for {Provider}", target.Provider); return null; }
        if (src == null)
            return null;

        // Re-asking the source for its whole CHAPTER LIST is a separate, far more
        // expensive thing than re-fetching one chapter's pages, and the two must
        // not share a flag.
        //
        // This call is bounded at StreamSourceTimeout (20s) and runs once per
        // candidate source, so a slow or wedged source costs 20s of the reader's
        // open before it steps down to the next one. Tying it to the ordinary
        // page refresh meant every open of an undownloaded chapter paid that —
        // and bought nothing, because the listing is only used to map a chapter
        // number to its URL, which does not change, and a chapter missing from
        // the listing already falls through to the DB reconstruction below.
        //
        // The one case that genuinely needs a fresh listing is the locked-chapter
        // poll: a coin-gated chapter is absent from the listing until it is
        // owned, so "has it appeared yet" is exactly a question about the list.
        string cacheKey = $"lib:ch:{target.Id}";
        if (forceRefresh)
            _cache.Remove(cacheKey);

        List<ParsedChapter>? chapters = _cache.Get<List<ParsedChapter>>(cacheKey);
        if (chapters == null)
        {
            Manga? manga = target.ToManga();
            if (manga == null)
                return null;
            try { chapters = await SourceTimeout.RunAsync(c => src.GetChaptersAsync(manga, c), StreamSourceTimeout, token).ConfigureAwait(false); }
            // The reader closed the request: not the source's failure, and not
            // worth a warning (they made up most of these lines).
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stream: source {Provider} failed/timed out fetching chapter list; trying its saved chapter link", target.Provider);
                // Only a captcha is held against the source here. The listing is
                // shared by every chapter, so each retry of one read would count
                // as new evidence, and a 20 s limit says little about the 120 s a
                // download allows its listing.
                if (SourceHealthService.Classify(ex) == SourceFailureKind.Captcha)
                    _health.ReportFailure(target, target.Title, SourceFailureKind.Captcha);
                chapters = null;
            }
            // No listing (the site's chapter page is down, slow or behind a
            // challenge): fall through to the chapter's saved link below rather
            // than giving up. The listing only maps a number to its link, which
            // the database already has; the page fetch itself may still work.
            if (chapters != null)
            {
                chapters.ForEach(a => { if (string.IsNullOrEmpty(a.Scanlator)) a.Scanlator = target.Provider; });
                _cache.Set(cacheKey, chapters, CacheTtl);
            }
        }

        ParsedChapter? match = ScopedToScanlator(chapters ?? [], target).FirstOrDefault(c => c.ParsedNumber == chapterNumber);
        if (match != null)
            return (target, src, match, false);

        // Not in the source's live chapter listing — this is the coin-gated-chapter
        // case LockedChapterSupplementService documents: sites running the WordPress
        // "lock chapters" plugin render a locked chapter with no <a href>, so the
        // extension's GetChaptersAsync silently drops it and can never match it here,
        // regardless of whether the user's site login actually owns it now. Fall back
        // to the DB's stored chapter (Number + Url, scraped once and persisted) and
        // hand its URL straight to GetPagesAsync — the same reconstruction
        // SeriesCommandService.ChapterToParsedChapter already uses for downloads, just
        // applied to the instant-read path too so a purchased chapter doesn't have to
        // wait for the next queued download to become readable.
        Models.Chapter? stored = target.Chapters.FirstOrDefault(c => c.Number == chapterNumber && !string.IsNullOrEmpty(c.Url));
        if (stored == null)
            return null;

        var reconstructed = new ParsedChapter
        {
            // Chapter.Url in the DB is the ABSOLUTE purchase/source link (see
            // SeriesCommandService's "backfill the purchase/source link" comment) —
            // but ParsedChapter.Url becomes SChapter.url, which HttpSource extensions
            // treat as a path RELATIVE to their own baseUrl (ConversionsExtensions:
            // RealUrl comes from source.getChapterUrl(chapter), a *different*,
            // already-absolutized value). Handing the absolute URL to both fields
            // made GetPagesAsync request baseUrl+absoluteUrl — a malformed, always-
            // failing double-domain URL — which is why purchased/unlocked chapters
            // never actually loaded even with a valid site login.
            Url = ToRelativeUrl(stored.Url),
            RealUrl = stored.Url ?? string.Empty,
            Name = stored.Name ?? string.Empty,
            ParsedName = stored.Name ?? string.Empty,
            ChapterNumber = (float)chapterNumber,
            ParsedNumber = chapterNumber,
            Index = stored.ProviderIndex,
            Scanlator = string.IsNullOrEmpty(target.Scanlator) ? target.Provider : target.Scanlator,
            DateUpload = stored.ProviderUploadDate.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(stored.ProviderUploadDate.Value, DateTimeKind.Utc))
                : DateTimeOffset.UtcNow,
        };
        return (target, src, reconstructed, true);
    }

    /// <summary>The same scanlator scoping the download path uses.</summary>
    private static IEnumerable<ParsedChapter> ScopedToScanlator(IEnumerable<ParsedChapter> pool, SeriesProviderEntity target) =>
        target.Scanlator == target.Provider || string.IsNullOrEmpty(target.Scanlator)
            ? pool.Where(a => string.IsNullOrEmpty(a.Scanlator) || a.Scanlator == target.Provider)
            : pool.Where(a => a.Scanlator == target.Scanlator);

    /// <summary>
    /// Other uploads of the same chapter in this source's cached listing, at most
    /// two. A site can list one number twice, a re-upload beside a broken first
    /// try (MangaFire, A Ranker's Guide ch 39/40: 11 pages next to 133).
    /// </summary>
    private List<ParsedChapter> OtherUploads(SeriesProviderEntity target, ParsedChapter chosen)
    {
        List<ParsedChapter>? chapters = _cache.Get<List<ParsedChapter>>($"lib:ch:{target.Id}");
        if (chapters == null)
            return [];
        return ScopedToScanlator(chapters, target)
            .Where(c => c.ParsedNumber == chosen.ParsedNumber && c.Url != chosen.Url)
            .Take(2)
            .ToList();
    }

    /// <summary>Strips scheme+host off an absolute URL, leaving the path (+query/fragment)
    /// an HttpSource extension expects for SChapter.url. Returns the input unchanged if
    /// it isn't a valid absolute URL (already relative, or malformed).</summary>
    private static string ToRelativeUrl(string? absoluteUrl)
    {
        if (string.IsNullOrEmpty(absoluteUrl))
            return string.Empty;
        return Uri.TryCreate(absoluteUrl, UriKind.Absolute, out Uri? u) ? u.PathAndQuery + u.Fragment : absoluteUrl;
    }

    /// <summary>Resolves the source that served the cached page list (for image fetches).</summary>
    private async Task<(SeriesProviderEntity provider, ISourceInterop src, ParsedChapter chapter, bool fromDb)?> ResolveWinningProviderAsync(
        Guid seriesId, decimal chapterNumber, CancellationToken token)
    {
        List<SeriesProviderEntity> providers = Ranked(await GetCapableProvidersAsync(seriesId, chapterNumber, token).ConfigureAwait(false));
        if (providers.Count == 0)
            return null;

        Guid winnerId = _cache.TryGetValue($"lib:win:{seriesId}:{chapterNumber}", out Guid w) ? w : Guid.Empty;
        SeriesProviderEntity target = (winnerId != Guid.Empty ? providers.FirstOrDefault(p => p.Id == winnerId) : null) ?? providers.First();
        return await ResolveProviderChapterAsync(target, chapterNumber, false, token).ConfigureAwait(false);
    }

    /// <summary>
    /// One source's page-list attempt: timeout-bounded, with a re-login retry for
    /// coin sources whose session lapsed. Returns null on failure/timeout, an empty
    /// list when the source withholds the pages (locked), or the pages.
    /// </summary>
    /// <param name="onFailure">Told why, when the result is null (SourceHealthService).</param>
    private async Task<List<Page>?> TryGetPagesFromSourceAsync(
        ISourceInterop src, ParsedChapter chapter, SeriesProviderEntity provider, Guid? userId, CancellationToken token,
        Action<SourceFailureKind>? onFailure = null)
    {
        async Task<List<Page>?> Fetch()
        {
            try
            {
                return await SourceTimeout.RunAsync(c => src.GetPagesAsync(chapter, c), StreamSourceTimeout, token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Stream: source {Provider} timed out fetching pages for ch {Chapter}", provider.Provider, chapter.ParsedNumber);
                onFailure?.Invoke(SourceFailureKind.Timeout);
                return null;
            }
            catch (Exception ex) when (IsPurchaseError(ex)) { return new List<Page>(); }  // locked on this source
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }  // the reader went away
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stream: source {Provider} failed page list for ch {Chapter}", provider.Provider, chapter.ParsedNumber);
                onFailure?.Invoke(SourceHealthService.Classify(ex));
                return null;
            }
        }

        List<Page>? pages = await Fetch().ConfigureAwait(false);
        if ((pages == null || pages.Count == 0) && userId != null)
        {
            bool relogged = await RateLimitedReloginAsync(userId.Value, provider.Provider, token).ConfigureAwait(false);
            if (relogged)
                pages = await Fetch().ConfigureAwait(false);
        }

        // Last resort for a chapter the user has already bought: on vcomics/Astro
        // sites the paid pages are NEVER in the HTML the extension scrapes — not
        // even for the purchaser — so the extension can only ever say "locked".
        // Ask the same authenticated endpoint the site's own reader uses. Returns
        // null unless the session actually owns the chapter, so this can't hand
        // back pages for something unpaid.
        if (pages == null || pages.Count == 0)
        {
            Guid owner = await _db.Series.AsNoTracking().Where(s => s.Id == provider.SeriesId)
                .Select(s => s.OwnerId).FirstOrDefaultAsync(token).ConfigureAwait(false);
            List<Page>? owned = await _vcomics
                .TryGetPurchasedPagesAsync(owner, AbsoluteChapterUrl(chapter, provider), token).ConfigureAwait(false);
            if (owned is { Count: > 0 })
                return owned;
        }
        return pages;
    }

    /// <summary>
    /// Best-effort absolute URL for a chapter: the source reports RealUrl absolute,
    /// but fall back to resolving the (relative) chapter URL against the series URL.
    /// </summary>
    private static string? AbsoluteChapterUrl(ParsedChapter chapter, SeriesProviderEntity provider)
    {
        if (!string.IsNullOrWhiteSpace(chapter.RealUrl) &&
            Uri.TryCreate(chapter.RealUrl, UriKind.Absolute, out _))
            return chapter.RealUrl;

        if (!string.IsNullOrWhiteSpace(chapter.Url))
        {
            if (Uri.TryCreate(chapter.Url, UriKind.Absolute, out _))
                return chapter.Url;
            if (!string.IsNullOrWhiteSpace(provider.Url) &&
                Uri.TryCreate(provider.Url, UriKind.Absolute, out Uri? seriesUri) &&
                Uri.TryCreate(seriesUri, chapter.Url, out Uri? combined))
                return combined.ToString();
        }
        return null;
    }

    /// <summary>
    /// Clears Chapter.IsLocked once a live fetch actually returns pages for it.
    /// The chapters used to resolve/fetch above come from an AsNoTracking() query
    /// (GetCapableProvidersAsync), so this re-fetches the provider tracked and
    /// mutates the real entity — same "reload before mutating" requirement as the
    /// user detached-entity fixes elsewhere in this codebase. No-op if the flag is
    /// already clear, so this doesn't add a write on every ordinary page load.
    /// </summary>
    private async Task ClearLockedFlagAsync(Guid providerId, decimal chapterNumber, CancellationToken token)
    {
        try
        {
            SeriesProviderEntity? provider = await _db.SeriesProviders.FirstOrDefaultAsync(p => p.Id == providerId, token).ConfigureAwait(false);
            Models.Chapter? cha = provider?.Chapters.FirstOrDefault(c => c.Number == chapterNumber);
            if (cha == null)
                return;

            // Owned here means owned: the series' other sources stop calling it
            // paid too. Checked even when this source was already unlocked, so
            // chapters unlocked before this rule existed get fixed on their next read.
            List<SeriesProviderEntity> siblings = await _db.SeriesProviders
                .Where(p => p.SeriesId == provider!.SeriesId && p.Id != providerId)
                .ToListAsync(token).ConfigureAwait(false);
            List<SeriesProviderEntity> siblingsUnlocked = Downloads.DownloadCommandService.UnlockOnOtherSources(siblings, providerId, chapterNumber);
            foreach (SeriesProviderEntity s in siblingsUnlocked)
                _db.Touch(s, p => p.Chapters);

            // Readable = owned: the source's lock symbol in the title would keep
            // the badge on "paid" with IsLocked already clear.
            bool renamed = cha.Name != ModelExtensions.StripLockSymbol(cha.Name);
            cha.Name = ModelExtensions.StripLockSymbol(cha.Name);
            if (renamed)
                _db.Touch(provider!, p => p.Chapters);

            if (!cha.IsLocked)
            {
                if (siblingsUnlocked.Count > 0 || renamed)
                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
                return;
            }
            cha.IsLocked = false;
            // The reader just proved this chapter is readable, so the paywall
            // backoff no longer applies — it should queue on the next scan
            // rather than waiting out an interval meant for chapters we cannot
            // open at all.
            cha.LockedCheckedAt = null;

            // Unlocking has to put the chapter back in line for download.
            //
            // A coin-gated chapter is CREATED with ShouldDownload = false, on
            // purpose — there is no sense queueing something the source will
            // refuse. Nothing ever set it back, so a chapter that later became
            // free (or was purchased) was readable and permanently un-downloaded:
            // it just sat there, never queued by anything.
            //
            // The condition is the same one every other writer of this flag uses
            // (SeriesExtensions): download it unless it sits below the provider's
            // cutoff. Already-downloaded chapters keep their file and are left
            // alone.
            if (!cha.ShouldDownload && string.IsNullOrEmpty(cha.Filename))
            {
                bool wanted = provider!.ContinueAfterChapter == null || provider.ContinueAfterChapter < cha.Number;
                if (wanted)
                {
                    cha.ShouldDownload = true;
                    _logger.LogInformation(
                        "Chapter {Chapter} of provider {Provider} unlocked — queued for download.",
                        chapterNumber, provider.Provider);
                }
            }

            _db.Touch(provider!, p => p.Chapters);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);

            // Queue it NOW. Marking it wanted only took effect at the series' next
            // scan, up to a couple of hours after the user had just bought it.
            if (cha.ShouldDownload && string.IsNullOrEmpty(cha.Filename))
            {
                Models.Database.SeriesEntity? series = await _db.Series.Include(s => s.Sources)
                    .FirstOrDefaultAsync(s => s.Id == provider!.SeriesId, token).ConfigureAwait(false);
                if (series is { PauseDownloads: false })
                {
                    var chaps = series.GenerateDownloadsFromChapterData(provider!,
                        [Series.SeriesCommandService.ChapterToParsedChapter(cha, provider!)], allowLocked: true);
                    if (chaps.Count > 0)
                        await _downloads.QueueChapterDownloadsAsync(provider!, chaps, token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            // Best-effort — the read itself already succeeded above regardless.
            _logger.LogDebug(ex, "Failed to clear IsLocked for provider {ProviderId} ch {Chapter}", providerId, chapterNumber);
        }
    }

    private async Task<List<Page>?> GetLibraryPageListAsync(Guid seriesId, decimal chapterNumber, Guid? userId, bool forceRefresh, bool refreshChapterList, CancellationToken token)
    {
        string key = $"lib:pg:{seriesId}:{chapterNumber}";
        // The source whose page 0 is in the image cache, if any (see the probe).
        Guid cachedFrom = _cache.TryGetValue($"lib:win:{seriesId}:{chapterNumber}", out Guid cw) ? cw : Guid.Empty;
        // Force refresh skips the cached (often empty) page list so a chapter that
        // just got purchased / turned free is actually re-fetched from the source.
        List<Page>? stale = null;
        Guid staleWinner = Guid.Empty;
        if (forceRefresh)
        {
            // Keep the old list in hand rather than only deleting it: the cached
            // page IMAGES are keyed by page index, so whether they are still
            // correct is a question about how the NEW list compares to this one.
            // That comparison happens after the fetch, below.
            stale = _cache.Get<List<Page>>(key);
            if (_cache.TryGetValue($"lib:win:{seriesId}:{chapterNumber}", out Guid sw))
                staleWinner = sw;
            _cache.Remove(key);
            // A refresh is "look again": the sources' chapter lists may have changed.
            _cache.Remove($"lib:capable:{seriesId}:{chapterNumber}");
        }
        else
        {
            List<Page>? cached = _cache.Get<List<Page>>(key);
            if (cached != null)
                return cached;
        }

        List<SeriesProviderEntity> providers = Ranked(await GetCapableProvidersAsync(seriesId, chapterNumber, token).ConfigureAwait(false));
        // The source that served this chapter last stays first while it can. Its
        // pages are what the reader and the image cache are numbered by, and a
        // health re-ranking switching sources in the middle of a read mixed two
        // sources' pages (another split, other page counts) in one chapter.
        //
        // But only within the tier it ranks in. A source the user has switched
        // off, or one that is failing, kept jumping ahead of the enabled, healthy
        // ones for a day after it won once as a fallback; every reopen went back
        // to it, timed out on its images and never asked the source the user
        // actually chose (2026-11-09: Comic Asura disabled, MangaFire first).
        int previous = cachedFrom == Guid.Empty ? -1 : providers.FindIndex(p => p.Id == cachedFrom);
        if (previous > 0
            && providers[previous].IsDisabled == providers[0].IsDisabled
            && _health.IsUnhealthy(providers[previous]) == _health.IsUnhealthy(providers[0]))
        {
            SeriesProviderEntity kept = providers[previous];
            providers.RemoveAt(previous);
            providers.Insert(0, kept);
        }
        // "Switch source": the ones passed over go last, so they still serve if
        // nothing else can.
        if (_cache.Get<HashSet<Guid>>(SkipKey(seriesId, chapterNumber)) is { Count: > 0 } skipped)
            providers = [.. providers.Where(p => !skipped.Contains(p.Id)), .. providers.Where(p => skipped.Contains(p.Id))];
        if (providers.Count == 0)
        {
            // This is one of the two ways the reader answers 404 for a chapter, and
            // both used to return null in silence — so "it 404s sometimes" left
            // nothing in the log to work from. Say which case it was and what the
            // series actually has, because the answer is usually either "no source
            // lists this chapter" (a stale chapter list) or "every source is
            // local/uninstalled/unknown".
            await LogNoCapableProviderAsync(seriesId, chapterNumber, token).ConfigureAwait(false);
            return null;
        }

        // Try each permanent source in turn; the first that actually serves pages
        // wins. A source that times out, errors, or withholds a paid chapter falls
        // through to the next — so one bad/locked source no longer breaks the read.
        List<Page>? pages = null;
        Guid? winner = null;
        bool anyResolved = false;
        // Why no pages came back, kept apart. TryGetPagesFromSourceAsync already
        // distinguishes them — null for a timeout/exception, an EMPTY list only
        // when the source explicitly said "requires purchase" — and collapsing
        // the two is what told people a free chapter was paid.
        bool anyWithheld = false;
        bool anyFailed = false;
        // First source that served a page list even if its images didn't probe OK —
        // a last resort so a single-source read is never worse than before.
        List<Page>? servedPages = null;
        Guid? servedWinner = null;
        // What each source tried before the winner did, for the log line below:
        // the log never said which source a streamed chapter came from.
        List<string> passedOver = [];
        // Page 0 of the winner is in the image cache, fetched from it just now.
        bool winnerProbedLive = false;

        foreach (SeriesProviderEntity provider in providers)
        {
            token.ThrowIfCancellationRequested();
            var resolved = await ResolveProviderChapterAsync(provider, chapterNumber, refreshChapterList, token).ConfigureAwait(false);
            if (resolved == null)
            {
                passedOver.Add($"{provider.Provider} (no chapter)");
                continue;
            }
            anyResolved = true;
            (_, ISourceInterop src, ParsedChapter chapter, bool fromDb) = resolved.Value;

            // Every upload of this chapter on this source, longest page list first,
            // before stepping down to the next source: the first upload can be a
            // broken one the site never removed.
            List<ParsedChapter> uploads = [chapter, .. OtherUploads(provider, chapter)];
            SourceFailureKind failure = SourceFailureKind.Error;
            List<List<Page>> served = [];
            bool failedHere = false, withheldHere = false;
            foreach (ParsedChapter upload in uploads)
            {
                List<Page>? attempt = await TryGetPagesFromSourceAsync(src, upload, provider, userId, token, k => failure = k).ConfigureAwait(false);
                if (attempt == null)
                {
                    failedHere = true;
                    // A timeout or captcha is the source, not this upload.
                    if (failure is SourceFailureKind.Timeout or SourceFailureKind.Captcha)
                        break;
                }
                else if (attempt.Count == 0)
                    withheldHere = true;
                else
                    served.Add(attempt);
            }
            if (served.Count == 0)
            {
                if (withheldHere)
                {
                    anyWithheld = true;
                    passedOver.Add($"{provider.Provider} (paid)");
                    continue; // the source said "requires purchase" — real paywall evidence
                }
                anyFailed = true;
                // A chapter rebuilt from the database (not in the live listing: a
                // coin-gated one) fails on sources that need their own listing's
                // memo (Philia: HTTP 404). That is our reference, not the source.
                if (!fromDb)
                    _health.ReportFailure(provider, provider.Title, ForReader(failure), chapterNumber);
                passedOver.Add($"{provider.Provider} ({failure.ToString().ToLowerInvariant()})");
                continue; // timed out or errored — says nothing about whether it is paid
            }
            if (uploads.Count > 1)
                _logger.LogInformation("Stream: {Provider} lists ch {Chapter} {Count} times ({Pages} pages); trying the longest first.",
                    provider.Provider, chapterNumber, uploads.Count, string.Join("/", served.Select(x => x.Count)));
            served.Sort((a, b) => b.Count.CompareTo(a.Count));

            if (servedPages == null) { servedPages = served[0]; servedWinner = provider.Id; }

            // A source can return a page LIST but have a dead/timing-out image host,
            // which makes every page time out. Probe page 0's image and only commit
            // to a source that can actually serve images — otherwise fall through to
            // the next one in priority order. The probe caches page 0.
            SourceFailureKind? probeFailure = null;
            Probe probe = Probe.Failed;
            List<Page> chosen = served[0];
            foreach (List<Page> candidate in served)
            {
                chosen = candidate;
                probe = await ProbeAndCacheFirstImageAsync(seriesId, chapterNumber, src, candidate, token,
                    trustCached: provider.Id == cachedFrom, k => probeFailure = k, userId).ConfigureAwait(false);
                if (probe != Probe.Failed)
                    break;
            }
            if (probe != Probe.Failed)
            {
                pages = chosen;
                winner = provider.Id;
                // Only an image actually fetched from it now is evidence it works.
                if (probe == Probe.Live)
                {
                    _health.ReportSuccess(provider, provider.Title);
                    winnerProbedLive = true;
                }
                _logger.LogInformation("Stream: ch {Chapter} of series {SeriesId} served by {Provider}{PassedOver}.",
                    chapterNumber, seriesId, provider.Provider,
                    passedOver.Count == 0 ? "" : " after " + string.Join(", ", passedOver));
                // Pages actually came back — whatever the DB's stale IsLocked flag
                // says, this chapter is reachable now. Persist that so the chapter
                // list (which reads IsLocked, not this live result) stops showing
                // "Locked" for something the reader just proved it can open.
                await ClearLockedFlagAsync(provider.Id, chapterNumber, token).ConfigureAwait(false);
                break;
            }
            _logger.LogWarning("Stream: source {Provider} served a page list but its images wouldn't load for ch {Chapter}; trying the next source", provider.Provider, chapterNumber);
            if (probeFailure is SourceFailureKind pk)
                _health.ReportFailure(provider, provider.Title, pk, chapterNumber);
            passedOver.Add($"{provider.Provider} (images)");
        }

        // No source served serviceable images → fall back to the first that at least
        // returned a page list (the client will retry the images), so a lone-source
        // read is never worse than it was before.
        if (pages == null && servedPages != null)
        {
            pages = servedPages;
            winner = servedWinner;
        }

        // No source could even resolve the chapter → genuinely not found.
        if (!anyResolved)
        {
            _logger.LogWarning(
                "Stream: ch {Chapter} of series {SeriesId} 404s — none of the {Count} capable source(s) could resolve it ({Providers}).",
                chapterNumber, seriesId, providers.Count,
                string.Join(", ", providers.Select(p => p.Provider)));
            return null;
        }

        // A source resolved but none served pages. Whether that is a paywall or a
        // bad afternoon is the difference between "buy this" and "try again", so
        // record which it was for the caller.
        pages ??= new List<Page>();
        _cache.Set(
            LockedKey(seriesId, chapterNumber),
            // Paid only when a source actually SAID so. If every source merely
            // failed — a timeout, a Cloudflare challenge, the extension host
            // restarting mid-read — the chapter is unread, not unpaid.
            pages.Count == 0 && anyWithheld && !anyFailed,
            CacheTtl);

        // Remember which source served the pages so image fetches use the same one.
        if (winner != null)
            // A day, as long as clients keep page images (max-age=86400), so the
            // winner is still known when the page list itself has expired.
            _cache.Set($"lib:win:{seriesId}:{chapterNumber}", winner.Value, TimeSpan.FromDays(1));

        // Drop the cached page images ONLY if this refresh actually changed
        // something. They are keyed by page index, so they go stale exactly when
        // the list they were indexed against changes — a source adding pages, or
        // a different source winning, makes index N mean a different image.
        //
        // Evicting unconditionally is what made a reopen unusable: every page had
        // to come back from the source, and a slow one (Arena Scans) simply timed
        // out, so the reader served NotFound for page after page. An unchanged
        // chapter must reopen from RAM, which is also what makes the force-refresh
        // cheap enough to do on every open.
        //
        // Nothing is dropped when there was no previous list to compare against:
        // guessing "maybe stale" there costs a full re-fetch to protect a mismatch
        // that needs the page count to have changed to occur at all.
        if (forceRefresh && stale != null)
        {
            static string Identity(Page p) => p.ImageUrl ?? p.Url ?? string.Empty;
            bool changed =
                stale.Count != pages.Count
                || (winner != null && staleWinner != Guid.Empty && winner.Value != staleWinner)
                || !stale.Select(Identity).SequenceEqual(pages.Select(Identity));

            if (changed)
            {
                int sweep = Math.Max(stale.Count, pages.Count);
                for (int i = 0; i < sweep; i++)
                    _imageCache.Remove($"lib:img:{seriesId}:{chapterNumber}:{i}");
                _logger.LogInformation(
                    "Stream: chapter {Chapter} of series {SeriesId} changed on refresh ({Old} pages -> {New}); dropped its cached images.",
                    chapterNumber, seriesId, stale.Count, pages.Count);
            }
        }
        else if (winner != null && cachedFrom != Guid.Empty && winner.Value != cachedFrom)
        {
            // No previous list to compare (it expired before the winner did), but
            // the cached images are another source's: index N there is a different
            // page here, which put two sources' pages into one chapter.
            for (int i = winnerProbedLive ? 1 : 0; i < Math.Max(pages.Count, 400); i++)
                _imageCache.Remove($"lib:img:{seriesId}:{chapterNumber}:{i}");
            _logger.LogInformation(
                "Stream: chapter {Chapter} of series {SeriesId} switched source; dropped the previous source's cached images.",
                chapterNumber, seriesId);
        }

        // Cache real results; never poison the cache with an empty list during a
        // forced poll, so the next 3s tick re-checks instead of returning 0.
        //
        // Nor when the sources merely FAILED. An empty list cached after every
        // source errored answered each later non-forced request with 0 pages for
        // half an hour without asking any source again — the web's
        // load-the-next-chapter-while-scrolling path doesn't force, so its retries
        // all got the same empty answer (the Hub always forces, so it never saw
        // this). Only a paywall a source actually stated is worth remembering.
        if (pages.Count > 0 || (!forceRefresh && anyWithheld && !anyFailed))
            _cache.Set(key, pages, CacheTtl);
        return pages;
    }
}
