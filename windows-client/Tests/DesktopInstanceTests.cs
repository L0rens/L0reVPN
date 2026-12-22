using LoreVpn.App;
using Xunit;

namespace LoreVpn.Tests;

public sealed class DesktopInstanceTests
{
    [Fact]
    public async Task RepeatedLaunchRestoresOnlyTheFirstWindowAndReleasesOnExit()
    {
        string name = "L0reVPN.Tests." + Guid.NewGuid().ToString("N");
        using (var first = new DesktopInstance(name))
        {
            Assert.True(first.IsPrimary);
            using var opened = new SemaphoreSlim(0);
            first.Listen(() => opened.Release());
            first.Listen(() => throw new InvalidOperationException("Duplicate listener"));
            using var other = new DesktopInstance(name);
            Assert.False(other.IsPrimary);
            Assert.False(other.RequestOpen(background: true));
            Assert.False(await opened.WaitAsync(100));
            for (var i = 0; i < 3; ++i)
            {
                Assert.True(await Task.Run(() => other.RequestOpen(background: false)));
                Assert.True(await opened.WaitAsync(5000));
            }
        }
        using var restarted = new DesktopInstance(name);
        Assert.True(restarted.IsPrimary);
    }

    [Fact]
    public async Task ConcurrentLaunchesElectOneOwner()
    {
        string name = "L0reVPN.Tests." + Guid.NewGuid().ToString("N");
        var instances = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => new DesktopInstance(name))));
        try { Assert.Single(instances.Where(instance => instance.IsPrimary)); }
        finally { foreach (var instance in instances) instance.Dispose(); }
    }
}
