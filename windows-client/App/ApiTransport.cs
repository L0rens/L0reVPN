using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace LoreVpn.App;

internal static class ApiTransport
{
    internal static HttpClient CreateClient(string origin, string relayIp)
    {
        var system = CreateHandler();
        HttpMessageHandler handler = system;
        if (Uri.TryCreate(origin, UriKind.Absolute, out var api) && api.Scheme == Uri.UriSchemeHttps
            && IPAddress.TryParse(relayIp, out var relay))
        {
            var direct = CreateHandler();
            direct.UseProxy = false;
            var relayed = CreateHandler();
            relayed.UseProxy = false;
            // TLS still uses the original API hostname, including certificate validation.
            relayed.ConnectCallback = (context, cancellationToken) => OpenSocketAsync(
                new IPEndPoint(relay, context.DnsEndPoint.Port), cancellationToken);
            handler = new ApiRoutes(api, system, direct, relayed);
        }
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        // Connections opened before the tunnel comes up are bound to the physical adapter.
        // The AmneziaWG kill-switch silently drops them, so never reuse a connection after a short pause.
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(2),
        PooledConnectionLifetime = TimeSpan.FromSeconds(30),
    };

    private static async ValueTask<Stream> OpenSocketAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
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

internal sealed class ApiRoutes : HttpMessageHandler
{
    private readonly Uri api;
    private readonly HttpMessageInvoker[] routes;
    private HttpMessageInvoker? selected;

    internal ApiRoutes(Uri api, params HttpMessageHandler[] routes)
    {
        this.api = api;
        this.routes = routes.Select(handler => new HttpMessageInvoker(handler)).ToArray();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { Scheme: "https" } target
            || !target.IdnHost.Equals(api.IdnHost, StringComparison.OrdinalIgnoreCase) || target.Port != api.Port)
            return await routes[0].SendAsync(request, cancellationToken);

        // Both calls follow a change to the default route. Probe again before sending credentials.
        if (target.AbsolutePath is "/api/connections/validate" or "/api/connections/disconnect")
            Interlocked.Exchange(ref selected, null);
        var route = Volatile.Read(ref selected) ?? await SelectRouteAsync(cancellationToken);
        try
        {
            return await route.SendAsync(request, cancellationToken);
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException)
        {
            Interlocked.CompareExchange(ref selected, null, route);
            throw;
        }
    }

    private async Task<HttpMessageInvoker> SelectRouteAsync(CancellationToken cancellationToken)
    {
        using var probes = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probes.CancelAfter(TimeSpan.FromSeconds(6));
        var pending = routes.Select(route => ProbeAsync(route, probes.Token)).ToList();
        while (pending.Count != 0)
        {
            var finished = await Task.WhenAny(pending);
            pending.Remove(finished);
            if (await finished is not { } reachable) continue;
            probes.Cancel();
            Volatile.Write(ref selected, reachable);
            return reachable;
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new HttpRequestException("api_unreachable");
    }

    private async Task<HttpMessageInvoker?> ProbeAsync(HttpMessageInvoker route, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(api, "/healthz"));
            request.Headers.ConnectionClose = true;
            using var response = await route.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var health = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return health.ValueKind == JsonValueKind.Object
                && health.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String
                && status.GetString() == "ok" ? route : null;
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            return null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            foreach (var route in routes) route.Dispose();
        base.Dispose(disposing);
    }
}
