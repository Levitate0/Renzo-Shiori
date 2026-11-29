using System.IO.Compression;
using System.Text;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Helpers;
using Xunit;

namespace RenzoBackend.Tests;

// Review findings 91 and 92 (2026-11-28).
public class ArchiveSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rz-archive-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Cbz(string name)
    {
        string p = Path.Combine(_dir, name);
        using (var z = ZipFile.Open(p, ZipArchiveMode.Create))
        {
            using var s = z.CreateEntry("001.jpg").Open();
            s.Write(new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 });
        }
        return p;
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_unreadable_not_a_non_archive()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return; // root reads anything
        string p = Cbz("ch1.cbz");
        File.SetUnixFileMode(p, UnixFileMode.None);
        try { Assert.Equal(ArchiveResult.Unreadable, ArchiveHelperService.CheckArchive(p)); }
        finally { File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public void A_text_file_is_still_not_an_archive()
    {
        string p = Path.Combine(_dir, "ch2.cbz");
        File.WriteAllText(p, "not a zip at all");
        Assert.Equal(ArchiveResult.NotAnArchive, ArchiveHelperService.CheckArchive(p));
    }

    [Fact]
    public void ComicInfo_rewrite_keeps_the_pages_and_leaves_no_temp_file()
    {
        string p = Cbz("ch3.cbz");
        ArchiveHelperService.UpdateOrAddArchiveFile(p, "ComicInfo.xml", new MemoryStream(Encoding.UTF8.GetBytes("<ComicInfo/>")));
        var names = ArchiveHelperService.GetArchiveFileNames(p);
        Assert.Contains("001.jpg", names);
        Assert.Contains("ComicInfo.xml", names);
        Assert.Single(Directory.GetFiles(_dir));
    }
}
