using System.Net;
using System.Net.Sockets;

namespace LoreVpn.App;

internal static class ApiTransport
{
    internal static HttpClient CreateClient(string origin, string relayIp)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
        if (Uri.TryCreate(origin, UriKind.Absolute, out var api) && api.Scheme == Uri.UriSchemeHttps
            && IPAddress.TryParse(relayIp, out var relay))
        {
            handler.ConnectCallback = (context, cancellationToken) => ConnectAsync(
                context.DnsEndPoint,
                IsApiConnection(context, api) ? relay : null,
                cancellationToken);
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(9) };
    }

    private static bool IsApiConnection(SocketsHttpConnectionContext context, Uri api) =>
        context.InitialRequestMessage.RequestUri is { Scheme: "https" } request
        && request.IdnHost.Equals(api.IdnHost, StringComparison.OrdinalIgnoreCase)
        && request.Port == api.Port
        && context.DnsEndPoint.Host.Equals(api.IdnHost, StringComparison.OrdinalIgnoreCase)
        && context.DnsEndPoint.Port == api.Port;

    internal static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, IPAddress? relay,
        CancellationToken cancellationToken)
    {
        if (relay is null)
            return await OpenSocketAsync(endpoint, cancellationToken);

        using var directTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        directTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await OpenSocketAsync(endpoint, directTimeout.Token);
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested
            && failure is SocketException or OperationCanceledException)
        {
            // HttpClient still negotiates TLS and verifies the certificate for the original API hostname.
            return await OpenSocketAsync(new IPEndPoint(relay, endpoint.Port), cancellationToken);
        }
    }

    private static async ValueTask<Stream> OpenSocketAsync(EndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
