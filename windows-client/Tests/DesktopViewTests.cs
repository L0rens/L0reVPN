using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Themes.Fluent;
using LoreVpn.App;
using LoreVpn.Core;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(LoreVpn.Tests.DesktopTestApp))]

namespace LoreVpn.Tests;

public static class DesktopTestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestTheme>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions());

    public sealed class TestTheme : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());
    }
}

public sealed class DesktopViewTests
{
    [AvaloniaFact]
    public void StartsInTheLocalizedSignInView()
    {
        using var http = new HttpClient();
        var controller = new VpnController(new MemorySecrets(), new NoBroker(), http);
        var window = new MainWindow(controller);
        Assert.Equal("L0reVPN", window.Title);
        Assert.Contains(window.GetLogicalDescendants().OfType<Image>(), image => image.Name == "TaiMascot" && image.Source is not null);
        var fields = window.GetLogicalDescendants().OfType<TextBox>().ToList();
        Assert.Contains(fields, field => field.Watermark == "Логин");
        Assert.Contains(fields, field => field.PasswordChar != '\0');
        Assert.Equal(string.IsNullOrWhiteSpace(Settings.ConfiguredOrigin) ? 3 : 2, fields.Count);
        Assert.Equal("Войти", Assert.Single(window.GetLogicalDescendants().OfType<Button>()).Content);
    }

    private sealed class MemorySecrets : ISecretStore
    {
        public string? Get(string name) => null;
        public void Set(string name, string? value) { }
    }

    private sealed class NoBroker : ILocalBroker
    {
        public Task SendAsync(BrokerRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("The sign-in view does not use a privileged broker.");
    }
}
