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
    // Updates come from the newest GitHub release; CI uploads windows-update.json and the installer parts there.
    private const string DefaultSource = "https://github.com/L0rens/L0reVPN/releases/latest/download/";
    private static readonly Uri Source = new(BuildSetting("L0reVpn.UpdateUrl") is { Length: > 0 } url
        ? url.TrimEnd('/') + "/" : DefaultSource);
    private static readonly string PublicKey = BuildSetting("L0reVpn.UpdatePublicKey");
    private const int ManifestLimit = 16 * 1024;
    private const long InstallerLimit = 192L * 1024 * 1024;
    private static readonly Regex PartName = new(@"\A[a-z0-9][a-z0-9-]{0,80}\.bin\z", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly HttpClient Http = new(new HttpClientHandler
    {
        // GitHub answers release downloads with a redirect to its file storage. The content is still
        // verified: the manifest by its ECDSA signature, the installer by the signed SHA-256.
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        AutomaticDecompression = DecompressionMethods.None,
    });

    internal sealed record Release(string Version, long Size, string Sha256, string[] Parts);
    private sealed record SignedRelease(string Payload, string Signature);

    internal static async Task<byte[]> FetchAsync(HttpClient client, string part, int limit,
        CancellationToken ct, bool manifest = false, Uri? source = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(manifest ? 8 : 120));
            try
            {
                using var response = await client.GetAsync(new Uri(source ?? Source, part),
                    HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var expected = response.Content.Headers.ContentLength;
                if (expected > limit) throw new InvalidDataException("Update exceeds size limit.");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var block = new byte[65536];
                int count;
                while ((count = await stream.ReadAsync(block, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + count > limit) throw new InvalidDataException("Update exceeds size limit.");
                    buffer.Write(block, 0, count);
                }
                if (buffer.Length == 0 || expected.HasValue && expected != buffer.Length)
                    throw new EndOfStreamException();
                return buffer.ToArray();
            }
            catch (Exception ex) when (attempt < 2 && !ct.IsCancellationRequested &&
                (ex is IOException or OperationCanceledException ||
                 ex is HttpRequestException http && (http.StatusCode is null or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests || (int)http.StatusCode.Value >= 500)))
            {
                await Task.Delay(500 << attempt, ct).ConfigureAwait(false);
            }
        }
    }

    private static string BuildSetting(string key) =>
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value?.Trim() ?? "";

    /// <summary>Builds without an update key (local builds) never update themselves.</summary>
    public static bool Enabled => PublicKey.Length > 0;
    internal static byte[] PublicKeyBytes => Convert.FromBase64String(PublicKey);
    internal static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version!;
    internal static string BuildValue(string key) => BuildSetting(key);

    private readonly UpdateFeed feed = new("windows", Source);

    public async Task<Release?> CheckAsync(CancellationToken ct)
    {
        if (!Enabled) return null;
        var current = Assembly.GetExecutingAssembly().GetName().Version!;
        return await feed.CheckAsync("windows-update.json",
            manifest => VerifyRelease(manifest, current, Convert.FromBase64String(PublicKey)), ct).ConfigureAwait(false);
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
            long downloaded = 0;
            foreach (var part in release.Parts)
            {
                var chunk = await feed.PartAsync(part, (int)(release.Size - downloaded), ct).ConfigureAwait(false);
                await output.WriteAsync(chunk, ct).ConfigureAwait(false);
                downloaded += chunk.Length;
                progress.Report((int)(100 * downloaded / release.Size));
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

/// <summary>
/// Where updates come from: first the mirror on our own API server (reachable in Russia directly or through
/// the relay), then GitHub, which is blocked there. Whatever the source, the client accepts only a manifest
/// with a valid signature and parts that match its SHA-256.
/// </summary>
internal sealed class UpdateFeed
{
    private static readonly Lazy<HttpClient?> MirrorClient = new(() =>
    {
        var origin = !string.IsNullOrWhiteSpace(Settings.ConfiguredOrigin) ? Settings.ConfiguredOrigin : Settings.Origin;
        if (LoreVpn.Core.VpnApi.ParseOrigin(origin) is null) return null;
        var client = ApiTransport.CreateClient(origin, Settings.ConfiguredRelayIp);
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    });
    private readonly List<(Uri Base, HttpClient Client)> sources = [];

    public UpdateFeed(string channel, Uri github)
    {
        var origin = !string.IsNullOrWhiteSpace(Settings.ConfiguredOrigin) ? Settings.ConfiguredOrigin : Settings.Origin;
        if (LoreVpn.Core.VpnApi.ParseOrigin(origin) is { } api && MirrorClient.Value is { } mirror)
            sources.Add((new Uri(api, $"updates/{channel}/"), mirror));
        sources.Add((github, WindowsUpdater.Http));
    }

    internal UpdateFeed(params (Uri Base, HttpClient Client)[] sources) => this.sources.AddRange(sources);

    internal IReadOnlyList<Uri> Sources => sources.Select(source => source.Base).ToList();
    internal IReadOnlyList<(Uri Base, HttpClient Client)> SourceClients => sources.ToList();

    private static bool Recoverable(Exception problem, CancellationToken ct) => !ct.IsCancellationRequested &&
        problem is HttpRequestException or IOException or OperationCanceledException or InvalidDataException
            or JsonException or FormatException or CryptographicException;

    /// <summary>Takes the first source with a valid manifest and prefers it for the download.</summary>
    public async Task<T> CheckAsync<T>(string manifest, Func<byte[], T> verify, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var source in sources.ToList())
        {
            try
            {
                var data = await WindowsUpdater.FetchAsync(source.Client, manifest, 16 * 1024, ct, true, source.Base)
                    .ConfigureAwait(false);
                var result = verify(data);
                sources.Remove(source);
                sources.Insert(0, source);
                return result;
            }
            catch (Exception problem) when (Recoverable(problem, ct)) { last = problem; }
        }
        ct.ThrowIfCancellationRequested();
        throw last ?? new HttpRequestException("no_update_source");
    }

    /// <summary>Downloads one part, switching to the next source when the preferred one fails.</summary>
    public async Task<byte[]> PartAsync(string part, int limit, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var source in sources.ToList())
        {
            try { return await WindowsUpdater.FetchAsync(source.Client, part, limit, ct, false, source.Base).ConfigureAwait(false); }
            catch (Exception problem) when (Recoverable(problem, ct) && problem is not InvalidDataException) { last = problem; }
        }
        ct.ThrowIfCancellationRequested();
        throw last ?? new HttpRequestException("no_update_source");
    }
}

