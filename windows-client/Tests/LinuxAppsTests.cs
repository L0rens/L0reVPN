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
        Assert.Contains(nodes.OfType<TextBox>(), t => t.Watermark == "Найти приложение по названию или пути");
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

    [Fact]
    public void DesktopLauncherPreservesAppAndProfileWithoutPassingUrls()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var folder = new TempLaunchFolder();
        var path = Path.Combine(folder.Root, "Test app.desktop");
        File.WriteAllText(path, """
            [Desktop Entry]
            Type=Application
            Name=Discord
            Exec=/usr/bin/electron "/opt/Discord app/app.asar" --foo %% %U
            Path=/tmp
            [Desktop Action Other]
            Exec=/bin/false
            """);
        var start = MainWindow.SelectedStart(path);
        Assert.False(start.UseShellExecute);
        Assert.Equal("/usr/local/bin/lorevpn-run", start.FileName);
        Assert.Equal("/tmp", start.WorkingDirectory);
        Assert.Equal(new[] { "/usr/bin/electron", "/opt/Discord app/app.asar", "--foo", "%" }, start.ArgumentList);
    }

    [Fact]
    public void LauncherExpandsMetadataAsIndividualArguments()
    {
        const string file = "/tmp/My browser.desktop";
        var app = LinuxLauncher.Parse(["[Desktop Entry]", "Type=Application", "Name=My Browser", "Icon=test",
            "Exec=browser %i %c %k %f %F %u %U"], file);
        Assert.NotNull(app);
        Assert.Equal(new[] { "browser", "--icon", "test", "My Browser", file }, app.Arguments);
    }

    [Theory]
    [InlineData("flatpak run example.App")]
    [InlineData("sh -c whoami")]
    [InlineData("env X=1 /usr/bin/systemd-run myapp")]
    [InlineData("browser \"unfinished")]
    [InlineData("myapp %x")]
    [InlineData("xdg-open https://example.com")]
    [InlineData("app ; other")]
    [InlineData("app\nNoDisplay=true")]
    [InlineData("app\nTerminal=true")]
    public void RejectsUnsupportedOrIndirectLaunchers(string exec)
    {
        var entry = "[Desktop Entry]\nType=Application\nName=App\nExec=" + exec;
        Assert.Null(LinuxLauncher.Parse(entry.Split('\n'), "/tmp/app.desktop"));
    }

    private sealed class TempLaunchFolder : IDisposable
    {
        public readonly string Root = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Root, true);
    }
}
