using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using LoreVpn.Core;

namespace LoreVpn.App;

internal static class Program
{
    internal static DesktopInstance? Instance { get; private set; }

    [STAThread]
    private static void Main(string[] args)
    {
        using var instance = new DesktopInstance();
        if (!instance.IsPrimary)
        {
            instance.RequestOpen(args.Contains("--background"));
            return;
        }
        Instance = instance;
        AppBuilder.Configure<LoreApp>()
            .UsePlatformDetect()
            .With(new FontManagerOptions { DefaultFamilyName = "avares://LoreVpn/Fonts#Open Sans" })
            .StartWithClassicDesktopLifetime(args);
    }
}

internal sealed class LoreApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var windows = OperatingSystem.IsWindows();
            if (!windows && !OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            ISecretStore secrets = OperatingSystem.IsWindows() ? new WindowsSecrets() : new LinuxSecrets();
            ILocalBroker broker = windows ? new NamedPipeBroker() : new UnixBroker();
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "lore-amnezia.enabled")))
                broker = new AmneziaBroker();
            using var png = Assembly.GetExecutingAssembly().GetManifestResourceStream("LoreVpn.App.icon.png")
                ?? Assembly.GetExecutingAssembly().GetManifestResourceNames()
                    .Where(name => name.EndsWith(".icon.png", StringComparison.Ordinal))
                    .Select(Assembly.GetExecutingAssembly().GetManifestResourceStream).FirstOrDefault()
                ?? throw new IOException("Application icon missing");
            var icon = new WindowIcon(png);
            var controller = new VpnController(secrets, broker, ApiTransport.CreateClient(
                Settings.ConfiguredOrigin, Settings.ConfiguredRelayIp),
                OperatingSystem.IsWindows() ? (origin, lease) => ApiTransport.CreateTunnelClient(origin, lease, Settings.ConfiguredRelayIp) : null);
            var window = new MainWindow(controller) { Icon = icon };
            desktop.MainWindow = window;
            ConfigureTray(desktop, window, icon, controller);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void ConfigureTray(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window, WindowIcon icon, VpnController controller)
    {
        var tray = new TrayIcon { Icon = icon, ToolTipText = "L0reVPN", IsVisible = true };
        var menu = new NativeMenu();
        var show = new NativeMenuItem("Открыть L0reVPN");
        var toggle = new NativeMenuItem("Подключиться");
        var exit = new NativeMenuItem("Выход");
        var exiting = false;
        async Task QuitAsync()
        {
            if (exiting) return;
            exiting = true;
            exit.IsEnabled = false;
            toggle.IsEnabled = false;
            try { await window.ShutdownAsync(); }
            finally { desktop.Shutdown(); }
        }
        void UpdateMenu()
        {
            toggle.Header = window.Connected ? "Отключиться" : "Подключиться";
            toggle.IsEnabled = !exiting && window.CanToggle;
        }
        show.Click += (_, _) => window.RestoreFromTray();
        toggle.Click += async (_, _) =>
        {
            await window.ToggleConnectionAsync();
            if (controller.Current.Stage is VpnStage.Error or VpnStage.ServerUnavailable)
                window.RestoreFromTray();
        };
        exit.Click += async (_, _) => await QuitAsync();
        window.KeyDown += async (_, args) =>
        {
            if (args.Key == Key.Q && args.KeyModifiers == KeyModifiers.Control)
            {
                args.Handled = true;
                await QuitAsync();
            }
        };
        window.TrayMenuChanged += UpdateMenu;
        UpdateMenu();
        menu.Add(show);
        menu.Add(toggle);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(exit);
        tray.Menu = menu;
        tray.Clicked += (_, _) => window.RestoreFromTray();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        controller.Changed += status => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            tray.ToolTipText = status.Stage == VpnStage.Connected ? "L0reVPN · Подключён" : "L0reVPN";
            window.ShowStatusNotice(status.Stage);
        });
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        window.Opened += OnFirstOpen;
        async void OnFirstOpen(object? sender, EventArgs args)
        {
            window.Opened -= OnFirstOpen;
            if (desktop.Args?.Contains("--background") == true)
                await window.HideToTrayAsync();
            Program.Instance?.Listen(() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!exiting) window.RestoreFromTray();
            }));
        }
    }
}
