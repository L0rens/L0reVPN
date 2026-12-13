using LoreVpn.Core;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace LoreVpn.Tests;

public sealed class AmneziaBrokerTests
{
    private sealed class Service(string replies) : MemoryStream(Encoding.UTF8.GetBytes(replies))
    {
        public readonly List<string> Sent = [];
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Sent.Add(Encoding.UTF8.GetString(data.Span));
            return ValueTask.CompletedTask;
        }
    }

    private readonly ClientLease lease = new(Guid.NewGuid(), Guid.NewGuid(), "192-0-2-1.sslip.io:51820",
        WireContract.DerivePublicKey(WireContract.GenerateKey()), ["10.5.0.2/32", "fd64::2/128"],
        ["0.0.0.0/0", "::/0"], ["10.5.0.1"], 25, DateTimeOffset.UtcNow.AddSeconds(90),
        new(4, 10, 55, 5, 6, 10, 11, 12, 4294967294));

    [Fact]
    public async Task ConnectRenewAndStop()
    {
        var service = new Service(JsonSerializer.Serialize(new { type = "connected", pubkey = lease.ServerPublicKey }) +
            "\n{\"type\":\"status\",\"connected\":true,\"deviceIpv4Address\":\"10.5.0.2\",\"serverIpv4Gateway\":\"192.0.2.1\"}\n{\"type\":\"disconnected\"}\n");
        var broker = new AmneziaBroker(_ => Task.FromResult<Stream>(service));
        await broker.SendAsync(new("up", lease, WireContract.GenerateKey()), default);
        await broker.SendAsync(new("renew", ExpiresAt: lease.LeaseExpiresAt), default);
        await broker.SendAsync(new("down"), default);
        Assert.False(service.CanRead);
        Assert.Equal(3, service.Sent.Count);
        using var request = JsonDocument.Parse(service.Sent[0]);
        Assert.Equal("4294967294", request.RootElement.GetProperty("H4").GetString());
        Assert.Equal("192.0.2.1", request.RootElement.GetProperty("serverIpv4AddrIn").GetString());
        Assert.InRange(request.RootElement.GetProperty("leaseMs").GetInt32(), 1, 90000);
        Assert.DoesNotContain("privateKey", service.Sent[1]);
        Assert.DoesNotContain("privateKey", service.Sent[2]);
        if (Environment.GetEnvironmentVariable("LORE_TEST_AMNEZIA_PARSER") is { } path)
        {
            using var parser = Process.Start(new ProcessStartInfo(path, "--check-config") { RedirectStandardInput = true, RedirectStandardOutput = true })!;
            await parser.StandardInput.WriteAsync(service.Sent[0]);
            parser.StandardInput.Close();
            await parser.WaitForExitAsync();
            Assert.Equal(0, parser.ExitCode);
            using var parsed = JsonDocument.Parse(await parser.StandardOutput.ReadToEndAsync());
            var cfg = parsed.RootElement;
            Assert.Equal("10.5.0.2", cfg.GetProperty("address").GetString());
            Assert.Equal("10.5.0.1", cfg.GetProperty("dns").GetString());
            Assert.Equal(51820, cfg.GetProperty("port").GetInt32());
            Assert.Equal("4294967294", cfg.GetProperty("H4").GetString());
            Assert.True(cfg.GetProperty("killSwitch").GetBoolean());
            Assert.Equal(2, cfg.GetProperty("routes").GetInt32());
        }
    }

    [Theory]
    [InlineData("{\"type\":\"connected\",\"pubkey\":\"another\"}")]
    [InlineData("{\"type\":\"backendFailure\"}")]
    [InlineData("")]
    [InlineData("invalid")]
    public async Task RejectsMissingOrWrongHandshake(string reply)
    {
        var service = new Service(reply + "\n");
        var broker = new AmneziaBroker(_ => Task.FromResult<Stream>(service));
        await Assert.ThrowsAsync<IOException>(() => broker.SendAsync(new("up", lease, WireContract.GenerateKey()), default));
        Assert.False(service.CanRead);
        await broker.SendAsync(new("down"), default);
        Assert.Single(service.Sent);
    }
}
