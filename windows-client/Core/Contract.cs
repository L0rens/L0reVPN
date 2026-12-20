using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace LoreVpn.Core;

public sealed record Account(Guid Id, string Login);
public sealed record VpnSubscription(string Status, DateTimeOffset? ExpiresAt, DateTimeOffset? StartsAt = null)
{
    public bool Active => Status == "active";
}
public sealed record VpnNode(Guid Id, string Name, string Country, string City, string Status,
    int? ConnectedUsers = null, string Protocol = "wireguard", string? CurrentIp = null, long? VpnTrafficBps = null,
    int? WireguardPort = null, bool IsFull = false)
{
    [JsonIgnore]
    public int? PingMs { get; init; }
}
public sealed record ClientDevice(Guid Id, string DeviceName, DateTimeOffset? RevokedAt);
public sealed record ClientLease(
    Guid ServerId, Guid DeviceId, string Endpoint, string ServerPublicKey,
    string[] Addresses, string[] AllowedIps, string[] Dns, int KeepaliveSeconds, DateTimeOffset LeaseExpiresAt,
    AmneziaProfile? Amnezia = null);
public sealed record AmneziaProfile(int Jc, int Jmin, int Jmax, int S1, int S2, long H1, long H2, long H3, long H4)
{
    public string Config()
    {
        long[] headers = [H1, H2, H3, H4];
        if (Jc is < 1 or > 16 || Jmin < 0 || Jmax < Jmin || Jmax > 256 ||
            S1 is < 0 or > 64 || S2 is < 0 or > 64 ||
            headers.Any(header => header is < 5 or > uint.MaxValue) || headers.Distinct().Count() != 4)
            throw new FormatException("invalid_amnezia_profile");
        return FormattableString.Invariant($"Jc = {Jc}\nJmin = {Jmin}\nJmax = {Jmax}\nS1 = {S1}\nS2 = {S2}\nH1 = {H1}\nH2 = {H2}\nH3 = {H3}\nH4 = {H4}");
    }
}
public sealed record Heartbeat(string Endpoint, string ServerPublicKey, DateTimeOffset LeaseExpiresAt)
{
    public bool Changed(ClientLease lease) => Endpoint != lease.Endpoint || ServerPublicKey != lease.ServerPublicKey;
}
public sealed record BrokerRequest(string Action, ClientLease? Lease = null, string? PrivateKey = null,
    DateTimeOffset? ExpiresAt = null, string[]? Exclusions = null, string[]? Apps = null);
/// <param name="Warning">The tunnel is up, but something optional (split tunnelling for apps) did not work.</param>
public sealed record BrokerResult(bool Ok, string? Error = null, string? Warning = null);
public sealed record ClientView(Account? Account = null, VpnSubscription? Subscription = null,
    IReadOnlyList<VpnNode>? Nodes = null, VpnStage Stage = VpnStage.AuthenticationRequired,
    Guid? ConnectedServer = null, DateTimeOffset? ConnectedAt = null, string? Message = null,
    DateTimeOffset? RetryAt = null);
public enum VpnStage
{
    Disconnected, Connecting, Connected, Disconnecting, Reconnecting, Error,
    SubscriptionExpired, ServerUnavailable, AuthenticationRequired
}

public interface ISecretStore
{
    string? Get(string name);
    void Set(string name, string? value);
}

public interface ILocalBroker
{
    Task SendAsync(BrokerRequest request, CancellationToken cancellationToken);
}

/// <summary>A broker that can report a non-fatal problem with the last request.</summary>
public interface IBrokerWarnings
{
    string? TakeWarning();
}

public static class WireContract
{
    public const string PipeName = "L0reVpn.Broker";
    public const string InterfaceName = "l0revpn";
    private const int MaxFrame = 65536;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static string GenerateKey() =>
        Convert.ToBase64String(new X25519PrivateKeyParameters(new SecureRandom()).GetEncoded());

    public static string DerivePublicKey(string value) =>
        Convert.ToBase64String(new X25519PrivateKeyParameters(KeyBytes(value)).GeneratePublicKey().GetEncoded());

    public static bool ValidKey(string? value)
    {
        if (value is null) return false;
        try { _ = KeyBytes(value); return true; }
        catch (FormatException) { return false; }
    }

    private static byte[] KeyBytes(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = Convert.FromBase64String(value);
        if (bytes.Length != 32 || !bytes.Any(x => x != 0) || Convert.ToBase64String(bytes) != value)
            throw new FormatException("invalid_key");
        return bytes;
    }

