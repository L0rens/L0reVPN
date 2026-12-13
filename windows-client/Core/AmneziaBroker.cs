using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LoreVpn.Core;

public sealed class AmneziaBroker : ILocalBroker
{
    private readonly Func<CancellationToken, Task<Stream>> open;
    private readonly SemaphoreSlim gate = new(1);
    private Stream? channel;
    private StreamReader? reader;
    private string? address, gateway;

    public AmneziaBroker() : this(OpenAsync) { }
    internal AmneziaBroker(Func<CancellationToken, Task<Stream>> open) => this.open = open;

    private static async Task<Stream> OpenAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", "L0reVPN.Amnezia", PipeDirection.InOut,
                PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(3000, ct);
                if (!NamedPipeBroker.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var owner) ||
                    owner != NamedPipeBroker.ExpectedServiceProcess("L0reVPN-Amnezia"))
                    throw new IOException("invalid_broker_identity");
                return pipe;
            }
            catch { pipe.Dispose(); throw; }
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint("/run/lorevpn-amnezia/daemon.socket"), ct);
            var size = (uint)Marshal.SizeOf<UnixBroker.PeerCredentials>();
            if (UnixBroker.GetSockOpt(socket.SafeHandle, 1, 17, out var peer, ref size) != 0 || peer.User != 0)
                throw new IOException("invalid_broker_identity");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private static int Remaining(DateTimeOffset expiry)
    {
        WireContract.ValidateExpiry(expiry);
        return Math.Max(1, (int)(expiry - DateTimeOffset.UtcNow).TotalMilliseconds);
    }

    private async Task ExchangeAsync(object message, string expected, CancellationToken ct, string? key = null)
    {
        if (channel is null || reader is null) throw new IOException("broker_unavailable");
        await channel.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n"), ct);
        var line = await reader.ReadLineAsync(ct) ?? throw new IOException("broker_unavailable");
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        string? Value(string name) => root.TryGetProperty(name, out var value) ? value.GetString() : null;
        if (Value("type") != expected ||
            (expected == "connected" && Value("pubkey") != key) ||
            (expected == "status" && (!root.TryGetProperty("connected", out var state) ||
                state.ValueKind != JsonValueKind.True || Value("deviceIpv4Address") != address ||
                Value("serverIpv4Gateway") != gateway)))
            throw new IOException("broker_tunnel_setup");
    }

    private async Task ActivateAsync(ClientLease lease, string key, CancellationToken ct)
    {
        _ = WireContract.Config(lease, key);
        var parts = WireContract.LiteralSslipEndpoint(lease.Endpoint).Split(':');
        var ip = IPAddress.TryParse(parts[0], out var literal) ? literal :
            (await Dns.GetHostAddressesAsync(parts[0], AddressFamily.InterNetwork, ct)).FirstOrDefault();
        if (ip is null) throw new IOException("broker_dns_unavailable");
        gateway = ip.ToString();
        address = lease.Addresses[0].Split('/')[0];
        var data = new Dictionary<string, object>
        {
            ["type"] = "activate", ["privateKey"] = key, ["serverPublicKey"] = lease.ServerPublicKey,
            ["deviceIpv4Address"] = address, ["deviceIpv6Address"] = lease.Addresses[1].Split('/')[0],
            ["serverIpv4AddrIn"] = gateway, ["serverIpv4Gateway"] = gateway, ["serverPort"] = int.Parse(parts[1]),
            ["deviceMTU"] = "1376", ["persistentKeepalive"] = "25", ["primaryDnsServer"] = lease.Dns[0],
            ["allowedIPAddressRanges"] = new[] { new { address = "0.0.0.0", range = 0, isIpv6 = false },
                new { address = "::", range = 0, isIpv6 = true } },
            ["excludedAddresses"] = new[] { gateway }, ["vpnDisabledApps"] = Array.Empty<string>(),
            ["allowedDnsServers"] = lease.Dns, ["killSwitchOption"] = "true"
        };
        if (lease.Amnezia is { } profile)
            foreach (var line in profile.Config().Split('\n'))
            {
                var pair = line.Split(" = ");
                data.Add(pair[0], pair[1]);
            }
        channel = await open(ct);
        reader = new StreamReader(channel, Encoding.UTF8, false, 1024, true);
        data["leaseMs"] = Remaining(lease.LeaseExpiresAt);
        await ExchangeAsync(data, "connected", ct, lease.ServerPublicKey);
    }

    public async Task SendAsync(BrokerRequest request, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(request.Action == "up" ? 22 : 4));
            switch (request.Action)
            {
                case "up" when request.Lease != null && request.PrivateKey != null && channel is null:
                    await ActivateAsync(request.Lease, request.PrivateKey, timeout.Token);
                    break;
                case "renew" when request.ExpiresAt is { } expiry:
                    await ExchangeAsync(new { type = "renew", leaseMs = Remaining(expiry) }, "status", timeout.Token);
                    break;
                case "down":
                    if (channel != null) await ExchangeAsync(new { type = "deactivate" }, "disconnected", timeout.Token);
                    Close();
                    break;
                default: throw new IOException("broker_invalid_lease");
            }
        }
        catch (Exception error)
        {
            var waitingHandshake = request.Action == "up" && reader != null;
            Close();
            if (error is OperationCanceledException && !ct.IsCancellationRequested)
                throw new TimeoutException(waitingHandshake ? "broker_no_handshake" : "broker_timeout");
            if (error is FormatException) throw new IOException("broker_invalid_lease", error);
            if (error is SocketException or UnauthorizedAccessException) throw new IOException("broker_unavailable", error);
            if (error is JsonException or InvalidOperationException) throw new IOException("broker_failure", error);
            throw;
        }
        finally { gate.Release(); }
    }

    private void Close()
    {
        reader?.Dispose();
        channel?.Dispose();
        reader = null;
        channel = null;
    }
}
