using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Input;
using Avalonia.VisualTree;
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

public sealed partial class DesktopViewTests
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
        // Keep the passive visual tree attached throughout navigation. Opening the
        // real MainWindow would restore the account and invoke the broker.
        var content = (Control)window.Content!;
        window.Content = null;
        var host = new Window { Width = 1260, Height = 760, SystemDecorations = SystemDecorations.None,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark, Content = content };
        host.Show();
        try
        {
        foreach (var page in new[] { "home", "connected", "settings", "home" })
        {
            var current = page == "connected" ? view with { Stage = VpnStage.Connected, ConnectedServer = nodes[0].Id, ConnectedAt = now } : view;
            typeof(MainWindow).GetField("view", flags)!.SetValue(window, current);
            typeof(MainWindow).GetField("screen", flags)!.SetValue(window, page == "connected" ? "home" : page);
            typeof(MainWindow).GetMethod("Draw", flags)!.Invoke(window, null);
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
            if (page == "settings" && HackerAppearance.Motion)
            {
                var veil = Assert.Single(deck.Children.OfType<PageVeil>());
                Assert.True(veil.Running);
                await Task.Delay(80);
                using var transitionFrame = host.CaptureRenderedFrame();
                Assert.NotNull(transitionFrame);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                    transitionFrame!.Save(Path.Combine(directory, "transition.png"));
                }
            }
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                await Task.Delay(1250);
                using var frame = host.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame!.Save(Path.Combine(directory, page + ".png"));
            }
        }
        }
        finally { host.Content = null; host.Close(); window.Content = content; }
    }

    [AvaloniaFact]
    public async Task NavigationRespondsToRealPointerClicksAfterBusyAccountRestore()
    {
        using var http = new HttpClient();
        var window = new MainWindow(new VpnController(new MemorySecrets(), new NoBroker(), http));
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var view = new ClientView(new Account(Guid.NewGuid(), "demo"),
            new VpnSubscription("active", DateTimeOffset.UtcNow.AddDays(30), DateTimeOffset.UtcNow.AddDays(-1)),
            new[] { new VpnNode(Guid.NewGuid(), "demo-FR-Paris", "FR", "Paris", "online") },
            VpnStage.Disconnected);
        var busy = typeof(MainWindow).GetField("busy", flags)!;
        var screen = typeof(MainWindow).GetField("screen", flags)!;
        var draw = typeof(MainWindow).GetMethod("Draw", flags)!;
        typeof(MainWindow).GetField("view", flags)!.SetValue(window, view);
        busy.SetValue(window, true);
        draw.Invoke(window, null);
        var content = (Control)window.Content!;
        window.Content = null;
        var host = new Window { Width = 1260, Height = 760, SystemDecorations = SystemDecorations.None,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark, Content = content };
        host.Show();
        try
        {
            busy.SetValue(window, false);
            draw.Invoke(window, null);
            await Task.Delay(100);
            foreach (var target in new[] { "settings", "split", "home", "settings" })
            {
                var tab = Assert.Single(content.GetLogicalDescendants().OfType<Button>().Where(b => b.Name == "WorkspaceTab_" + target));
                Assert.True(tab.IsEnabled);
                var center = tab.TranslatePoint(new Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), host);
                Assert.NotNull(center);
                host.MouseMove(center.Value);
                host.MouseDown(center.Value, MouseButton.Left);
                host.MouseUp(center.Value, MouseButton.Left);
                await Task.Delay(80);
                Assert.Equal(target, screen.GetValue(window));
                var labels = content.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                if (target == "settings") Assert.Contains("Аккаунт", labels);
                if (target == "split")
                {
                    Assert.DoesNotContain("ОТКРЫТЫЕ ПРОГРАММЫ", labels);
                    Assert.Contains(labels, t => t?.StartsWith("САЙТЫ / ") == true);
                    Assert.Contains(content.GetLogicalDescendants().OfType<TextBox>(),
                        field => field.Watermark == "Например, avito.ru");
                }
                if (target == "home") Assert.Contains("VPN отключён", labels);
            }
        }
        finally { host.Content = null; host.Close(); window.Content = content; }
    }

    [AvaloniaFact]
    public async Task StaticAtlasDoesNotChangeWhenPointerMovesOverIt()
    {
        var node = new VpnNode(Guid.NewGuid(), "demo", "LV", "Riga", "online");
        var atlas = new NetworkAtlas(Palette.Dark, new AtlasCamera(), node, new[] { node }, VpnStage.Disconnected, false);
        var host = new Window { Width = 640, Height = 360, SystemDecorations = SystemDecorations.None, Content = atlas };
        host.Show();
        try
        {
            await Task.Delay(100);
            using var before = host.CaptureRenderedFrame();
            Assert.NotNull(before);
            using var a = new MemoryStream();
            before!.Save(a);
            host.MouseMove(new Point(120, 80));
            host.MouseMove(new Point(420, 180));
            await Task.Delay(800);
            using var after = host.CaptureRenderedFrame();
            Assert.NotNull(after);
            using var b = new MemoryStream();
            after!.Save(b);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(a.ToArray()), System.Security.Cryptography.SHA256.HashData(b.ToArray()));
        }
        finally { host.Close(); }
    }

    [AvaloniaFact]
    public void PageRevealRemainsActiveAcrossSamePageDataUpdates()
    {
        var deck = new PageDeck(Palette.Dark);
        deck.ShowPage(new TextBlock { Text = "a" }, true);
        var veil = Assert.Single(deck.Children.OfType<PageVeil>());
        Assert.Equal(HackerAppearance.Motion, veil.Running);
        deck.ShowPage(new TextBlock { Text = "b" }, false);
        if (HackerAppearance.Motion) Assert.True(veil.Running);
        veil.Finish();
        Assert.False(veil.Running);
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
        var riga = AtlasData.Find(node with { Country = "LV", City = "Riga" });
        Assert.NotNull(riga);
        Assert.InRange(riga.Value.Latitude, 56.9, 57.1);
        Assert.InRange(riga.Value.Longitude, 24.0, 24.2);
        var camera = new AtlasCamera();
        camera.Set(node.Id, paris, VpnStage.Connected, false);
        Assert.Equal(3.25, camera.Current(false).Zoom);
        Assert.Equal(paris.Value.Latitude, camera.Current(false).Latitude);
        camera.Set(node.Id, paris, VpnStage.Disconnected, false);
        Assert.Equal(1, camera.Current(false).Zoom);
    }

    [AvaloniaFact]
    public void AccountEyeAndCountryShieldsFollowAccent()
    {
        foreach (var color in new[] { Color.Parse("#9DFB68"), Color.Parse("#DB175A"), Color.Parse("#53D1FF") })
        {
            var seal = new IdentitySeal(color);
            Assert.Equal(color, seal.Accent);
            Assert.False(seal.IsHitTestVisible);
            Assert.Equal(112*54/2, IdentitySeal.ReadMask().Length);
            foreach (var country in new[] { "FR", "RO", "LV", "FI", "JP" })
            {
                var badge = new CountrySeal(country,color);
                Assert.Equal(country,badge.Code);
                Assert.NotNull(badge.FlagSource);
                Assert.Equal(color,badge.Accent);
                Assert.False(badge.IsHitTestVisible);
            }
        }
    }

    [AvaloniaFact]
    public void FlagArtworkIsBundledAndMappedByCountry()
    {
        Assert.Equal(760, CountrySeal.AtlasSize.Width);
        Assert.Equal(416, CountrySeal.AtlasSize.Height);
        var lv = new CountrySeal("LV", Colors.White);
        Assert.Equal(lv.FlagSource, new CountrySeal("Латвия", Colors.Red).FlagSource);
        Assert.Equal(lv.FlagSource, new CountrySeal("Latvia", Colors.Blue).FlagSource);
        Assert.NotEqual(lv.FlagSource, new CountrySeal("FI", Colors.White).FlagSource);
        Assert.Null(new CountrySeal("ZZ", Colors.White).FlagSource);
        Assert.Null(new CountrySeal("Atlantis", Colors.White).FlagSource);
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
