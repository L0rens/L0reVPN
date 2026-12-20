using System.Net;
using LoreVpn.Core;
using Xunit;

namespace LoreVpn.Tests;

public sealed class SplitTunnelTests
{
    [Theory]
    [InlineData("https://www.Gosuslugi.ru/page?x=1", "www.gosuslugi.ru")]
    [InlineData("*.vk.com", "vk.com")]
    [InlineData("сбербанк.рф", "xn--80abap1arsf.xn--p1ai")]
    [InlineData("10.1.2.3/8", "10.0.0.0/8")]
    [InlineData("192.168.1.10", "192.168.1.10")]
    [InlineData("2001:db8::1/32", "2001:db8::/32")]
    [InlineData("0.0.0.0/0", null)]
    [InlineData("1.0.0.0/7", null)]
    [InlineData("127.0.0.1", null)]
    [InlineData("localhost", null)]
    [InlineData("not a site", null)]
    [InlineData("", null)]
    public void NormalizesUserInput(string input, string? expected) =>
        Assert.Equal(expected, SplitTunnel.Normalize(input));

    [Fact]
    public void AllowedIpsCoverEverythingButTheExclusions()
    {
        var excluded = SplitTunnel.Validate(["10.0.0.0/8", "203.0.113.9/32", "2001:db8::/32"]);
        var allowed = SplitTunnel.AllowedIps(IPAddress.Parse("198.51.100.7"), excluded).Split(", ");
        bool Routed(string address) => allowed.Any(prefix =>
        {
            var network = IPNetwork.Parse(prefix);
            return network.Contains(IPAddress.Parse(address));
        });
        Assert.False(Routed("10.20.30.40"));
        Assert.False(Routed("203.0.113.9"));
        Assert.False(Routed("198.51.100.7"));
        Assert.False(Routed("2001:db8::5"));
        Assert.True(Routed("203.0.113.8"));
        Assert.True(Routed("8.8.8.8"));
        Assert.True(Routed("11.0.0.1"));
        Assert.True(Routed("2a00:1450::1"));
        Assert.True(allowed.Length < 120);
        Assert.Equal("0.0.0.0/0, ::/0", SplitTunnel.AllowedIps(null, []));
    }

    [Theory]
    [InlineData("10.1.0.0/8")]
    [InlineData("10.0.0.0/4")]
    [InlineData("10.0.0.0/8; rm")]
    [InlineData("::/0")]
    public void BrokerRejectsNonCanonicalPrefixes(string value) =>
        Assert.Throws<FormatException>(() => SplitTunnel.Validate([value]));

