using RenzoBackend.Utils;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>Two users' copies of one chapter: one file on disk, either copy deletable alone.</summary>
public class HardLinkTests
{
    [Fact]
    public void A_linked_copy_shares_the_file_and_survives_the_other_being_deleted()
    {
        if (!OperatingSystem.IsLinux()) return;
        string dir = Directory.CreateTempSubdirectory("rzlink").FullName;
        try
        {
            string a = Path.Combine(dir, "a.cbz"), b = Path.Combine(dir, "b.cbz");
            File.WriteAllText(a, "pages");
            File.WriteAllText(b, "old copy");   // replaced, not kept

            Assert.True(HardLink.Replace(a, b));
            Assert.Equal("pages", File.ReadAllText(b));
            Assert.Equal(2, Directory.GetFiles(dir).Length);   // no temp name left behind

            File.Delete(a);
            Assert.Equal("pages", File.ReadAllText(b));
            Assert.False(HardLink.Replace(a, Path.Combine(dir, "c.cbz")));   // nothing to link
        }
        finally { Directory.Delete(dir, true); }
    }
}
