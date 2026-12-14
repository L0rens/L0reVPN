using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LoreVpn.Core;

public sealed class UnixBroker : ILocalBroker, IBrokerWarnings
{
    private const string SocketPath = "/run/lorevpn/broker.sock";
    private string? warning;

    public string? TakeWarning() => Interlocked.Exchange(ref warning, null);

    public async Task SendAsync(BrokerRequest request, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(2.5));
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), limit.Token);
            var size = (uint)Marshal.SizeOf<PeerCredentials>();
            if (GetSockOpt(socket.SafeHandle, 1, 17, out var peer, ref size) != 0 || peer.User != 0)
                throw new IOException("invalid_broker_identity");
            limit.CancelAfter(TimeSpan.FromSeconds(21));
            await using var stream = new NetworkStream(socket);
            await WireContract.WriteAsync(stream, request, limit.Token);
            var reply = await WireContract.ReadAsync<BrokerResult>(stream, limit.Token);
            if (!reply.Ok) throw new IOException(reply.Error ?? "broker_failure");
            warning = reply.Warning;
        }
        catch (SocketException error)
        {
            throw new IOException(error.SocketErrorCode == SocketError.AccessDenied
                ? "broker_permission" : "broker_unavailable", error);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("broker_timeout");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PeerCredentials { public int Process; public uint User; public uint Group; }

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    internal static extern int GetSockOpt(SafeSocketHandle socket, int level, int name, out PeerCredentials credentials, ref uint length);
}
