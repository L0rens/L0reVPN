using System.Net.Sockets;
using LoreVpn.Core;
using Xunit;

namespace LoreVpn.Tests;

public sealed class TunnelSocketTests
{
    [Fact]
    public async Task WaitsForAddressAndRetries10049WithNewInterfaceIndex()
    {
        var indices = new Queue<int?>([null, null, 5, 9]);
        var calls = new List<int>();
        var ready = await TunnelSocket.WhenReadyAsync(indices.Dequeue, id =>
        {
            calls.Add(id);
            if (id == 5) throw new SocketException((int)SocketError.AddressNotAvailable);
            return Task.FromResult(id);
        }, default, 0);
        Assert.Equal(9, ready);
        Assert.Equal(new[] {5, 9}, calls);
    }

    [Fact]
    public async Task NoConnectionWhenAddressNeverBecomesReady()
    {
        var failure = await Assert.ThrowsAsync<IOException>(() => TunnelSocket.WhenReadyAsync<int>(
            () => null, _ => throw new InvalidOperationException(), default, 0));
        Assert.Equal("ADAPTER_NOT_READY", FailureLog.Code(failure));
    }

    [Fact]
    public async Task DoesNotRetryConnectionRefusedOrCancellation()
    {
        var calls = 0;
        await Assert.ThrowsAsync<SocketException>(() => TunnelSocket.WhenReadyAsync<int>(() => 4, _ =>
        {
            calls++;
            throw new SocketException((int)SocketError.ConnectionRefused);
        }, default, 0));
        Assert.Equal(1, calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TunnelSocket.WhenReadyAsync<int>(
            () => null, _ => throw new InvalidOperationException(), new CancellationToken(true), 0));
    }
}
