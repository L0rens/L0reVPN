using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LoreVpn.App;

internal sealed class WindowsUpdater
{
    private static readonly Uri Source = new("https://lorevpn-windows-download.team-lorewor-4684.chatgpt.site/setup/");
    private const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEvhsln4frgeeNVlQET9EhFMQjBwtZSt6YaGyx1d2itjLsal8KVc3v4sHTXQ1CspzPlo7LtphO7xUr4Fqu4jZwFg==";
    private const int ManifestLimit = 16 * 1024;
    private const long InstallerLimit = 192L * 1024 * 1024;
    private static readonly Regex PartName = new(@"\A[a-z0-9][a-z0-9-]{0,80}\.bin\z", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
    });

    internal sealed record Release(string Version, long Size, string Sha256, string[] Parts);
    private sealed record SignedRelease(string Payload, string Signature);

    public async Task<Release?> CheckAsync(CancellationToken ct)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestTimeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await Http.GetAsync(new Uri(Source, "windows-update.json"),
            HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(requestTimeout.Token).ConfigureAwait(false);
        var buffer = new byte[ManifestLimit + 1];
        var size = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, requestTimeout.Token)
            .ConfigureAwait(false);
        if (size > ManifestLimit) throw new InvalidDataException("Update manifest exceeds its size limit.");
        var current = Assembly.GetExecutingAssembly().GetName().Version!;
        return VerifyRelease(buffer.AsSpan(0, size), current, Convert.FromBase64String(PublicKey));
    }

    internal static Release? VerifyRelease(ReadOnlySpan<byte> manifest, Version current, byte[] publicKey)
    {
        var signed = JsonSerializer.Deserialize<SignedRelease>(manifest, Json);
        if (signed?.Payload is null || signed.Signature is null)
            throw new InvalidDataException("Update signature is missing.");

        var payload = Convert.FromBase64String(signed.Payload);
        using var signature = ECDsa.Create();
        signature.ImportSubjectPublicKeyInfo(publicKey, out _);
        if (!signature.VerifyData(payload, Convert.FromBase64String(signed.Signature), HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence))
            throw new InvalidDataException("Update signature is invalid.");

        var release = JsonSerializer.Deserialize<Release>(payload, Json);
        if (release is null || !Version.TryParse(release.Version, out var version) || version.Build < 0 ||
            release.Size is <= 0 or > InstallerLimit || release.Sha256?.Length != 64 ||
            !release.Sha256.All(Uri.IsHexDigit) || release.Parts is not { Length: > 0 and <= 16 } ||
            release.Parts.Any(part => part is null || !PartName.IsMatch(part)) ||
            release.Parts.Distinct(StringComparer.Ordinal).Count() != release.Parts.Length)
            throw new InvalidDataException("Update metadata is invalid.");

        var normalized = new Version(version.Major, version.Minor, version.Build, Math.Max(0, version.Revision));
        return normalized > current ? release : null;
    }

    public async Task DownloadAndLaunchAsync(Release release, IProgress<int> progress, CancellationToken ct)
    {
        var directory = Path.Combine(Settings.Data, "update");
        Directory.CreateDirectory(directory);
        var installer = Path.Combine(directory, "L0reVPN-Setup-x64.exe");
        File.Delete(installer);
        var created = false;
        var launched = false;
        try
        {
            await using var output = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous);
            created = true;
            var buffer = new byte[64 * 1024];
            long downloaded = 0;
            var lastProgress = 0;
            foreach (var part in release.Parts)
            {
                using var receiveTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                receiveTimeout.CancelAfter(TimeSpan.FromMinutes(2));
                var token = receiveTimeout.Token;
                using var response = await Http.GetAsync(new Uri(Source, part), HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    downloaded += count;
                    if (downloaded > release.Size) throw new InvalidDataException("Update is larger than advertised.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    var percent = (int)(100 * downloaded / release.Size);
                    if (percent > lastProgress) progress.Report(lastProgress = percent);
                }
            }
            await output.DisposeAsync().ConfigureAwait(false);
            await using var executable = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous);
            if (executable.Length != release.Size || !CryptographicOperations.FixedTimeEquals(
                await SHA256.HashDataAsync(executable, ct).ConfigureAwait(false), Convert.FromHexString(release.Sha256)))
                throw new InvalidDataException("Downloaded installer does not match the signed release.");
            ct.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(installer) { UseShellExecute = false };
            start.ArgumentList.Add("--update");
            using var process = Process.Start(start)
                ?? throw new Win32Exception("The update installer did not start.");
            launched = true;
        }
        finally
        {
            if (created && !launched) File.Delete(installer);
        }
    }
}
