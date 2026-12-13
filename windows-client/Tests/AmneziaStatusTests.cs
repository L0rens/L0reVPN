using LoreVpn.Core;
using Xunit;

namespace LoreVpn.Tests;

public sealed class AmneziaStatusTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1730000000, true)]
    public async Task ChecksHandshakeForTheRequestedPeerOnly(long seconds, bool expected)
    {
        var key = Enumerable.Repeat((byte)1, 32).ToArray();
        using var status = new StringReader(
            $"public_key={Convert.ToHexString(key).ToLowerInvariant()}\nlast_handshake_time_sec={seconds}\n" +
            $"public_key={new string('b', 64)}\nlast_handshake_time_sec=1730000000\nerrno=0\n\n");
        Assert.Equal(expected, await AmneziaStatus.ReadHandshakeAsync(status, Convert.ToBase64String(key), default));
    }

    [Theory]
    [InlineData("errno=22\n\n")]
    [InlineData("")]
    public async Task DistinguishesAStatusReadFailureFromAMissingHandshake(string data)
    {
        using var status = new StringReader(data);
        await Assert.ThrowsAsync<IOException>(() =>
            AmneziaStatus.ReadHandshakeAsync(status, Convert.ToBase64String(new byte[32]), default));
    }
}
