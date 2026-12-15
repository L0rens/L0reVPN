using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LoreVpn.App;
using Xunit;

namespace LoreVpn.Tests;

public sealed class ApiEndpointsTests
{
    private static readonly Uri Api = new("https://vpn.test/api/");

    [Fact]
    public void ParsesAddressListsAndSkipsPrivateOnes()
    {
        var addresses = ApiEndpoints.Parse("104.143.207.93, 2605:e440:17::20; 10.0.0.1 | 192.168.1.1 fe80::1 nonsense 104.143.207.93");
        Assert.Equal(new[] { IPAddress.Parse("104.143.207.93"), IPAddress.Parse("2605:e440:17::20") }, addresses);
        Assert.Empty(ApiEndpoints.Parse(null));
        Assert.Empty(ApiEndpoints.Parse("127.0.0.1, 100.64.0.1, fd00::1"));
    }

    [Fact]
    public void AcceptsOnlySignedListsForTheSameHost()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var list = Sign(key, "vpn.test", 7, ["104.143.207.93", "2605:e440:17::20"]);
        var verified = ApiEndpoints.Verify(list, "VPN.test", publicKey);
        Assert.Equal(7, verified?.Serial);
        Assert.Equal(2, verified?.Addresses.Length);

        Assert.Null(ApiEndpoints.Verify(list, "other.test", publicKey));
        using var forged = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<InvalidDataException>(() =>
            ApiEndpoints.Verify(Sign(forged, "vpn.test", 8, ["1.2.3.4"]), "vpn.test", publicKey));
        Assert.Throws<InvalidDataException>(() =>
            ApiEndpoints.Verify(Sign(key, "vpn.test", 9, ["10.0.0.1"]), "vpn.test", publicKey));
        Assert.Throws<InvalidDataException>(() =>
            ApiEndpoints.Verify(Sign(key, "vpn.test", 0, ["1.2.3.4"]), "vpn.test", publicKey));
    }

    [Fact]
    public async Task UsesAKnownAddressWhenDnsPointsNowhere()
    {
        // DNS still names the old server: that route times out, the known address answers.
        var dns = new Route(fail: true);
        var pinned = new Dictionary<IPAddress, Route>();
        var known = new[] { IPAddress.Parse("203.0.113.10") };
        using var client = new HttpClient(new ApiRoutes(Api, [dns], () => known, address =>
        {
            var route = new Route(fail: false);
            pinned[address] = route;
            return route;
        }));
        using var response = await client.PostAsync(new Uri(Api, "auth/login"), new StringContent("test"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, dns.PostCount);
        Assert.Equal(1, pinned[known[0]].PostCount);

        // A newly learned address is used without restarting the app.
        pinned[known[0]].Fail = true;
        known = [IPAddress.Parse("203.0.113.20")];
        using var validate = await client.PostAsync(new Uri(Api, "connections/validate"), new StringContent("test"));
        Assert.Equal(HttpStatusCode.OK, validate.StatusCode);
        Assert.Equal(1, pinned[known[0]].PostCount);
    }

    private static byte[] Sign(ECDsa key, string host, long serial, string[] addresses)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { host, serial, addresses });
        var signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            payload = Convert.ToBase64String(payload), signature = Convert.ToBase64String(signature),
        }));
    }

    private sealed class Route(bool fail) : HttpMessageHandler
    {
        internal bool Fail = fail;
        internal int PostCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Fail) throw new HttpRequestException("timeout");
            if (request.Method == HttpMethod.Post) PostCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"ok\"}") });
        }
    }
}