    [Fact]
    public async Task ResolvesDomainsAndTheirWwwHost()
    {
        var asked = new List<string>();
        var prefixes = await SplitTunnel.ResolveAsync(["example.ru", "10.0.0.0/8", "dead.example"], default, (host, _) =>
        {
            lock (asked) asked.Add(host);
            return host switch
            {
                "example.ru" => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("2606:2800::1") }),
                "www.example.ru" => Task.FromResult(new[] { IPAddress.Parse("93.184.216.35") }),
                _ => Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException()),
            };
        });
        Assert.Contains("www.example.ru", asked);
        Assert.Equal(new[] { "10.0.0.0/8", "93.184.216.34/32", "2606:2800::1/128", "93.184.216.35/32" }, prefixes);
        Assert.Equal(prefixes.Length, SplitTunnel.Validate(prefixes).Count);
    }

    [Fact]
    public void ConfigWithExclusionsRoutesAroundServerAndExclusions()
    {
        var lease = new ClientLease(Guid.NewGuid(), Guid.NewGuid(), "198-51-100-7.sslip.io:51820",
            WireContract.DerivePublicKey(WireContract.GenerateKey()), ["10.1.0.2/32", "fd64:7669:7076:1::2/128"],
            ["0.0.0.0/0", "::/0"], ["10.1.0.1"], 25, DateTimeOffset.UtcNow.AddSeconds(90));
        var config = WireContract.Config(lease, WireContract.GenerateKey(), useLiteralSslipAddress: true,
            exclusions: SplitTunnel.Validate(["10.0.0.0/8"]));
        Assert.DoesNotContain("0.0.0.0/0", config);
        Assert.Contains("11.0.0.0/8", config);
        Assert.Contains("198.51.100.6/32", config);
    }

    [Fact]
    public void SplitTunnellingNeverTurnsOnTheServiceKillSwitch()
    {
        // amneziawg-windows blocks everything outside the tunnel when AllowedIPs holds 0.0.0.0/0 or ::/0.
        var lease = new ClientLease(Guid.NewGuid(), Guid.NewGuid(), "198-51-100-7.sslip.io:51820",
            WireContract.DerivePublicKey(WireContract.GenerateKey()), ["10.1.0.2/32", "fd64:7669:7076:1::2/128"],
            ["0.0.0.0/0", "::/0"], ["10.1.0.1"], 25, DateTimeOffset.UtcNow.AddSeconds(90));
        foreach (var allowed in new[]
        {
            WireContract.AllowedIps(lease, exclusions: SplitTunnel.Validate(["10.0.0.0/8"])),
            WireContract.AllowedIps(lease, split: true),
            WireContract.AllowedIps(lease, excludeServer: false, split: true),
            SplitTunnel.AllowedIps(null, [], split: true),
        })
        {
            var pieces = allowed.Split(", ");
            Assert.DoesNotContain("0.0.0.0/0", pieces);
            Assert.DoesNotContain("::/0", pieces);
            Assert.Contains("::/1", pieces);
            Assert.Contains("8000::/1", pieces);
            Assert.True(IPNetworkCovers(pieces, "2a00:1450::1"));
            Assert.True(IPNetworkCovers(pieces, "8.8.8.8"));
        }
        Assert.Equal("0.0.0.0/1, 128.0.0.0/1, ::/1, 8000::/1", SplitTunnel.AllowedIps(null, [], split: true));
        Assert.DoesNotContain("::/0", WireContract.Config(lease, WireContract.GenerateKey(), useLiteralSslipAddress: true,
            split: true));
        // Without split tunnelling the kill-switch stays available.
        Assert.Equal("0.0.0.0/0, ::/0", WireContract.AllowedIps(lease, excludeServer: false));
        Assert.Contains("::/0", WireContract.AllowedIps(lease).Split(", "));
    }

    private static bool IPNetworkCovers(string[] pieces, string address) =>
        pieces.Any(piece => IPNetwork.Parse(piece).Contains(IPAddress.Parse(address)));

    [Fact]
    public void NewAddressesAreRoutableOutsideUnlessATunnelRouteIsAsSpecific()
    {
        var allowed = SplitTunnel.AllowedIps(IPAddress.Parse("198.51.100.7"), SplitTunnel.Validate(["203.0.113.9/32"]), split: true);
        Assert.True(SplitTunnel.RoutableOutside(allowed, IPAddress.Parse("93.184.216.34"), 32));
        // 203.0.113.8/32 is a tunnel route of its own next to the excluded 203.0.113.9.
        Assert.False(SplitTunnel.RoutableOutside(allowed, IPAddress.Parse("203.0.113.8"), 32));
        Assert.False(SplitTunnel.RoutableOutside(allowed, IPAddress.Parse("198.51.100.0"), 24));
    }

    [Fact]
    public void RetryBackOffGrowsAndIsCapped()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), VpnController.RetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(20), VpnController.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(120), VpnController.RetryDelay(9));
    }

    [Fact]
    public void ProgramPathsMustBeFullLocalPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.True(LoreVpn.App.SplitAppsList.Valid(@"C:\Games\cs2.exe"));
            Assert.False(LoreVpn.App.SplitAppsList.Valid(@"\\server\share\game.exe"));
            Assert.False(LoreVpn.App.SplitAppsList.Valid(@"C:\Games\notes.txt"));
        }
        else
        {
            Assert.True(LoreVpn.App.SplitAppsList.Valid("/usr/bin/firefox"));
            Assert.False(LoreVpn.App.SplitAppsList.Valid("/usr/bin/../bin/sh"));
        }
        Assert.False(LoreVpn.App.SplitAppsList.Valid("firefox"));
        Assert.False(LoreVpn.App.SplitAppsList.Valid(""));
    }

    [Fact]
    public void BrokerWarningsHaveUserFacingText()
    {
        Assert.Contains("другим VPN", VpnController.WarningText("split_apps_conflict"));
        Assert.Contains("nftables", VpnController.WarningText("split_apps_unsupported"));
    }
}
