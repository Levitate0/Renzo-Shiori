using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Mihon.ExtensionsBridge.Core.Utilities;

/// <summary>
/// Who signed an APK, from its APK Signature Scheme v2/v3 block: the SHA-256
/// of the signing certificate, as a repo's <c>signingKeyFingerprint</c> gives
/// it (review finding 27). The signature and the content digest are both
/// verified, so a certificate copied into someone else's APK does not pass.
/// Returns null for an APK without a v2/v3 signature or one that fails to verify.
/// </summary>
public static class ApkSignature
{
    private const uint V2Id = 0x7109871a, V3Id = 0xf05368c0;
    private const int Chunk = 1 << 20;

    public static string? SigningCertSha256(string apkPath)
    {
        try { return Read(File.ReadAllBytes(apkPath)); }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or CryptographicException or InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    private static string? Read(byte[] apk)
    {
        int eocd = FindEocd(apk);
        if (eocd < 0) return null;
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(apk.AsSpan(eocd + 16));
        if (cdOffset < 32 || cdOffset > eocd) return null;
        if (!apk.AsSpan((int)cdOffset - 16, 16).SequenceEqual("APK Sig Block 42"u8)) return null;
        long blockSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(apk.AsSpan((int)cdOffset - 24));
        long blockStart = cdOffset - blockSize - 8;
        if (blockStart < 0) return null;

        ReadOnlyMemory<byte>? v2 = null, v3 = null;
        int p = (int)blockStart + 8, end = (int)cdOffset - 24;
        while (p + 12 <= end)
        {
            long len = (long)BinaryPrimitives.ReadUInt64LittleEndian(apk.AsSpan(p));
            if (len < 4 || p + 8 + len > end) return null;
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(apk.AsSpan(p + 8));
            var value = new ReadOnlyMemory<byte>(apk, p + 12, (int)len - 4);
            if (id == V2Id) v2 = value; else if (id == V3Id) v3 = value;
            p += 8 + (int)len;
        }
        bool isV3 = v2 == null;
        var scheme = v2 ?? v3;
        if (scheme == null) return null;

        var signers = LengthPrefixed(scheme.Value.Span, out _);
        var signer = LengthPrefixed(signers, out _); // the first signer
        int at = 0;
        var signedData = Next(signer, ref at);
        if (isV3) at += 8; // minSdk, maxSdk
        var signatures = Next(signer, ref at);
        var publicKey = Next(signer, ref at);

        // Pick a signature we can check and verify it over the signed data.
        int sa = 0; uint alg = 0; byte[]? sig = null;
        while (sa < signatures.Length)
        {
            var s = Next(signatures, ref sa);
            uint a = BinaryPrimitives.ReadUInt32LittleEndian(s);
            int sp = 4;
            var bytes = Next(s, ref sp);
            if (Supported(a)) { alg = a; sig = bytes.ToArray(); break; }
        }
        if (sig == null || !Verify(alg, publicKey, signedData, sig)) return null;

        int sd = 0;
        var digests = Next(signedData, ref sd);
        var certs = Next(signedData, ref sd);
        byte[]? claimed = null;
        int dp = 0;
        while (dp < digests.Length)
        {
            var d = Next(digests, ref dp);
            int q = 4;
            if (BinaryPrimitives.ReadUInt32LittleEndian(d) == alg) { claimed = Next(d, ref q).ToArray(); break; }
        }
        if (claimed == null) return null;
        bool sha512 = alg is 0x0102 or 0x0104 or 0x0202;
        if (!ContentDigest(apk, (int)blockStart, (int)cdOffset, eocd, sha512).AsSpan().SequenceEqual(claimed)) return null;

        int cp = 0;
        byte[] cert = Next(certs, ref cp).ToArray();
        using var x = new X509Certificate2(cert);
        if (!x.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(publicKey)) return null;
        return Convert.ToHexString(SHA256.HashData(cert)).ToLowerInvariant();
    }

    private static bool Supported(uint a) => a is 0x0101 or 0x0102 or 0x0103 or 0x0104 or 0x0201 or 0x0202;

    private static bool Verify(uint alg, ReadOnlySpan<byte> spki, ReadOnlySpan<byte> data, byte[] sig)
    {
        var hash = alg is 0x0102 or 0x0104 or 0x0202 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256;
        if (alg is 0x0201 or 0x0202)
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(spki, out _);
            return ec.VerifyData(data, sig, hash, DSASignatureFormat.Rfc3279DerSequence);
        }
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(spki, out _);
        return rsa.VerifyData(data, sig, hash, alg is 0x0101 or 0x0102 ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
    }

    /// <summary>The v2 chunked digest of everything but the signing block.</summary>
    private static byte[] ContentDigest(byte[] apk, int blockStart, int cdOffset, int eocd, bool sha512)
    {
        byte[] eocdCopy = apk.AsSpan(eocd).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(eocdCopy.AsSpan(16), (uint)blockStart);
        var sections = new[] { new ReadOnlyMemory<byte>(apk, 0, blockStart), new ReadOnlyMemory<byte>(apk, cdOffset, eocd - cdOffset), new ReadOnlyMemory<byte>(eocdCopy) };
        var chunkDigests = new List<byte[]>();
        Span<byte> head = stackalloc byte[5];
        foreach (var s in sections)
            for (int o = 0; o < s.Length; o += Chunk)
            {
                var c = s.Span.Slice(o, Math.Min(Chunk, s.Length - o));
                head[0] = 0xa5;
                BinaryPrimitives.WriteUInt32LittleEndian(head[1..], (uint)c.Length);
                using var h = IncrementalHash.CreateHash(sha512 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256);
                h.AppendData(head); h.AppendData(c);
                chunkDigests.Add(h.GetHashAndReset());
            }
        using var top = IncrementalHash.CreateHash(sha512 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256);
        head[0] = 0x5a;
        BinaryPrimitives.WriteUInt32LittleEndian(head[1..], (uint)chunkDigests.Count);
        top.AppendData(head);
        foreach (var d in chunkDigests) top.AppendData(d);
        return top.GetHashAndReset();
    }

    private static int FindEocd(byte[] apk)
    {
        for (int i = apk.Length - 22; i >= Math.Max(0, apk.Length - 22 - 65535); i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(apk.AsSpan(i)) == 0x06054b50
                && BinaryPrimitives.ReadUInt16LittleEndian(apk.AsSpan(i + 20)) == apk.Length - i - 22)
                return i;
        return -1;
    }

    private static ReadOnlySpan<byte> LengthPrefixed(ReadOnlySpan<byte> s, out int used)
    {
        int len = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(s));
        used = 4 + len;
        return s.Slice(4, len);
    }

    private static ReadOnlySpan<byte> Next(ReadOnlySpan<byte> s, ref int at)
    {
        var r = LengthPrefixed(s[at..], out int used);
        at += used;
        return r;
    }
}
