using Mihon.ExtensionsBridge.Core.Utilities;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>Review finding 27: an extension APK must be signed by its repo's key.</summary>
public class ApkSignatureTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "tachiyomi-en.mangapill-v1.6.1.apk");

    [Fact]
    public void ReadsTheSigningCertificateOfARealExtension()
    {
        string? fp = ApkSignature.SigningCertSha256(Fixture);
        // keiyoushi's repo.json signingKeyFingerprint
        Assert.Equal("9add655a78e96c4ec7a53ef89dccb557cb5d767489fac5e785d671a5a75d4da2", fp);
    }

    [Fact]
    public void ATamperedApkHasNoValidSigner()
    {
        byte[] apk = File.ReadAllBytes(Fixture);
        apk[100] ^= 0xff; // inside the first zip entry
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, apk);
            Assert.Null(ApkSignature.SigningCertSha256(path));
        }
        finally { File.Delete(path); }
    }
}