    public static void ValidateExpiry(DateTimeOffset expiry)
    {
        var duration = expiry - DateTimeOffset.UtcNow;
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromSeconds(110))
            throw new FormatException("invalid_lease");
    }

    /// <param name="excludeServer">Route everything except the server through the tunnel. Needed when the
    /// server has no pinned host route outside the tunnel; it also turns off the AmneziaWG kill-switch.</param>
    /// <param name="exclusions">Validated prefixes that bypass the tunnel (split tunnelling).</param>
    /// <param name="split">Something must leave outside the tunnel (excluded sites or programs): keep the
    /// service's kill-switch off, which needs AllowedIPs without 0.0.0.0/0 and ::/0.</param>
    public static string Config(ClientLease lease, string privateKey, bool useLiteralSslipAddress = false, int? mtu = null,
        bool excludeServer = true, IReadOnlyList<(IPAddress Network, int Length)>? exclusions = null, bool split = false)
    {
        ValidateExpiry(lease.LeaseExpiresAt);
        if (!ValidKey(privateKey) || !ValidKey(lease.ServerPublicKey) || !ValidEndpoint(lease.Endpoint) ||
            lease.Addresses is not [var addr4, var addr6] || !ValidAddress(addr4, "/32", AddressFamily.InterNetwork) ||
            !ValidAddress(addr6, "/128", AddressFamily.InterNetworkV6) ||
            lease.Dns is not [var dns] || !ValidAddress(dns, "", AddressFamily.InterNetwork) ||
            lease.AllowedIps is not ["0.0.0.0/0", "::/0"] || lease.KeepaliveSeconds != 25)
            throw new FormatException("invalid_tunnel_parameters");

        var endpoint = useLiteralSslipAddress ? LiteralSslipEndpoint(lease.Endpoint) : lease.Endpoint;
        return $"""
            [Interface]
            PrivateKey = {privateKey}
            Address = {addr4}, {addr6}
            DNS = 1.1.1.1, 1.0.0.1
            { (mtu is int value ? $"MTU = {value}" : "") }
            {lease.Amnezia?.Config()}

            [Peer]
            PublicKey = {lease.ServerPublicKey}
            Endpoint = {endpoint}
            AllowedIPs = {AllowedIps(lease, excludeServer, exclusions, split, useLiteralSslipAddress)}
            PersistentKeepalive = 25

            """;
    }

    /// <summary>The AllowedIPs line that <see cref="Config"/> writes.</summary>
    public static string AllowedIps(ClientLease lease, bool excludeServer = true,
        IReadOnlyList<(IPAddress Network, int Length)>? exclusions = null, bool split = false, bool useLiteralSslipAddress = true)
    {
        split = split || exclusions is { Count: > 0 };
        var endpoint = useLiteralSslipAddress ? LiteralSslipEndpoint(lease.Endpoint) : lease.Endpoint;
        return excludeServer || split
            ? SplitTunnel.AllowedIps(excludeServer ? EndpointAddress(endpoint) : null, exclusions ?? [], split)
            : "0.0.0.0/0, ::/0";
    }

    /// <summary>
    /// The AmneziaWG Windows service used here never binds its UDP socket to the physical
    /// adapter, so with AllowedIPs = 0.0.0.0/0 the encrypted packets to the server are routed
    /// back into the tunnel itself and never leave the PC. Route everything except the server.
    /// </summary>
    internal static string AllowedIpsExcluding(string endpoint) =>
        SplitTunnel.AllowedIps(EndpointAddress(endpoint), []);

    /// <summary>The IPv4 address of the server in a literal endpoint, or null for host names and IPv6.</summary>
    public static IPAddress? EndpointAddress(string endpoint)
    {
        var literal = LiteralSslipEndpoint(endpoint);
        var colon = literal.LastIndexOf(':');
        return colon > 0 && IPAddress.TryParse(literal[..colon], out var address) &&
               address.AddressFamily == AddressFamily.InterNetwork ? address : null;
    }

    internal static string LiteralSslipEndpoint(string endpoint)
    {
        const string suffix = ".sslip.io";
        var colon = endpoint.LastIndexOf(':');
        var host = endpoint[..colon];
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return endpoint;
        var address = host[..^suffix.Length].Replace('-', '.');
        return IPAddress.TryParse(address, out var ipv4) && ipv4.AddressFamily == AddressFamily.InterNetwork
            && ipv4.ToString() == address ? $"{address}{endpoint[colon..]}" : endpoint;
    }

    private static bool ValidAddress(string? value, string suffix, AddressFamily family) =>
        value is not null && value.EndsWith(suffix, StringComparison.Ordinal) &&
        !value.Any(c => char.IsWhiteSpace(c) || c == '%') &&
        IPAddress.TryParse(value[..(value.Length - suffix.Length)], out var ip) && ip.AddressFamily == family;

    private static bool ValidEndpoint(string? endpoint)
    {
        if (endpoint is null) return false;
        var separator = endpoint.LastIndexOf(':');
        if (separator <= 0 || !int.TryParse(endpoint[(separator + 1)..], out var port) || port is < 1 or > 65535)
            return false;
        var host = endpoint[..separator];
        return host.Length <= 253 && host.Contains('.') && Uri.CheckHostName(host) == UriHostNameType.Dns &&
            endpoint.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '.' or '-');
    }

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (body.Length > MaxFrame) throw new IOException("invalid_broker_frame");
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
        await stream.WriteAsync(length, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is < 1 or > MaxFrame) throw new IOException("invalid_broker_frame");
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, cancellationToken);
        return JsonSerializer.Deserialize<T>(buffer, Json) ?? throw new IOException("invalid_broker_payload");
    }
}
