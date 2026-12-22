using Avalonia;
using Avalonia.Automation;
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
        Assert.Equal(1080, window.Width);
        Assert.Equal(window.Width, window.MinWidth);
        Assert.Equal(window.Width, window.MaxWidth);
        Assert.Equal(680, window.Height);
        Assert.Equal(window.Height, window.MinHeight);
        Assert.Equal(window.Height, window.MaxHeight);
        Assert.False(window.CanResize);
        Assert.Contains(window.GetLogicalDescendants().OfType<Border>(), border => border.Name == "WindowDragRegion");
        Assert.Equal(SystemDecorations.None, window.SystemDecorations);
        Assert.Contains(window.GetLogicalDescendants().OfType<CipherMark>(), mark => mark.Name == "CipherIdentity");
        Assert.DoesNotContain(window.GetLogicalDescendants().OfType<Image>(), image => image.Name == "TaiMascot");
        var fields = window.GetLogicalDescendants().OfType<TextBox>().ToList();
        Assert.Contains(fields, field => field.Watermark == "Логин");
        Assert.Contains(fields, field => field.PasswordChar != '\0');
        Assert.Equal(string.IsNullOrWhiteSpace(Settings.ConfiguredOrigin) ? 3 : 2, fields.Count);
        var buttons = window.GetLogicalDescendants().OfType<Button>().ToList();
        Assert.Contains(buttons, button => Equals("Войти", button.Content));
        Assert.Contains(buttons, button => AutomationProperties.GetName(button) == "Свернуть");
        Assert.Contains(buttons, button => AutomationProperties.GetName(button) == "Скрыть в трей");
    }

    [AvaloniaFact]
    public void UsesDarkOnlyChromeAndPreservesCountryLabels()
    {
        using var http = new HttpClient();
        var window = new MainWindow(new VpnController(new MemorySecrets(), new NoBroker(), http));
        var names = window.GetLogicalDescendants().OfType<Button>().Select(AutomationProperties.GetName).ToList();
        Assert.DoesNotContain(names, name => name is "Светлая тема" or "Тёмная тема");
        Assert.Equal(Avalonia.Styling.ThemeVariant.Dark, window.RequestedThemeVariant);
        Assert.Equal("Германия", Countries.Name("Germany"));
        Assert.Equal("DE", Countries.Code("Germany"));
        Assert.Equal("АТ", Countries.Code("Атлантида"));
    }

    [AvaloniaFact]
    public void AuthorPageLoadsBundledNoteAndOffersReturnToSettings()
    {
        using var http = new HttpClient();
        var window = new MainWindow(new VpnController(new MemorySecrets(), new NoBroker(), http));
        var page = window.DrawAuthor();
        var controls = page.GetLogicalDescendants().ToList();
        Assert.Contains(controls.OfType<TextBlock>(), block => block.Text == "От автора");
        Assert.Contains(controls.OfType<TextBlock>(), block => block.Text == "— Emptyroom");
        Assert.Contains(controls.OfType<TextBlock>(), block => block.Text?.Contains("Я сделал L0reVPN") == true);
        Assert.Contains(controls.OfType<Button>(), button => Equals("← Настройки", button.Content));
    }

    [Fact]
    public void SubscriptionProgressUsesTheRemainingFractionAndWarnsNearExpiry()
    {
        var start = DateTimeOffset.UtcNow;
        var expiry = start.AddDays(10);
        var halfway = SubscriptionCountdown.Calculate(start.AddDays(5), start, expiry);
        Assert.Equal(0.5, halfway.Fraction);
        Assert.Contains("5 дн.", halfway.Remaining);
        Assert.False(halfway.Warning);
        Assert.False(SubscriptionCountdown.Calculate(expiry.AddDays(-3), start, expiry).Warning);
        Assert.True(SubscriptionCountdown.Calculate(expiry.AddHours(-71), start, expiry).Warning);
        Assert.Equal(0, SubscriptionCountdown.Calculate(expiry.AddMinutes(1), start, expiry).Fraction);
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
