using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace LoreVpn.Core;

public static class TunnelSocket
{
    [SupportedOSPlatform("windows")]
    private static int? ReadyIndex(IPAddress source)
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                !adapter.Name.Equals(WireContract.InterfaceName, StringComparison.OrdinalIgnoreCase)) continue;
            var properties = adapter.GetIPProperties();
            foreach (var address in properties.UnicastAddresses)
            {
                if (!source.Equals(address.Address)) continue;
                if (address.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Duplicate)
                    throw new IOException("tunnel_duplicate_address");
                if (address.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
                    return properties.GetIPv4Properties()?.Index;
            }
        }
        return null;
    }

    internal static async Task<T> WhenReadyAsync<T>(Func<int?> index, Func<int, Task<T>> open,
        CancellationToken ct, int delayMs = 200)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (index() is int id && id > 0) return await open(id).ConfigureAwait(false);
                if (attempt >= 20) throw new IOException("tunnel_adapter_not_ready");
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressNotAvailable && attempt < 20) { }
            catch (NetworkInformationException e)
            {
                if (attempt >= 20) throw new IOException("tunnel_adapter_not_ready", e);
            }
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("windows")]
    public static Task<Socket> ConnectAsync(IPAddress source, IPEndPoint target, CancellationToken ct) =>
        WhenReadyAsync(() => ReadyIndex(source), async index =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // IP_UNICAST_IF takes the interface index in network byte order.
                socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(index));
                // Let Windows select the source on this interface, then verify it before sending any data.
                await socket.ConnectAsync(target, ct).ConfigureAwait(false);
                if (socket.LocalEndPoint is not IPEndPoint local || !source.Equals(local.Address) ||
                    ReadyIndex(source) != index) throw new IOException("tunnel_source_mismatch");
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }, ct);
}
