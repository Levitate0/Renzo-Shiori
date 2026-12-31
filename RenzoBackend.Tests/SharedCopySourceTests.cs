using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RenzoBackend.Data;
using RenzoBackend.Models;
using RenzoBackend.Models.Database;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Downloads;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>
/// Shared downloads (1.6.36) link another user's archive of the same upload.
/// A regular user's rows are theirs to shape, so the owner's library never
/// takes a copy from them; users still take the owner's.
/// </summary>
public class SharedCopySourceTests : IDisposable
{
    private const string Ext = "eu.kanade.tachiyomi.extension.all.mangafire|1";
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly DbContextOptions<AppDbContext> _options;

    public SharedCopySourceTests()
    {
        _conn.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_conn).Options;
        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private Guid Seed(UserLevel level, string name)
    {
        using var db = new AppDbContext(_options);
        var user = new UserEntity { Id = Guid.NewGuid(), Username = name, Level = level, OpdsPath = Guid.NewGuid().ToString("N"), IsActive = true };
        var series = new SeriesEntity { Id = Guid.NewGuid(), Title = "Same", StoragePath = $"{name}/Same", OwnerId = user.Id };
        db.Users.Add(user);
        db.Series.Add(series);
        db.SeriesProviders.Add(new SeriesProviderEntity
        {
            Id = Guid.NewGuid(), SeriesId = series.Id, Title = "Same", Provider = "MangaFire", Language = "en",
            MihonProviderId = Ext,
            Chapters = [new Chapter { Number = 1, Url = "/c/1", Filename = "Same 1.cbz" }],
        });
        db.SaveChanges();
        return series.Id;
    }

    private async Task<List<string>> SourcesFor(Guid seriesId)
    {
        using var db = new AppDbContext(_options);
        Guid owner = db.Series.Single(s => s.Id == seriesId).OwnerId;
        var rows = await DownloadCommandService.SharedCopySourcesAsync(db, Ext, seriesId, owner, CancellationToken.None);
        return rows.Select(r => r.StoragePath).OrderBy(p => p).ToList();
    }

    [Fact]
    public async Task The_owner_never_takes_a_users_copy_but_users_take_the_owners()
    {
        Guid owner = Seed(UserLevel.Owner, "boss");
        Guid user = Seed(UserLevel.User, "guest");
        Guid other = Seed(UserLevel.User, "friend");

        Assert.Empty(await SourcesFor(owner));
        Assert.Equal(["boss/Same", "friend/Same"], await SourcesFor(user));
        Assert.Equal(["boss/Same", "guest/Same"], await SourcesFor(other));
    }

    [Fact]
    public async Task No_copy_comes_from_an_account_with_a_site_login_for_the_source()
    {
        Guid owner = Seed(UserLevel.Owner, "boss");
        Guid user = Seed(UserLevel.User, "guest");
        using (var db = new AppDbContext(_options))
        {
            Guid bossId = db.Series.Single(s => s.Id == owner).OwnerId;
            db.SiteCredentials.Add(new SiteCredentialEntity { Id = Guid.NewGuid(), UserId = bossId, Provider = "MangaFire", Username = "boss" });
            db.SaveChanges();
        }
        Assert.Empty(await SourcesFor(user));
    }
}
