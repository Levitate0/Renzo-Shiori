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
}
