using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RenzoBackend.Data;
using RenzoBackend.Models;
using RenzoBackend.Models.Database;
using RenzoBackend.Services.Opds;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>Review finding 102: list feeds load sources without chapter lists.</summary>
public class OpdsLibraryQueryTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly DbContextOptions<AppDbContext> _options;

    public OpdsLibraryQueryTests()
    {
        _conn.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_conn).Options;
        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public async Task Library_query_keeps_own_series_and_source_fields_but_no_chapters()
    {
        Guid me = Guid.NewGuid(), other = Guid.NewGuid();
        using (var db = new AppDbContext(_options))
        {
            foreach (var (owner, title) in new[] { (me, "Mine"), (other, "Theirs") })
            {
                var s = new SeriesEntity { Id = Guid.NewGuid(), Title = title, StoragePath = title, OwnerId = owner };
                db.Series.Add(s);
                db.SeriesProviders.Add(new SeriesProviderEntity
                {
                    Id = Guid.NewGuid(), SeriesId = s.Id, Provider = "SiteA", Title = title, Genre = ["Romance"],
                    Chapters = [new Chapter { Number = 1, Filename = "c1.cbz" }],
                });
            }
            await db.SaveChangesAsync();
        }

        using var read = new AppDbContext(_options);
        List<SeriesEntity> list = await OpdsFeedService.LibraryWithoutChaptersAsync(read, me, default);

        SeriesEntity only = Assert.Single(list);
        Assert.Equal("Mine", only.Title);
        SeriesProviderEntity src = Assert.Single(only.Sources);
        Assert.Equal("SiteA", src.Provider);
        Assert.Equal(["Romance"], src.Genre);
        Assert.Empty(src.Chapters);
    }

    [Fact]
    public async Task Browse_keyword_query_matches_by_title_index_and_filters_by_source()
    {
        using (var db = new AppDbContext(_options))
        {
            int n = 0;
            foreach (var (title, src) in new[] { ("Solo Leveling", "a"), ("The Solo Mage", "b"), ("Other", "a"), ("SOLO caps", "a") })
                db.LatestSeries.Add(new LatestSerieEntity { MihonId = $"m{n}", MihonProviderId = src, Title = title, FetchDate = DateTime.UtcNow.AddMinutes(n++) });
            await db.SaveChangesAsync();
        }
        using var read = new AppDbContext(_options);
        var all = await RenzoBackend.Services.Series.SeriesQueryService.KeywordCatalogQuery(read, "solo", null).Select(a => a.Title).ToListAsync();
        Assert.Equal(["SOLO caps", "The Solo Mage", "Solo Leveling"], all); // freshest first, LIKE is case-insensitive
        var onA = await RenzoBackend.Services.Series.SeriesQueryService.KeywordCatalogQuery(read, "solo", "a").CountAsync();
        Assert.Equal(2, onA);
    }

    [Fact]
    public async Task Prune_drops_only_old_never_fetched_image_keys()
    {
        using (var db = new AppDbContext(_options))
        {
            DateTime old = DateTime.UtcNow.AddDays(-40), recent = DateTime.UtcNow.AddDays(-1);
            db.ETagCache.AddRange(
                new EtagCacheEntity { Key = "oldUnfetched", Url = "u1", NextUpdateUTC = old },
                new EtagCacheEntity { Key = "oldFetched", Url = "u2", Extension = ".jpg", NextUpdateUTC = old },
                new EtagCacheEntity { Key = "newUnfetched", Url = "u3", NextUpdateUTC = recent });
            await db.SaveChangesAsync();
        }
        using (var db = new AppDbContext(_options))
        {
            var svc = new RenzoBackend.Services.Images.ThumbCacheService(
                Microsoft.Extensions.Options.Options.Create(new CacheOptions()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<RenzoBackend.Services.Images.ThumbCacheService>.Instance,
                db, null!, null!, null!, []);
            Assert.Equal(1, await svc.PruneNeverFetchedAsync());
        }
        using var read = new AppDbContext(_options);
        Assert.Equal(["newUnfetched", "oldFetched"], await read.ETagCache.Select(e => e.Key).OrderBy(k => k).ToListAsync());
    }

    [Fact]
    public async Task Browse_status_filter_translates_over_raw_sql()
    {
        using (var db = new AppDbContext(_options))
        {
            int n = 0;
            foreach (var st in new[] { RenzoBackend.Models.Enums.SeriesStatus.ONGOING, RenzoBackend.Models.Enums.SeriesStatus.CANCELLED, RenzoBackend.Models.Enums.SeriesStatus.COMPLETED })
                db.LatestSeries.Add(new LatestSerieEntity { MihonId = $"s{n}", MihonProviderId = "a", Title = $"Solo {st}", Status = st, FetchDate = DateTime.UtcNow.AddMinutes(n++) });
            await db.SaveChangesAsync();
        }
        using var read = new AppDbContext(_options);
        // Same shape as SeriesQueryService.GetLatestAsync: a Where over a FromSql query.
        List<RenzoBackend.Models.Enums.SeriesStatus> hidden = [RenzoBackend.Models.Enums.SeriesStatus.CANCELLED, RenzoBackend.Models.Enums.SeriesStatus.COMPLETED];
        var left = await RenzoBackend.Services.Series.SeriesQueryService.KeywordCatalogQuery(read, "solo", null)
            .Where(a => !hidden.Contains(a.Status)).Select(a => a.Status).ToListAsync();
        Assert.Equal([RenzoBackend.Models.Enums.SeriesStatus.ONGOING], left);
    }

    [Fact]
    public void Feed_text_drops_xml_illegal_control_characters()
    {
        Assert.Equal("A&amp;B\tC 😀", OpdsFeedService.EscapeXml("A&\u0001B\tC\u000B 😀"));
    }
}
