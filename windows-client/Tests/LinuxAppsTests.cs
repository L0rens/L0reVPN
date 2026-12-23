using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using LoreVpn.App;
using LoreVpn.Core;
using System.Reflection;
using Xunit;

namespace LoreVpn.Tests;

public sealed partial class DesktopViewTests
{
    [AvaloniaFact]
    public void OnlyModeHasLauncherInsteadOfDomainExclusions()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var http = new HttpClient();
        var controller = new VpnController(new MemorySecrets(), new NoBroker(), http);
        var window = new MainWindow(controller);
        controller.LinuxAppsOnly = true;
        var page = (Control)typeof(MainWindow).GetMethod("DrawSplit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
        var nodes = page.GetLogicalDescendants().ToArray();
        Assert.Contains(nodes.OfType<Button>(), b => b.Name == "LinuxAppsOnly");
        Assert.Contains(nodes.OfType<TextBox>(), t => t.Watermark == "Поиск среди запущенных программ");
        Assert.DoesNotContain(nodes.OfType<TextBox>(), t => t.Watermark == "Например, avito.ru");
        window.Close();
    }

    [Fact]
    public void LauncherDoesNotPassUserPathsToAShell()
    {
        const string path = "/home/user/My Games/a;uname";
        var start = MainWindow.SelectedStart(path);
        Assert.False(start.UseShellExecute);
        Assert.Equal("/usr/local/bin/lorevpn-run", start.FileName);
        Assert.Equal(path, Assert.Single(start.ArgumentList));
    }
}
