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

    [Fact]
    public async Task FallsBackFromABlockedSourceAndPrefersTheWorkingOne()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var manifest = Sign("9.0.0", "windows-part-00.bin", key);
        var blocked = new Handler(_ => throw new HttpRequestException("blocked"));
        var mirror = new Handler(path => path.EndsWith(".json") ? manifest : [1, 2, 3]);
        using var blockedClient = new HttpClient(blocked);
        using var mirrorClient = new HttpClient(mirror);
        var feed = new UpdateFeed((new Uri("https://github.test/latest/"), blockedClient),
            (new Uri("https://api.test/api/updates/windows/"), mirrorClient));
        var release = await feed.CheckAsync("windows-update.json",
            data => WindowsUpdater.VerifyRelease(data, new Version(1, 0, 0, 0), key.ExportSubjectPublicKeyInfo()), default);
        Assert.Equal("9.0.0", release?.Version);
        Assert.Equal("https://api.test/api/updates/windows/", feed.Sources[0].ToString());
        Assert.Equal(new byte[] { 1, 2, 3 }, await feed.PartAsync("windows-part-00.bin", 100, default));
        Assert.Contains("/api/updates/windows/windows-part-00.bin", mirror.Paths);
        Assert.DoesNotContain(blocked.Paths, path => path.EndsWith(".bin"));

        // A source with a manifest that is not ours is skipped as well.
        using var forged = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var tampered = new Handler(_ => Sign("9.9.9", "windows-part-00.bin", forged));
        using var tamperedClient = new HttpClient(tampered);
        var second = new UpdateFeed((new Uri("https://evil.test/"), tamperedClient),
            (new Uri("https://api.test/api/updates/windows/"), mirrorClient));
        var checkedRelease = await second.CheckAsync("windows-update.json",
            data => WindowsUpdater.VerifyRelease(data, new Version(1, 0, 0, 0), key.ExportSubjectPublicKeyInfo()), default);
        Assert.Equal("9.0.0", checkedRelease?.Version);
    }

    private sealed class Handler(Func<string, byte[]> respond) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Paths) Paths.Add(path);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(respond(path)),
            });
        }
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
