using System.Net;
using System.Net.Sockets;
using System.Reflection;

namespace LoreVpn.App;

/// <summary>
/// Addresses of the API server that the clients may connect to directly, bypassing DNS.
/// A stale or broken DNS record must never take the whole service down: the app probes the
/// hostname from DNS and every known address in parallel and keeps the first that answers.
/// TLS is always checked against the API hostname, so an address only decides where the
/// connection goes, never whom the app trusts.
///
/// Known addresses come from the build (deploy/api-endpoints.txt). A new server address reaches
/// clients with a new build; until then the VPN nodes relay the API (vpn-server/api-relay.sh).
/// </summary>
internal static class ApiEndpoints
{
    public const int MaxAddresses = 8;
    private static readonly char[] Separators = [',', ';', '|', ' ', '\n', '\r', '\t'];

    /// <summary>Addresses baked into this build (VpnApiAddresses).</summary>
    public static IPAddress[] Built => Parse(Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "L0reVpn.ApiAddresses")?.Value);

    /// <summary>Every known address.</summary>
    public static IPAddress[] All() => Built;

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

}
