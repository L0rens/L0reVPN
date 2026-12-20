using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace LoreVpn.Core;

/// <summary>
/// User-chosen exclusions from the tunnel: sites (domains) and IP addresses or networks that go directly,
/// past the VPN. Domains are resolved by the app right before the tunnel starts; the privileged broker
/// only ever receives canonical IP prefixes.
/// </summary>
public static class SplitTunnel
{
    public const int MaxEntries = 64;
    public const int MaxPrefixes = 512;
    private static readonly Regex Host = new(
        @"\A(?=.{4,253}\z)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z][a-z0-9-]{0,61}[a-z0-9]\z", RegexOptions.CultureInvariant);

    /// <summary>Turns user input ("https://www.Site.ru/page", "10.0.0.0/8", "1.2.3.4") into a stored entry.</summary>
    public static string? Normalize(string? raw)
    {
        var value = (raw ?? "").Trim().ToLowerInvariant();
        if (value.Length is 0 or > 300) return null;
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) value = value[(scheme + 3)..];
        if (value.StartsWith("*.", StringComparison.Ordinal)) value = value[2..];
        if (TryPrefix(value, out var network, out var length)) return Format(network, length);
        if (IPAddress.TryParse(value.Trim('[', ']'), out var single) && Usable(single))
            return single.ToString();
        var end = value.IndexOfAny(['/', '?', '#', ':']);
        if (end >= 0) value = value[..end];
        value = value.TrimEnd('.');
        try { value = new IdnMapping().GetAscii(value); }
        catch (ArgumentException) { return null; }
        return Host.IsMatch(value) ? value : null;
    }

    public static bool IsDomain(string entry) => !entry.Contains('/') && !IPAddress.TryParse(entry, out _);

    /// <summary>Resolves stored entries to canonical prefixes for the broker. Unresolvable domains are skipped.</summary>
    public static async Task<string[]> ResolveAsync(IEnumerable<string> entries, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        resolve ??= Dns.GetHostAddressesAsync;
        var prefixes = new List<string>();
        var lookups = new List<Task<IPAddress[]>>();
        foreach (var entry in entries.Select(Normalize).OfType<string>().Distinct().Take(MaxEntries))
        {
            if (!IsDomain(entry))
            {
                prefixes.Add(entry.Contains('/') ? entry : Format(IPAddress.Parse(entry), IPAddress.Parse(entry).AddressFamily == AddressFamily.InterNetwork ? 32 : 128));
                continue;
            }
            lookups.Add(LookupAsync(entry, resolve, ct));
            if (!entry.StartsWith("www.", StringComparison.Ordinal)) lookups.Add(LookupAsync("www." + entry, resolve, ct));
        }
        foreach (var addresses in await Task.WhenAll(lookups))
            prefixes.AddRange(addresses.Where(Usable).Select(address =>
                Format(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)));
        return prefixes.Distinct().Take(MaxPrefixes).ToArray();
    }

    private static async Task<IPAddress[]> LookupAsync(string host, Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try { return await resolve(host, timeout.Token); }
        catch (Exception problem) when (problem is SocketException or OperationCanceledException or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            return [];
        }
    }

    /// <summary>Strict validation in the privileged broker: only canonical, bounded prefixes pass.</summary>
    public static IReadOnlyList<(IPAddress Network, int Length)> Validate(IReadOnlyCollection<string>? prefixes)
    {
        if (prefixes is null || prefixes.Count == 0) return [];
        if (prefixes.Count > MaxPrefixes) throw new FormatException("invalid_exclusions");
        var result = new List<(IPAddress, int)>(prefixes.Count);
        foreach (var value in prefixes)
        {
            if (value is null || !TryPrefix(value, out var network, out var length) || Format(network, length) != value)
                throw new FormatException("invalid_exclusions");
            result.Add((network, length));
        }
        return result;
    }

    /// <summary>
    /// AllowedIPs covering everything except the given prefixes (and the server, when known),
    /// as the smallest list of prefixes.
    /// </summary>
    /// <param name="split">Traffic must be able to leave outside the tunnel (excluded sites or programs).
    /// The AmneziaWG/WireGuard service turns on its kill-switch firewall, which blocks everything outside
    /// the tunnel, as soon as AllowedIPs holds 0.0.0.0/0 or ::/0, so a whole family is split in two halves.</param>
    public static string AllowedIps(IPAddress? server, IEnumerable<(IPAddress Network, int Length)> excluded, bool split = false)
    {
        var v4 = new List<(UInt128, int)>();
        var v6 = new List<(UInt128, int)>();
        if (server is { AddressFamily: AddressFamily.InterNetwork }) v4.Add((Bits(server), 32));
        foreach (var (network, length) in excluded)
            (network.AddressFamily == AddressFamily.InterNetwork ? v4 : v6).Add((Bits(network), length));
        var output = new List<string>();
        Cover(0, 0, 32, v4, output, split);
        Cover(0, 0, 128, v6, output, split);
        return string.Join(", ", output);
    }

    /// <summary>
    /// Whether a route outside the tunnel for this prefix would actually win: no piece of the tunnel's
    /// AllowedIPs inside it is as long or longer (an equally long tunnel route would win on its metric).
    /// </summary>
    public static bool RoutableOutside(string allowedIps, IPAddress network, int length)
    {
        var width = network.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var bits = Mask(Bits(network), length, width);
        foreach (var piece in allowedIps.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryAnyPrefix(piece, out var net, out var len)) continue;
            if (net.AddressFamily != network.AddressFamily || len < length) continue;
            if (Mask(Bits(net), length, width) == bits) return false;
        }
        return true;
    }

    private static bool TryAnyPrefix(string value, out IPAddress network, out int length)
    {
        network = IPAddress.None;
        length = 0;
        var slash = value.IndexOf('/');
        return slash > 0 && IPAddress.TryParse(value[..slash], out network!) &&
               int.TryParse(value[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out length);
    }

    private static void Cover(UInt128 network, int length, int width, List<(UInt128 Net, int Len)> excluded, List<string> output,
        bool split)
    {
        var overlaps = length == 0 && split;
        foreach (var (net, len) in excluded)
        {
            var common = Math.Min(length, len);
            if (Mask(network, common, width) != Mask(net, common, width)) continue;
            if (len <= length) return;
            overlaps = true;
        }
        if (!overlaps)
        {
            output.Add(Format(network, length, width));
            return;
        }
        Cover(network, length + 1, width, excluded, output, split);
        Cover(network | (UInt128.One << (width - length - 1)), length + 1, width, excluded, output, split);
    }

    private static UInt128 Mask(UInt128 value, int length, int width) =>
        length == 0 ? 0 : value & ((UInt128.MaxValue << (128 - length)) >> (128 - width));

    private static UInt128 Bits(IPAddress address)
    {
        UInt128 value = 0;
        foreach (var part in address.GetAddressBytes()) value = (value << 8) | part;
        return value;
    }

    private static string Format(UInt128 value, int length, int width)
    {
        var bytes = new byte[width / 8];
        for (var index = bytes.Length - 1; index >= 0; index--, value >>= 8) bytes[index] = (byte)value;
        return $"{new IPAddress(bytes)}/{length}";
    }

    private static string Format(IPAddress network, int length) =>
        Format(Mask(Bits(network), length, network.AddressFamily == AddressFamily.InterNetwork ? 32 : 128), length,
            network.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);

    private static bool TryPrefix(string value, out IPAddress network, out int length)
    {
        network = IPAddress.None;
        length = 0;
        var slash = value.IndexOf('/');
        if (slash <= 0 || !IPAddress.TryParse(value[..slash], out var address) || !Usable(address) ||
            !int.TryParse(value[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out length))
            return false;
        var v4 = address.AddressFamily == AddressFamily.InterNetwork;
        // Never let one entry swallow most of the internet.
        if (v4 ? length is < 8 or > 32 : length is < 16 or > 128) return false;
        network = address;
        return true;
    }

    private static bool Usable(IPAddress address) =>
        address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 &&
        !address.IsIPv4MappedToIPv6 && !IPAddress.IsLoopback(address) &&
        (address.AddressFamily == AddressFamily.InterNetwork || address.ScopeId == 0) &&
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any);
}
