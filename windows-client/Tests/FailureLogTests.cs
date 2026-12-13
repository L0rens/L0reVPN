using LoreVpn.App;
using LoreVpn.Core;
using System.Net;
using System.Security.Authentication;
using Xunit;

namespace LoreVpn.Tests;

public sealed class FailureLogTests
{
    [Fact]
    public void PreservesOnlySafeCodesAndRotates()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "failures.log");
            const string sensitive = "user@192.0.2.1\ntoken=PRIVATE";
            FailureLog.Append(path, FailureStage.Validate, new HttpRequestException(sensitive,
                new AuthenticationException(sensitive)), ApiRoute.Relay, 2);
            FailureLog.Append(path, FailureStage.Client, new IOException(sensitive), ApiRoute.None, 0);
            FailureLog.Append(path, FailureStage.Api, new ApiFailure(403, sensitive), ApiRoute.Direct, 1);
            var text = File.ReadAllText(path);
            Assert.Equal(3, File.ReadAllLines(path).Length);
            Assert.Contains("stage=Validate route=Relay attempt=2 code=TLS", text);
            Assert.Contains("HTTP_403", text);
            Assert.DoesNotContain("PRIVATE", text);
            Assert.DoesNotContain("192.0.2.1", text);
            File.AppendAllText(path, new string('x', 512 * 1024));
            FailureLog.Append(path, FailureStage.TunnelStart, new IOException("amneziawg_stopped_1_2"), ApiRoute.None, 1);
            Assert.StartsWith(text, File.ReadAllText(path + ".1"));
            Assert.Contains("amneziawg_stopped_1_2", File.ReadAllText(path));
            Assert.Single(File.ReadAllLines(path));
        }
        finally { dir.Delete(true); }
    }

    private sealed class Route(HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal("/api/connections/validate", req.RequestUri!.AbsolutePath);
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    [Theory]
    [InlineData(503, 1)]
    [InlineData(403, 0)]
    public async Task ValidatesWithoutHealthProbeOrAutomaticPostReplay(int status, int fallbackCalls)
    {
        var direct = new Route((HttpStatusCode)status);
        var relay = new Route(HttpStatusCode.OK);
        var origin = new Uri("https://test.invalid/api/");
        using var client = new HttpClient(new TunnelRoutes(origin, (ApiRoute.Direct, direct), (ApiRoute.Relay, relay)));
        using var first = await client.PostAsync(new Uri(origin, "connections/validate"), null);
        Assert.Equal(status, (int)first.StatusCode);
        Assert.Equal(0, relay.Calls);
        using var second = await client.PostAsync(new Uri(origin, "connections/validate"), null);
        Assert.Equal(fallbackCalls, relay.Calls);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync("https://other.invalid/api/connections/validate", null));
        Assert.Equal(2, direct.Calls + relay.Calls);
    }
}
