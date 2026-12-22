using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using System.Reflection;
using Avalonia.Themes.Fluent;
using LoreVpn.App;
using LoreVpn.Core;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(LoreVpn.Tests.DesktopTestApp))]

namespace LoreVpn.Tests;

public static class DesktopTestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestTheme>()
        .UseSkia()
        .With(new FontManagerOptions { DefaultFamilyName = "avares://LoreVpn/Fonts#Open Sans" })
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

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
        Assert.Equal(1260, window.Width);
        Assert.Equal(window.Width, window.MinWidth);
        Assert.Equal(window.Width, window.MaxWidth);
        Assert.Equal(760, window.Height);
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

    [AvaloniaFact]
    public async Task WorkspaceRendersDashboardAndSettingsWithoutLegacyControls()
    {
        using var http = new HttpClient();
        var window = new MainWindow(new VpnController(new MemorySecrets(), new NoBroker(), http));
        var nodes = Enumerable.Range(1, 3).Select(i => new VpnNode(Guid.NewGuid(),
            $"demo-FR-Paris-0{i}", "France", "Paris", "online", i, "amneziawg") { PingMs = 30+i*4 }).ToArray();
        var now = DateTimeOffset.UtcNow;
        var view = new ClientView(new Account(Guid.NewGuid(), "demo"), new VpnSubscription("active", now.AddDays(180), now.AddDays(-30)),
            nodes, VpnStage.Disconnected);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainWindow).GetField("view", flags)!.SetValue(window, view);
        var directory = Environment.GetEnvironmentVariable("LOREVPN_SCREENSHOTS");
        PageDeck? originalDeck = null;
        TabTrack? originalTrack = null;
        foreach (var page in new[] { "home", "connected", "settings", "home" })
        {
            var current = page == "connected" ? view with { Stage = VpnStage.Connected, ConnectedServer = nodes[0].Id, ConnectedAt = now } : view;
            typeof(MainWindow).GetField("view", flags)!.SetValue(window, current);
            typeof(MainWindow).GetField("screen", flags)!.SetValue(window, page == "connected" ? "home" : page);
            typeof(MainWindow).GetMethod("Draw", flags)!.Invoke(window, null);
            var content = (Control)window.Content!;
            var labels = content.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            var deck = Assert.Single(content.GetLogicalDescendants().OfType<PageDeck>());
            var track = Assert.Single(content.GetLogicalDescendants().OfType<TabTrack>());
            if (originalDeck is not null) Assert.Same(originalDeck, deck);
            if (originalTrack is not null) Assert.Same(originalTrack, track);
            originalDeck = deck; originalTrack = track;
            Assert.Contains("Подключение", labels);
            Assert.Contains("Настройки", labels);
            Assert.DoesNotContain("Светлая", labels);
            Assert.DoesNotContain("Сообщить о проблеме", labels);
            Assert.DoesNotContain("Помощь и данные", labels);
            if (page != "settings")
            {
                Assert.Contains(page == "connected" ? "VPN подключён" : "VPN отключён", labels);
                var atlas = Assert.Single(content.GetLogicalDescendants().OfType<NetworkAtlas>());
                Assert.Equal("NetworkAtlas", atlas.Name);
                Assert.False(atlas.IsHitTestVisible);
                Assert.Single(atlas.Children.OfType<AtlasSurface>());
                Assert.Single(atlas.Children.OfType<AtlasOverlay>());
                Assert.Contains("Paris / Франция", labels);
            }
            else
            {
                Assert.Contains(content.GetLogicalDescendants().OfType<AccentWheel>(), _ => true);
                Assert.Contains(content.GetLogicalDescendants().OfType<IdentitySeal>(), seal => seal.Name == "AccountSeal");
            }
            // Do not open the live MainWindow: its Opened handler starts account
            // restore and the privileged tunnel broker. Render the real controls
            // in a passive host using the synthetic data above instead.
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                window.Content = null;
                var host = new Window { Width = 1260, Height = 760, SystemDecorations = SystemDecorations.None,
                    RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark, Content = content };
                host.Show();
                await Task.Delay(1250);
                using var frame = host.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame!.Save(Path.Combine(directory, page + ".png"));
                host.Content = null;
                host.Close();
                window.Content = content;
            }
        }
    }

    [AvaloniaFact]
    public void PageRevealRemainsActiveAcrossSamePageDataUpdates()
    {
        var deck = new PageDeck(Palette.Dark);
        deck.ShowPage(new TextBlock { Text = "a" }, true, true);
        var curtain = Assert.Single(deck.Children.OfType<RevealCurtain>());
        Assert.True(curtain.Running);
        deck.ShowPage(new TextBlock { Text = "b" }, false, true);
        if (HackerAppearance.Motion) Assert.True(curtain.Running);
        curtain.Finish();
        Assert.False(curtain.Running);
    }

    [AvaloniaFact]
    public void AtlasUsesBundledGeographyAndNeverInventsUnknownCoordinates()
    {
        var node = new VpnNode(Guid.NewGuid(), "demo", "FR", "Paris", "online");
        var paris = AtlasData.Find(node);
        Assert.NotNull(paris);
        Assert.InRange(paris.Value.Latitude, 48.8, 48.9);
        Assert.InRange(paris.Value.Longitude, 2.3, 2.4);
        Assert.Null(AtlasData.Find(node with { City = "UnknownCity999" }));
        Assert.Null(AtlasData.Find(node with { Country = "DE" }));
        var camera = new AtlasCamera();
        camera.Set(node.Id, paris, VpnStage.Connected, false);
        Assert.Equal(3.25, camera.Current(false).Zoom);
        Assert.Equal(paris.Value.Latitude, camera.Current(false).Latitude);
        camera.Set(node.Id, paris, VpnStage.Disconnected, false);
        Assert.Equal(1, camera.Current(false).Zoom);
    }

    [Fact]
    public void AccentAlsoColorsVipAndOnlineIndicators()
    {
        var palette = Palette.Dark.WithAccent(Color.Parse("#DB175A"));
        Assert.Equal(palette.Accent, palette.Good);
        Assert.Equal(palette.AccentSoft, palette.GoodSoft);
        Assert.Equal(palette.AccentStroke, palette.GoodStroke);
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
