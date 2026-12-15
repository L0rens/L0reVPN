using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoreVpn.App;

/// <summary>
/// Addresses of the API server that the clients may connect to directly, bypassing DNS.
/// A stale or broken DNS record must never take the whole service down: the app probes the
/// hostname from DNS and every known address in parallel and keeps the first that answers.
/// TLS is always checked against the API hostname, so an address only decides where the
/// connection goes, never whom the app trusts.
///
/// Known addresses come from the build (deploy/api-endpoints.txt) and from a signed list
/// (api-endpoints.json, same key as the update manifests) that the app refreshes from the API
/// mirror and from GitHub, so a new server address reaches installed clients without a new build.
/// </summary>
internal static class ApiEndpoints
{
    public const string FileName = "api-endpoints.json";
    public const int MaxAddresses = 8;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly char[] Separators = [',', ';', '|', ' ', '\n', '\r', '\t'];
    private static readonly object Gate = new();
    private static (long Serial, IPAddress[] Addresses)? cached;
    private static bool loaded;

    internal sealed record Signed(string? Payload, string? Signature);

    internal sealed record List(
        [property: JsonPropertyName("host")] string? Host,
        [property: JsonPropertyName("serial")] long Serial,
        [property: JsonPropertyName("addresses")] string[]? Addresses);

    private static string CachePath => Path.Combine(Settings.Data, FileName);

    /// <summary>Addresses baked into this build (VpnApiAddresses).</summary>
    public static IPAddress[] Built => Parse(Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "L0reVpn.ApiAddresses")?.Value);

    /// <summary>Every known address: the newest signed list first, then the built-in ones.</summary>
    public static IPAddress[] All()
    {
        var signed = Cached()?.Addresses ?? [];
        return signed.Concat(Built).Distinct().Take(MaxAddresses * 2).ToArray();
    }

    /// <summary>Splits "1.2.3.4, 2001:db8::1" (also ; | or spaces). Invalid and private entries are skipped.</summary>
    public static IPAddress[] Parse(string? value) => (value ?? "")
        .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
        .Select(item => IPAddress.TryParse(item, out var address) ? address : null)
        .OfType<IPAddress>().Where(Public).Distinct().Take(MaxAddresses).ToArray();

    internal static bool Public(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224 || b[0] == 169 && b[1] == 254 ||
                     b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] is >= 64 and <= 127);
        }
        return address.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(address) &&
               !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6Multicast &&
               !address.IsIPv4MappedToIPv6 && (address.GetAddressBytes()[0] & 0xFE) != 0xFC;
    }

    /// <summary>Checks a signed list. Returns null when it is valid but for another API host.</summary>
    internal static (long Serial, IPAddress[] Addresses)? Verify(ReadOnlySpan<byte> document, string host, byte[] publicKey)
    {
        var signed = JsonSerializer.Deserialize<Signed>(document, Json);
        if (signed?.Payload is null || signed.Signature is null) throw new InvalidDataException("endpoints_unsigned");
        var payload = Convert.FromBase64String(signed.Payload);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out _);
        if (!key.VerifyData(payload, Convert.FromBase64String(signed.Signature), HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence))
            throw new InvalidDataException("endpoints_signature");
        var list = JsonSerializer.Deserialize<List>(payload, Json);
        if (list?.Host is null || list.Serial <= 0 || list.Addresses is not { Length: > 0 and <= MaxAddresses })
            throw new InvalidDataException("endpoints_invalid");
        if (!list.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) return null;
        var addresses = Parse(string.Join(',', list.Addresses));
        if (addresses.Length == 0) throw new InvalidDataException("endpoints_invalid");
        return (list.Serial, addresses);
    }

    private static string ApiHost =>
        LoreVpn.Core.VpnApi.ParseOrigin(Settings.Origin)?.IdnHost ?? "";

    private static (long Serial, IPAddress[] Addresses)? Cached()
    {
        lock (Gate)
        {
            if (loaded) return cached;
            loaded = true;
            try
            {
                if (WindowsUpdater.Enabled && File.Exists(CachePath) && ApiHost.Length > 0)
                    cached = Verify(File.ReadAllBytes(CachePath), ApiHost, WindowsUpdater.PublicKeyBytes);
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException or FormatException or CryptographicException) { cached = null; }
            return cached;
        }
    }

    /// <summary>Stores a newer signed list. Returns true when the known addresses changed.</summary>
    internal static bool Accept(byte[] document)
    {
        if (!WindowsUpdater.Enabled || ApiHost.Length == 0) return false;
        if (Verify(document, ApiHost, WindowsUpdater.PublicKeyBytes) is not { } list) return false;
        lock (Gate)
        {
            var current = Cached();
            if (current is { } known && known.Serial >= list.Serial) return false;
            Directory.CreateDirectory(Settings.Data);
            var temporary = CachePath + ".tmp";
            File.WriteAllBytes(temporary, document);
            File.Move(temporary, CachePath, true);
            cached = list;
            return true;
        }
    }

    private const string GitHub = "https://github.com/L0rens/L0reVPN/releases/download/api-endpoints/";
    private static readonly SemaphoreSlim Refreshing = new(1, 1);

    /// <summary>Fetches the newest signed list from the API mirror, then from GitHub. Never throws.</summary>
    public static async Task RefreshAsync(CancellationToken ct)
    {
        if (!WindowsUpdater.Enabled || ApiHost.Length == 0 || !await Refreshing.WaitAsync(0, ct)) return;
        try
        {
            var feed = new UpdateFeed("endpoints", new Uri(GitHub));
            foreach (var source in feed.SourceClients)
            {
                try
                {
                    var document = await WindowsUpdater.FetchAsync(source.Client, FileName, 16 * 1024, ct, true, source.Base)
                        .ConfigureAwait(false);
                    Accept(document);
                }
                catch (Exception problem) when (!ct.IsCancellationRequested && problem is HttpRequestException or IOException
                    or OperationCanceledException or InvalidDataException or JsonException or FormatException
                    or CryptographicException or UnauthorizedAccessException) { }
            }
        }
        finally { Refreshing.Release(); }
    }

    /// <summary>For tests: forget the cached list.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            cached = null;
            loaded = false;
        }
    }
}
