using System.Net;
using System.Net.Http.Json;
using LoreVpn.Core;
using Xunit;

namespace LoreVpn.Tests;

public sealed class ClientTests
{
    private static readonly Guid AccountId = Guid.NewGuid();
    private static readonly Guid ServerId = Guid.NewGuid();
    private static readonly Guid DeviceId = Guid.NewGuid();

    private static ClientLease Lease(string endpoint = "lt.vpn.test:51820") =>
        new(ServerId, DeviceId, endpoint, WireContract.DerivePublicKey(WireContract.GenerateKey()),
            ["10.1.0.2/32", "fd64:7669:7076:1::2/128"], ["0.0.0.0/0", "::/0"], ["10.1.0.1"], 25,
            DateTimeOffset.UtcNow.AddSeconds(90));

    [Fact]
    public void KillSwitchRoutesEverythingOnlyWhenTheServerRouteIsPinned()
    {
        var key = WireContract.GenerateKey();
        var lease = Lease("203-0-113-7.sslip.io:51820");
        var pinned = WireContract.Config(lease, key, useLiteralSslipAddress: true, excludeServer: false);
        Assert.Contains("AllowedIPs = 0.0.0.0/0, ::/0", pinned);
        Assert.Contains("DNS = 1.1.1.1, 1.0.0.1", pinned);
        var routedAround = WireContract.Config(lease, key, useLiteralSslipAddress: true);
        Assert.DoesNotContain("0.0.0.0/0", routedAround);
        Assert.Contains("203.0.113.6/32", routedAround);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), WireContract.EndpointAddress("203-0-113-7.sslip.io:51820"));
        Assert.Null(WireContract.EndpointAddress("lt.vpn.test:51820"));
    }

    [Fact]
    public void ValidatesAddressAndLeaseForThePrivilegedBroker()
    {
        Assert.Null(VpnApi.ParseOrigin("http://api.vpn.test"));
        Assert.Null(VpnApi.ParseOrigin("https://user@api.vpn.test/api"));
        Assert.Equal("https://api.vpn.test/api/", VpnApi.ParseOrigin("https://api.vpn.test")?.AbsoluteUri);
        var key = WireContract.GenerateKey();
        var lease = Lease();
        Assert.Contains("Endpoint = lt.vpn.test:51820", WireContract.Config(lease, key));
        Assert.Throws<FormatException>(() => WireContract.Config(lease with { Dns = ["10.1.0.1\nPostUp = value"] }, key));
        Assert.Throws<FormatException>(() => WireContract.Config(lease with { LeaseExpiresAt = DateTimeOffset.UtcNow.AddDays(1) }, key));
    }

    [Fact]
    public void WindowsCanUseTheAddressEncodedInAnSslipHostname()
    {
        var key = WireContract.GenerateKey();
        var lease = Lease("13-140-195-236.sslip.io:51820");
        Assert.Contains("Endpoint = 13-140-195-236.sslip.io:51820", WireContract.Config(lease, key));
        Assert.Contains("Endpoint = 13.140.195.236:51820", WireContract.Config(lease, key, useLiteralSslipAddress: true));
        Assert.Contains("Endpoint = lt.vpn.test:51820", WireContract.Config(Lease(), key, useLiteralSslipAddress: true));
    }

    [Fact]
    public async Task BrokerFrameRoundTripsAndChecksLength()
    {
        var request = new BrokerRequest("down");
        using var buffer = new MemoryStream();
        await WireContract.WriteAsync(buffer, request, default);
        buffer.Position = 0;
        Assert.Equal(request, await WireContract.ReadAsync<BrokerRequest>(buffer, default));
        using var tooLong = new MemoryStream([0, 0, 8, 0]);
        await Assert.ThrowsAsync<IOException>(() => WireContract.ReadAsync<BrokerRequest>(tooLong, default));
    }

    [Fact]
    public async Task SuccessfulSignInClearsErrorsWhenVipIsPending()
    {
        var fixture = new MockApi { Status = "pending" };
        var client = new VpnController(new TestSecrets(), new MockBroker(), new HttpClient(fixture));
        await client.LoginAsync("http://api.vpn.test", "test-member", "development-only", default);
        Assert.NotNull(client.Current.Message);

        await client.LoginAsync("https://api.vpn.test", "test-member", "development-only", default);
        Assert.NotNull(client.Current.Account);
        Assert.Equal(VpnStage.SubscriptionExpired, client.Current.Stage);
        Assert.Equal("pending", client.Current.Subscription?.Status);
        Assert.Null(client.Current.Message);
    }

    [Fact]
    public async Task EndpointChangeReplacesTunnelAndExpiredVipDropsIt()
    {
        var tunnel = new MockBroker();
        var store = new TestSecrets();
        var server = new MockApi();
        var client = new VpnController(store, tunnel, new HttpClient(server));
        await client.LoginAsync("https://api.vpn.test", "test-member", "development-only", default);
        Assert.Equal(0, Assert.Single(client.Current.Nodes!).ConnectedUsers);
        await client.ConnectAsync(ServerId, default);
        Assert.Equal(VpnStage.Connected, client.Current.Stage);
        Assert.Contains(tunnel.Requests, request => request.Action == "up" && request.Lease!.Endpoint == server.Endpoint);
        await client.TickAsync(default);
        Assert.Equal("renew", tunnel.Requests.Last().Action);
        server.Endpoint = "lt-new.vpn.test:51820";
        await client.TickAsync(default);
        Assert.Equal(VpnStage.Connected, client.Current.Stage);
        Assert.Equal(new[] { "up", "renew", "down", "up" }, tunnel.Requests.Select(request => request.Action));
        server.Status = "expired";
        await client.TickAsync(default);
        Assert.Equal(VpnStage.SubscriptionExpired, client.Current.Stage);
        Assert.Equal("down", tunnel.Requests.Last().Action);
        Assert.All(server.Requests.Where(request => request.Path != "/api/auth/login"), request => Assert.True(request.Authorized));
    }

    [Fact]
    public async Task TransientHeartbeatFailureKeepsTheSameTunnel()
    {
        var tunnel = new MockBroker();
        var server = new MockApi { FailHeartbeatOnce = true };
        var client = new VpnController(new TestSecrets(), tunnel, new HttpClient(server));
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        await client.ConnectAsync(ServerId, default);
        Assert.Contains(server.Requests, r => r.Path.EndsWith("/validate"));
        await client.TickAsync(default);
        Assert.Equal(new[] { "up", "renew" }, tunnel.Requests.Select(r => r.Action));
    }

    [Fact]
    public async Task DeniedValidationTearsDownBeforePublishingConnected()
    {
        var tunnel = new MockBroker();
        var server = new MockApi { DenyValidation = true };
        var client = new VpnController(new TestSecrets(), tunnel, new HttpClient(server));
        var stages = new List<VpnStage>();
        client.Changed += view => stages.Add(view.Stage);
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        await client.ConnectAsync(ServerId, default);
        Assert.DoesNotContain(VpnStage.Connected, stages);
        Assert.Equal(new[] { "up", "down" }, tunnel.Requests.Select(r => r.Action));
    }

    private static readonly Guid Alternative = Guid.NewGuid();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchKeepsOrRestoresPreviousTunnel(bool listed)
    {
        var tunnel = new MockBroker();
        var server = new MockApi { AlternativeListed = listed };
        var client = new VpnController(new TestSecrets(), tunnel, new HttpClient(server));
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        await client.ConnectAsync(ServerId, default);
        await client.ConnectAsync(Alternative, default);
        Assert.Equal(VpnStage.Connected, client.Current.Stage);
        Assert.Equal(ServerId, client.Current.ConnectedServer);
        Assert.NotNull(client.Current.Message);
        Assert.Equal(listed ? new[] { "up", "down", "up", "down", "up" } : new[] { "up" },
            tunnel.Requests.Select(r => r.Action));
        Assert.Equal(listed ? 2 : 1, server.Requests.Count(r => r.Path.EndsWith("/validate")));
    }

    [Fact]
    public async Task SwitchesApiTransportOnlyBetweenTunnelStartAndStop()
    {
        var normal = new MockApi();
        var bound = new MockApi { wireKey = normal.wireKey };
        var client = new VpnController(new TestSecrets(), new MockBroker(), new HttpClient(normal),
            (origin, lease) =>
            {
                Assert.Equal("10.1.0.2/32", lease.Addresses[0]);
                return new HttpClient(bound);
            });
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        await client.ConnectAsync(ServerId, default);
        Assert.Equal(VpnStage.Connected, client.Current.Stage);
        await client.TickAsync(default);
        await client.DisconnectAsync(default);
        Assert.Contains(bound.Requests, r => r.Path.EndsWith("/validate") && r.Authorized);
        Assert.Contains(bound.Requests, r => r.Path.EndsWith("/heartbeat") && r.Authorized);
        Assert.DoesNotContain(normal.Requests, r => r.Path.EndsWith("/validate") || r.Path.EndsWith("/heartbeat"));
        Assert.Contains(normal.Requests, r => r.Path.EndsWith("/disconnect"));
    }

    [Fact]
    public async Task AutoReconnectRetriesWithBackOffUntilTheUserStops()
    {
        var tunnel = new MockBroker { FailUps = 1 };
        var server = new MockApi();
        var client = new VpnController(new TestSecrets(), tunnel, new HttpClient(server))
        {
            Exclusions = _ => Task.FromResult(new[] { "10.0.0.0/8" }),
            ExcludedApps = () => ["/opt/game/game"],
        };
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        await client.ConnectAsync(ServerId, default);
        Assert.Equal(VpnStage.Error, client.Current.Stage);
        Assert.NotNull(client.Current.RetryAt);
        await client.TickAsync(default);
        Assert.Single(tunnel.Requests, r => r.Action == "up");
        await client.WakeAsync(default);
        Assert.Equal(VpnStage.Connected, client.Current.Stage);
        Assert.Null(client.Current.RetryAt);
        Assert.Equal(new[] { "10.0.0.0/8" }, tunnel.Requests.Last(r => r.Action == "up").Exclusions);
        Assert.Equal(new[] { "/opt/game/game" }, tunnel.Requests.Last(r => r.Action == "up").Apps);

        // Lost heartbeats with time left on the lease keep the tunnel.
        server.FailHeartbeatOnce = true;
        server.FailHeartbeatTwice = true;
        var downs = tunnel.Requests.Count(r => r.Action == "down");
        await client.TickAsync(default);
        Assert.Equal(VpnStage.Connected, client.Current.Stage);
        Assert.Equal(downs, tunnel.Requests.Count(r => r.Action == "down"));
        Assert.Null(client.Current.Message);

        // When the lease is about to run out the tunnel is rebuilt.
        client.HeartbeatGrace = TimeSpan.FromMinutes(10);
        tunnel.FailUps = 5;
        server.FailHeartbeatOnce = true;
        server.FailHeartbeatTwice = true;
        await client.TickAsync(default);
        Assert.NotEqual(VpnStage.Connected, client.Current.Stage);
        Assert.NotNull(client.Current.RetryAt);
        await client.DisconnectAsync(default);
        Assert.Null(client.Current.RetryAt);
        var ups = tunnel.Requests.Count(r => r.Action == "up");
        await client.WakeAsync(default);
        Assert.Equal(ups, tunnel.Requests.Count(r => r.Action == "up"));
    }

    [Fact]
    public async Task AutoReconnectStopsWhenTheNodeWasRemovedFromTheCatalog()
    {
        var tunnel = new MockBroker { FailUps = 1 };
        var server = new MockApi();
        var client = new VpnController(new TestSecrets(), tunnel, new HttpClient(server));
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        await client.ConnectAsync(ServerId, default);
        Assert.NotNull(client.Current.RetryAt);

        // The administrator recreated the nodes: the old one is gone from the catalog.
        server.NoServers = true;
        var ups = tunnel.Requests.Count(r => r.Action == "up");
        await client.WakeAsync(default);
        Assert.Equal(ups, tunnel.Requests.Count(r => r.Action == "up"));
        Assert.Null(client.Current.RetryAt);
        Assert.Equal(VpnStage.Disconnected, client.Current.Stage);
        Assert.Empty(client.Current.Nodes!);
        Assert.Contains("больше нет", client.Current.Message);
        await client.TickAsync(default);
        Assert.Equal(ups, tunnel.Requests.Count(r => r.Action == "up"));
    }

    [Fact]
    public async Task BackgroundPollDoesNotShowNetworkHiccups()
    {
        var server = new MockApi();
        var client = new VpnController(new TestSecrets(), new MockBroker(), new HttpClient(server));
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        Assert.Equal(VpnStage.Disconnected, client.Current.Stage);
        server.ApiDown = true;
        await client.TickAsync(default);
        Assert.Equal(VpnStage.Disconnected, client.Current.Stage);
        Assert.Null(client.Current.Message);
        // An action the user started still explains what went wrong.
        await client.RefreshAsync(default);
        Assert.Equal(VpnController.ApiUnreachable, client.Current.Message);
        Assert.DoesNotContain("администратор", client.Current.Message);
    }

    [Fact]
    public async Task SplitTunnelSitesAreResolvedAgainWhileConnected()
    {
        var tunnel = new MockBroker();
        var client = new VpnController(new TestSecrets(), tunnel, new HttpClient(new MockApi()))
        {
            LiveExclusions = true, FirstExclusionCheck = TimeSpan.Zero, ExclusionRefresh = TimeSpan.Zero,
        };
        string[] resolved = ["10.0.0.0/8", "93.184.216.34/32"];
        client.Exclusions = _ => Task.FromResult(resolved);
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        await client.ConnectAsync(ServerId, default);
        Assert.Equal(VpnStage.Connected, client.Current.Stage);

        // Same addresses: nothing is sent.
        await client.TickAsync(default);
        Assert.DoesNotContain(tunnel.Requests, r => r.Action == "exclude");

        // The site moved: the running tunnel gets the new address, old ones stay.
        resolved = ["10.0.0.0/8", "93.184.216.41/32"];
        var ups = tunnel.Requests.Count(r => r.Action == "up");
        await client.TickAsync(default);
        Assert.Equal(new[] { "10.0.0.0/8", "93.184.216.34/32", "93.184.216.41/32" },
            tunnel.Requests.Last(r => r.Action == "exclude").Exclusions);
        Assert.Equal(ups, tunnel.Requests.Count(r => r.Action == "up"));

        // The broker cannot route it outside the tunnel: the tunnel is rebuilt with the new list.
        tunnel.RebuildOnExclude = true;
        resolved = ["10.0.0.0/8", "93.184.216.42/32"];
        await client.TickAsync(default);
        Assert.Equal(ups + 1, tunnel.Requests.Count(r => r.Action == "up"));
        Assert.Equal(new[] { "10.0.0.0/8", "93.184.216.42/32" }, tunnel.Requests.Last(r => r.Action == "up").Exclusions);
        Assert.Equal(VpnStage.Connected, client.Current.Stage);
    }

    [Fact]
    public async Task FullServerIsExplainedAndNotRetried()
    {
        var tunnel = new MockBroker();
        var client = new VpnController(new TestSecrets(), tunnel, new HttpClient(new FullServer()));
        await client.LoginAsync("https://api.vpn.test", "member", "test", default);
        await client.ConnectAsync(ServerId, default);
        Assert.Contains("заполнен", client.Current.Message);
        Assert.Null(client.Current.RetryAt);
        Assert.DoesNotContain(tunnel.Requests, request => request.Action == "up");
    }

    private sealed class FullServer : HttpMessageHandler
    {
        private readonly MockApi api = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.AbsolutePath.EndsWith("/provision")
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { detail = "server_full" }) })
                : new HttpMessageInvoker(api).SendAsync(request, ct);
    }

    private sealed class MockBroker : ILocalBroker
    {
        public List<BrokerRequest> Requests { get; } = [];
        public int FailUps;
        public bool RebuildOnExclude;
        public Task SendAsync(BrokerRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (request.Action == "exclude" && RebuildOnExclude) throw new IOException("broker_exclusions_rebuild");
            if (request.Action == "up" && FailUps > 0)
            {
                FailUps--;
                throw new IOException("broker_windows_no_handshake");
            }
            if (request.Lease?.ServerId == Alternative) throw new IOException("broker_no_handshake");
            return Task.CompletedTask;
        }
    }

    private sealed class TestSecrets : ISecretStore
    {
        private readonly Dictionary<string, string?> values = [];
        public string? Get(string name) => values.GetValueOrDefault(name);
        public void Set(string name, string? value) => values[name] = value;
    }

    private sealed class MockApi : HttpMessageHandler
    {
        public string wireKey = Lease().ServerPublicKey;
        public string Endpoint = "lt.vpn.test:51820";
        public bool FailHeartbeatOnce, FailHeartbeatTwice, DenyValidation, AlternativeListed, NoServers, ApiDown;
        private int sessions;
        public string Status = "active";
        public List<(string Path, bool Authorized)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((path, request.Headers.Authorization?.Parameter == "access"));
            if (ApiDown) throw new HttpRequestException("api_unreachable");
            if (path.EndsWith("/heartbeat") && FailHeartbeatOnce)
            {
                if (FailHeartbeatTwice) FailHeartbeatTwice = false;
                else FailHeartbeatOnce = false;
                throw new HttpRequestException();
            }
            if (path.EndsWith("/validate") && DenyValidation)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                    { Content = JsonContent.Create(new { detail = "peer_unavailable" }) });
            var lease = Lease(Endpoint) with { ServerPublicKey = wireKey };
            if (path.EndsWith("/client-session") && AlternativeListed && ++sessions == 2)
                lease = lease with { ServerId = Alternative };
            object payload = path switch
            {
                "/api/auth/login" => new { AccessToken = "access", RefreshToken = "refresh" },
                "/api/me" => new Account(AccountId, "test-member"),
                "/api/me/subscription" => new VpnSubscription(Status, DateTimeOffset.UtcNow.AddDays(1)),
                "/api/servers" when NoServers => Array.Empty<VpnNode>(),
                "/api/servers" when AlternativeListed => new VpnNode[] {
                    new(ServerId, "Same", "FI", "Helsinki", "online"),
                    new(Alternative, "Same", "FI", "Helsinki", "online") },
                "/api/servers" => new VpnNode[] { new(ServerId, "Test", "LT", "Vilnius", "online", ConnectedUsers: 0) },
                "/api/devices/register" => new ClientDevice(DeviceId, "Test", null),
                var provision when provision.EndsWith("/provision") => new { ClientSessionToken = "once" },
                "/api/config/client-session" => request.Headers.Contains("X-Client-Session") ? lease : throw new InvalidOperationException(),
                "/api/connections/validate" or "/api/connections/heartbeat" when Status == "active" => new Heartbeat(Endpoint, lease.ServerPublicKey, lease.LeaseExpiresAt),
                "/api/connections/heartbeat" => new { Detail = "vip_expired" },
                _ => new { }
            };
            var statusCode = path == "/api/connections/heartbeat" && Status != "active" ? HttpStatusCode.Forbidden : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = JsonContent.Create(payload, options: WireContract.Json),
            });
        }
    }
}
