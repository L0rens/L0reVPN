using LoreVpn.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LoreVpn.Service;

internal static class Program
{
    private static void Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows broker");
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options => options.ServiceName = NamedPipeBroker.ServiceName);
        builder.Services.AddHostedService<BrokerService>();
        builder.Build().Run();
    }
}
