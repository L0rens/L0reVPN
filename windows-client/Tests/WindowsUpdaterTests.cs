using System.Security.Cryptography;
using System.Text.Json;
using LoreVpn.App;
using Xunit;

namespace LoreVpn.Tests;

public sealed class WindowsUpdaterTests
{
    [Fact]
    public void OffersOnlyNewerSignedReleasesWithSafeParts()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var current = new Version(1, 1, 0, 0);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var older = Sign("1.0.9", "package-01.bin", key);
        var currentRelease = Sign("1.1.0", "package-01.bin", key);
        var newer = Sign("1.1.1", "package-01.bin", key);
        var invalidPart = Sign("1.1.1", "../setup.exe", key);

        Assert.Null(WindowsUpdater.VerifyRelease(older, current, publicKey));
        Assert.Null(WindowsUpdater.VerifyRelease(currentRelease, current, publicKey));
        Assert.Equal("1.1.1", WindowsUpdater.VerifyRelease(newer, current, publicKey)?.Version);
        Assert.Throws<InvalidDataException>(() => WindowsUpdater.VerifyRelease(invalidPart, current, publicKey));
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<InvalidDataException>(() =>
            WindowsUpdater.VerifyRelease(newer, current, otherKey.ExportSubjectPublicKeyInfo()));
    }

    private static byte[] Sign(string version, string part, ECDsa key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version, size = 123, sha256 = new string('a', 64), parts = new[] { part },
        });
        var signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return JsonSerializer.SerializeToUtf8Bytes(new { payload, signature });
    }
}
