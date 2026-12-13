using System.Net;
using LoreVpn.App;
using Xunit;

namespace LoreVpn.Tests;

public sealed class ApiTransportTests
{
    private static readonly Uri Api = new("https://vpn.test/api/");

    [Fact]
    public async Task SendsCredentialsOnlyThroughReachableRoute()
    {
        var unavailable = new Route(HttpStatusCode.BadGateway);
        var available = new Route(HttpStatusCode.OK);
        using var client = new HttpClient(new ApiRoutes(Api, unavailable, available));
        using var response = await client.PostAsync(new Uri(Api, "auth/login"), new StringContent("test"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, unavailable.PostCount);
        Assert.Equal(1, available.PostCount);
    }

    [Fact]
    public async Task ReportsFailureWithoutSendingCredentialsWhenAllRoutesFail()
    {
        var unavailable = new Route(HttpStatusCode.BadGateway);
        using var client = new HttpClient(new ApiRoutes(Api, unavailable));
        using var payload = new StringContent("test");
        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(new Uri(Api, "auth/login"), payload));
        Assert.Equal(0, unavailable.PostCount);
    }

    [Fact]
    public async Task TunnelTransitionProbesAgainBeforeSendingValidation()
    {
        var direct = new Route(HttpStatusCode.OK);
        var relay = new Route(HttpStatusCode.BadGateway);
        using var client = new HttpClient(new ApiRoutes(Api, direct, relay));
        using var first = await client.PostAsync(new Uri(Api, "auth/login"), new StringContent("test"));
        direct.Status = HttpStatusCode.BadGateway;
        relay.Status = HttpStatusCode.OK;
        using var second = await client.PostAsync(new Uri(Api, "connections/validate"), new StringContent("test"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, direct.PostCount);
        Assert.Equal(1, relay.PostCount);
    }

    private sealed class Route(HttpStatusCode status) : HttpMessageHandler
    {
        internal HttpStatusCode Status = status;
        internal int PostCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post) PostCount++;
            else Assert.Equal("/healthz", request.RequestUri?.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{\"status\":\"ok\"}") });
        }
    }
}
