using LoreVpn.App;
using Xunit;

namespace LoreVpn.Tests;

public sealed class UpdateTransferTests
{
    private sealed class Handler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
            => Task.FromResult(respond(++Calls));
    }

    [Fact]
    public async Task RetriesTruncatedPartWithoutKeepingItsPrefix()
    {
        var handler = new Handler(n =>
        {
            var data = new ByteArrayContent(n == 1 ? new byte[] { 9 } : new byte[] { 1, 2 });
            data.Headers.ContentLength = 2;
            return new HttpResponseMessage { Content = data };
        });
        using var client = new HttpClient(handler);
        Assert.Equal(new byte[] { 1, 2 }, await WindowsUpdater.FetchAsync(client, "part.bin", 2, default));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task EnforcesLimitAndCancellationWithoutRetry()
    {
        var handler = new Handler(_ => new HttpResponseMessage { Content = new ByteArrayContent(new byte[8]) });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsUpdater.FetchAsync(client, "part.bin", 7, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsUpdater.FetchAsync(client, "part.bin", 8, new CancellationToken(true)));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(503, 3)]
    [InlineData(403, 1)]
    public async Task BoundedRetriesOnlyOnTemporaryErrors(int code, int calls)
    {
        var handler = new Handler(_ => new HttpResponseMessage((System.Net.HttpStatusCode)code));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => WindowsUpdater.FetchAsync(client, "part.bin", 10, default));
        Assert.Equal(calls, handler.Calls);
    }
}
