using System.Net;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using LoreVpn.Core;

namespace LoreVpn.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args) =>
        AppBuilder.Configure<LoreApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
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
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows client requires Windows.");
            var secrets = new WindowsSecrets();
            using var png = Assembly.GetExecutingAssembly().GetManifestResourceStream("LoreVpn.App.icon.png")
                ?? Assembly.GetExecutingAssembly().GetManifestResourceNames()
                    .Where(name => name.EndsWith(".icon.png", StringComparison.Ordinal))
                    .Select(Assembly.GetExecutingAssembly().GetManifestResourceStream).FirstOrDefault()
                ?? throw new IOException("Application icon missing");
            var icon = new WindowIcon(png);
            var controller = new VpnController(secrets, new NamedPipeBroker(), new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            }) { Timeout = TimeSpan.FromSeconds(9) });
            var window = new MainWindow(controller) { Icon = icon };
            desktop.MainWindow = window;
            var tray = new TrayIcon { Icon = icon, ToolTipText = "L0reVPN", IsVisible = true };
            var menu = new NativeMenu();
            var show = new NativeMenuItem("Открыть L0reVPN");
            var exit = new NativeMenuItem("Выйти");
            show.Click += (_, _) => { window.Show(); window.Activate(); };
            exit.Click += async (_, _) => { await window.ShutdownAsync(); tray.Dispose(); desktop.Shutdown(); };
            menu.Add(show);
            menu.Add(exit);
            tray.Menu = menu;
            tray.Clicked += (_, _) => { window.Show(); window.Activate(); };
            SetTray(tray);
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (desktop.Args?.Contains("--background") == true)
                window.Opened += (_, _) => window.Hide();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void SetTray(TrayIcon tray) => TrayIcon.SetIcons(this, new TrayIcons { tray });
}
