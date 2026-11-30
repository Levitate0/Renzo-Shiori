using RenzoBackend.Data;
using RenzoBackend.Extensions;
using RenzoBackend.Models;
using RenzoBackend.Models.Abstractions;
using RenzoBackend.Models.Database;
using RenzoBackend.Services.Bridge;
using RenzoBackend.Services.Images.Providers;
using RenzoBackend.Utils;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Mihon.ExtensionsBridge.Models.Abstractions;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace RenzoBackend.Services.Images
{

    public class ThumbCacheService
    {
        
        private readonly ILogger _logger;
        private readonly IHttpClientFactory _factory;
        private readonly AppDbContext _db;
        private readonly CacheOptions _options;
        private readonly List<IImageProvider> _imageProviders;

        // url -> image key. Keys never change once minted, so a stale entry is harmless.
        // shortcut: dropped wholesale past MaxCachedUrls; an LRU if that ever shows up in DB load.
        private const int MaxCachedUrls = 100_000;
        private static readonly ConcurrentDictionary<string, string> _urlCache = new();
        // Only a url being MINTED is locked, and only that url: one global lock across
        // the DB calls made every cover on every page wait behind every other.
        private static readonly KeyedAsyncLock _mintLock = new();

        public ThumbCacheService(IOptions<CacheOptions> options,
            ILogger<ThumbCacheService> logger,
            AppDbContext db,
            IHttpClientFactory factory,
            IWorkingFolderStructure workingFolderStructure,
            MihonBridgeService mihonBridgeService,
            IEnumerable<IImageProvider> imageProviders
            )
        {
            _db = db;
            _logger = logger;          
            _factory = factory;
            _options = options.Value;
            _imageProviders = imageProviders.ToList();
        }

        // Read fresh each time (Key is the primary key): the old copy kept every row
        // forever and served a stale Etag/Extension after the image was refreshed.
        public async ValueTask<EtagCacheEntity?> GetEtagAsync(string key, CancellationToken token = default)
        {
            EtagCacheEntity? c = await _db.ETagCache.AsNoTracking().FirstOrDefaultAsync(e => e.Key == key, token).ConfigureAwait(false);
            if (c == null)
                _logger.LogWarning("ETag with key {key} not found in cache.", key);
            return c;
        }

        private static void Remember(string url, string key)
        {
            if (_urlCache.Count >= MaxCachedUrls)
                _urlCache.Clear();
            _urlCache[url] = key;
        }

        private async Task<string?> MintKeyAsync(string url, CancellationToken token)
        {
            using (await _mintLock.LockAsync(url, token).ConfigureAwait(false))
            {
                if (_urlCache.TryGetValue(url, out string? k))
                    return k;
                EtagCacheEntity? c = await AddInternalUrlAsync(url, null, token).ConfigureAwait(false); // re-checks the DB first
                if (c == null)
                    return null;
                Remember(url, c.Key);
                return c.Key;
            }
        }

        public async ValueTask<string> GetKeyAsync(string url, CancellationToken token = default)
        {
            if (string.IsNullOrEmpty(url))
                return string.Empty;
            if (_urlCache.TryGetValue(url, out string? k))
                return k;
            EtagCacheEntity? c = await _db.ETagCache.AsNoTracking().FirstOrDefaultAsync(e => e.Url == url, token).ConfigureAwait(false);
            if (c != null)
            {
                Remember(url, c.Key);
                return c.Key;
            }
            return await MintKeyAsync(url, token).ConfigureAwait(false) ?? string.Empty;
        }
        public async ValueTask PopulateThumbsAsync(IThumb thumb, string prefix = "/api/image/", CancellationToken token = default)
        {
            thumb.ThumbnailUrl = prefix + await GetKeyAsync(thumb.ThumbnailUrl, token).ConfigureAwait(false);
        }
        public async ValueTask PopulateThumbsAsync(IEnumerable<IThumb> thumbs, string prefix = "/api/image/", CancellationToken token = default)
        {
            List<IThumb> missing = [];
            foreach (IThumb? t in thumbs.ToList())
            {
                if (t == null || string.IsNullOrEmpty(t.ThumbnailUrl))
                    continue;
                if (_urlCache.TryGetValue(t.ThumbnailUrl, out string? k))
                    t.ThumbnailUrl = prefix + k;
                else
                    missing.Add(t);
            }
            if (missing.Count == 0)
                return;

            Dictionary<string, List<IThumb>> byUrl = missing.GroupBy(a => a.ThumbnailUrl, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            List<EtagCacheEntity> found = await _db.ETagCache.AsNoTracking().Where(e => byUrl.Keys.Contains(e.Url)).ToListAsync(token).ConfigureAwait(false);
            foreach (EtagCacheEntity m in found)
            {
                if (!byUrl.Remove(m.Url, out List<IThumb>? ts))
                    continue; // a duplicate row for a url already handled
                foreach (IThumb t in ts)
                {
                    Remember(t.ThumbnailUrl, m.Key);
                    t.ThumbnailUrl = prefix + m.Key;
                }
            }
            foreach (List<IThumb> ts in byUrl.Values)
            {
                string? key = await MintKeyAsync(ts[0].ThumbnailUrl, token).ConfigureAwait(false);
                if (key == null)
                    continue;
                foreach (IThumb t in ts)
                {
                    Remember(t.ThumbnailUrl, key);
                    t.ThumbnailUrl = prefix + key;
                }
            }
        }


        public async Task<bool> CheckETagAsync(string key, string? etag, CancellationToken token = default)
        {
            try
            {
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(etag))
                {
                    return false;
                }

                var cacheEntry = await _db.ETagCache.FirstOrDefaultAsync(e => e.Key == key, token).ConfigureAwait(false);

                if (cacheEntry == null)
                {
                    return false;
                }

                return cacheEntry.Etag == etag;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error checking ETag for key {key}: {ex.Message}");
                return false;
            }
        }


        public async Task<string?> CacheFromUrlAsync(string url, CancellationToken token = default)
        {
            var existingEntry = await _db.ETagCache.FirstOrDefaultAsync(e => e.Url == url, token).ConfigureAwait(false);
            if (existingEntry == null)
                return null;

            {                
                _logger.LogInformation($"Cache entry for the Url {url} already exists.");
                return existingEntry.Url;
            }
        }
        
        public async Task<string?> AddUrlAsync(string url, string? mihonProviderId, CancellationToken token = default)
        {
            EtagCacheEntity? cac = await AddInternalUrlAsync(url, mihonProviderId, token).ConfigureAwait(false);
            return cac?.Url;
        }
     
        private async Task<EtagCacheEntity?> AddInternalUrlAsync(string url, string? mihonProviderId, CancellationToken token = default)
        {
            try
            {
                if (string.IsNullOrEmpty(url))
                {
                    _logger.LogWarning("Url is null or empty.");
                    return null;
                }
                IImageProvider? provider = GetProviderForUrl(url);
                if (provider == null)
                    return null;
                string key = Guid.NewGuid().ToString("N");
                var existingEntry = await _db.ETagCache.FirstOrDefaultAsync(e => e.Url == url, token).ConfigureAwait(false);
                if (existingEntry != null)
                    return existingEntry;
                var newCacheEntry = new Models.Database.EtagCacheEntity
                {
                    Key = key,
                    Url = url,
                    MihonProviderId = mihonProviderId,
                    // Due now: the image is fetched on first view. A future time
                    // here reads as "a recent fetch failed" to the cooldown in
                    // UrlImageProvider.ObtainStreamAsync, which then skipped every
                    // new cover for AgeInDays; long enough for a signed,
                    // expiring cover link (Philia) to die before its first fetch.
                    NextUpdateUTC = DateTime.UtcNow
                };
                await _db.ETagCache.AddAsync(newCacheEntry, token).ConfigureAwait(false);
                await _db.SaveChangesAsync(token).ConfigureAwait(false);
                return newCacheEntry;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error adding cache entry for {url}: {ex.Message}");
                return null;
            }
        }
        IImageProvider? GetProviderForUrl(string url)
        {
            foreach(IImageProvider p in _imageProviders)
            {
                if (p.CanProcess(url))
                {
                    return p;
                }
            }
            return null;
        }

        /// <summary>
        /// Drops image keys minted over 30 days ago whose image was never fetched. Every
        /// browse row mints one, so the table grew without bound (~440k of ~455k rows
        /// never fetched). A pruned url just gets a fresh key the next time it is shown.
        /// Batched so the SQLite write lock is never held for long.
        /// </summary>
        public async Task<int> PruneNeverFetchedAsync(CancellationToken token = default)
        {
            DateTime cutoff = DateTime.UtcNow.AddDays(-30);
            int total = 0;
            while (true)
            {
                List<string> keys = await _db.ETagCache.AsNoTracking()
                    .Where(e => (e.Extension == null || e.Extension == "") && e.NextUpdateUTC < cutoff)
                    .Select(e => e.Key).Take(2000).ToListAsync(token).ConfigureAwait(false);
                if (keys.Count == 0)
                    break;
                total += await _db.ETagCache.Where(e => keys.Contains(e.Key)).ExecuteDeleteAsync(token).ConfigureAwait(false);
                await Task.Delay(200, token).ConfigureAwait(false);
            }
            if (total > 0)
            {
                _urlCache.Clear(); // it may hold urls whose key was just deleted
                _logger.LogInformation("Pruned {Count} image keys that were never fetched", total);
            }
            return total;
        }

        /// <summary>True when this url's image is already in the file cache.</summary>
        public async Task<bool> IsCachedAsync(string url, CancellationToken token = default)
        {
            EtagCacheEntity? e = await _db.ETagCache.AsNoTracking().FirstOrDefaultAsync(c => c.Url == url, token).ConfigureAwait(false);
            return e != null && !string.IsNullOrEmpty(e.Extension);
        }

        public TimeSpan GetCacheDuration()
        {
            return TimeSpan.FromDays(_options.AgeInDays > 0 ? _options.AgeInDays : 1);
        }
       
        public async Task<Stream?> GetStreamAsync(EtagCacheEntity entry, CancellationToken token = default)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Url))
                return null;
            IImageProvider? img = GetProviderForUrl(entry.Url);
            if (img == null)
                return null;
            return await img.ObtainStreamAsync(entry, token).ConfigureAwait(false);
        }
        public async Task<(HttpStatusCode StatusCode, string? etag, string? mimetype, Stream? stream)> ProcessKeyAsync(string key, string etag, CancellationToken token = default)
        {
            if (string.IsNullOrEmpty(key))
                return (HttpStatusCode.BadRequest, null, null, null);
            var cacheEntry = await _db.ETagCache.FirstOrDefaultAsync(e => e.Key == key, token).ConfigureAwait(false);
            if (cacheEntry == null)
                return (HttpStatusCode.NotFound, null, null, null);
            if (cacheEntry != null && !string.IsNullOrEmpty(etag) && etag.Equals(cacheEntry.Etag, StringComparison.OrdinalIgnoreCase))
                return (HttpStatusCode.NotModified, null, null, null);
            IImageProvider? img = GetProviderForUrl(cacheEntry!.Url);
            if (img==null)
                return (HttpStatusCode.NotFound, null, null, null);
            Stream? s = await img.ObtainStreamAsync(cacheEntry!, token).ConfigureAwait(false);
            if (s==null)
                return (HttpStatusCode.NotFound, null, null, null);
            // The type served is ALWAYS sniffed from the bytes, never the stored
            // ContentType: rows cached before 2026-11-15 kept the upstream type for
            // anything that wasn't an image (text/html served from our origin =
            // stored XSS). Not a known raster image (SVG included) = not served.
            (string? contentType, _) = s.GetImageMimeTypeAndExtension();
            if (string.IsNullOrEmpty(contentType))
            {
                s.Dispose();
                return (HttpStatusCode.NotFound, null, null, null);
            }
            s.Position = 0;
            return (HttpStatusCode.OK, cacheEntry!.Etag, contentType, s);
        }
    }
}
