using System.ComponentModel;
using System.Diagnostics;

namespace LoreVpn.App;

internal static class LinuxTray
{
    public static async Task<bool> IsAvailableAsync()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/gdbus")) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(850));
        var request = new ProcessStartInfo("/usr/bin/gdbus")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[]
        {
            "call", "--session", "--dest", "org.freedesktop.DBus", "--object-path", "/org/freedesktop/DBus",
            "--method", "org.freedesktop.DBus.NameHasOwner", "org.kde.StatusNotifierWatcher",
        })
            request.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(request);
            if (process is null) return false;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                return process.ExitCode == 0 && (await output).Trim() == "(true,)";
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                return false;
            }
        }
        catch (Win32Exception) { return false; }
    }
}
