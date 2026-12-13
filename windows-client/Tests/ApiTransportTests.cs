using System.Net;
using System.Net.Sockets;
using LoreVpn.App;
using Xunit;

namespace LoreVpn.Tests;

public sealed class ApiTransportTests
{
    [Theory]
    [InlineData("127.0.0.1", "127.0.0.2")]
    [InlineData("127.0.0.2", "127.0.0.1")]
    public async Task ConnectsDirectlyOrFallsBackToRelay(string direct, string relay)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var endpoint = new DnsEndPoint(direct, ((IPEndPoint)listener.LocalEndpoint).Port);

        using var connection = await ApiTransport.ConnectAsync(endpoint, IPAddress.Parse(relay), timeout.Token);
        using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);

        Assert.True(accepted.Connected);
    }

    [Fact]
    public async Task DoesNotReachRelayAfterCancellation()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var connection = await ApiTransport.ConnectAsync(
                new DnsEndPoint("127.0.0.2", 443), IPAddress.Loopback, canceled.Token);
        });
    }
}
