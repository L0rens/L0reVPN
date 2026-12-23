using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Avalonia.Media.Imaging;

namespace LoreVpn.App;

/// <summary>A desktop executable selected by the user.</summary>
internal sealed record ExcludedProgram(string Path, string Name);

/// <summary>Keep Linux launch profiles separate from former bypass preferences.</summary>
internal static class SplitAppsList
{
    public const int MaxPrograms = 64;
    private static string FilePath => System.IO.Path.Combine(Settings.Data,
        OperatingSystem.IsLinux() ? "vpn-launchers.json" : "split-apps.json");
    private static StringComparer PathsComparer => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static List<ExcludedProgram> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            return (JsonSerializer.Deserialize<ExcludedProgram[]>(File.ReadAllText(FilePath)) ?? [])
                .Where(program => program is not null && Valid(program.Path) && !string.IsNullOrWhiteSpace(program.Name)).DistinctBy(program => program.Path, PathsComparer)
                .Take(MaxPrograms).ToList();
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static void Save(IEnumerable<ExcludedProgram> programs)
    {
        Directory.CreateDirectory(Settings.Data);
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(programs.Take(MaxPrograms).ToArray()));
        File.Move(temporary, FilePath, true);
    }

    public static string[] Paths() => Load().Select(program => program.Path).ToArray();

    public static bool Valid(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length <= 1024 && !path.Any(char.IsControl) &&
        System.IO.Path.IsPathFullyQualified(path) && System.IO.Path.GetFullPath(path) == path &&
        (!OperatingSystem.IsWindows() || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !path.StartsWith(@"\\"));
}

/// <summary>Programs with a window that are open right now, for the "add a program" list.</summary>
internal static class RunningPrograms
{
    private static readonly Dictionary<string, Bitmap?> Icons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> LinuxIgnored = new(StringComparer.Ordinal)
    {
        "bash", "sh", "zsh", "fish", "dash", "Xwayland", "gnome-shell", "plasmashell", "kwin_wayland", "kwin_x11",
        "dbus-daemon", "dbus-broker", "systemd", "pipewire", "wireplumber", "pulseaudio", "xdg-desktop-portal",
        "gnome-session-binary", "ibus-daemon", "at-spi-bus-launcher", "lorevpn", "LoreVpn",
    };

    public static List<ExcludedProgram> List()
    {
        try
        {
            var found = OperatingSystem.IsWindows() ? Windows() : OperatingSystem.IsLinux() ? Linux() : [];
            return found.Where(program => SplitAppsList.Valid(program.Path))
                .DistinctBy(program => program.Path, OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
                .OrderBy(program => program.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }
    }

    public static string DisplayName(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var name = !string.IsNullOrWhiteSpace(info.FileDescription) ? info.FileDescription : info.ProductName;
                if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
            }
            catch (FileNotFoundException) { }
        }
        return System.IO.Path.GetFileNameWithoutExtension(path);
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<ExcludedProgram> Windows()
    {
        var own = Environment.ProcessId;
        var system = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string? path;
                try
                {
                    if (process.Id == own || process.MainWindowHandle == IntPtr.Zero) continue;
                    path = ImagePath(process.Id);
                }
                catch (Exception problem) when (problem is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    continue;
                }
                if (path is null || path.StartsWith(system, StringComparison.OrdinalIgnoreCase)) continue;
                yield return new ExcludedProgram(path, DisplayName(path));
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ImagePath(int processId)
    {
        var handle = OpenProcess(0x1000, false, (uint)processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? buffer.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    private static IEnumerable<ExcludedProgram> Linux()
    {
        var own = Environment.ProcessId.ToString();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            var pid = System.IO.Path.GetFileName(directory);
            if (pid == own || !pid.All(char.IsAsciiDigit)) continue;
            string exe;
            try
            {
                exe = new FileInfo(System.IO.Path.Combine(directory, "exe")).LinkTarget ?? "";
                if (exe.Length == 0 || LinuxIgnored.Contains(System.IO.Path.GetFileName(exe))) continue;
                // Only list executable links visible to the desktop user. Never read process environments.
                if (exe.EndsWith(" (deleted)", StringComparison.Ordinal) || !File.Exists(exe)) continue;
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { continue; }
            if (exe.StartsWith("/usr/lib/", StringComparison.Ordinal) && exe.Contains("/libexec", StringComparison.Ordinal)) continue;
            yield return new ExcludedProgram(exe, Pretty(System.IO.Path.GetFileName(exe)));
        }
    }

    private static string Pretty(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    /// <summary>The program's own icon on Windows; null elsewhere or when it has none.</summary>
    public static Bitmap? Icon(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        lock (Icons)
        {
            if (Icons.TryGetValue(path, out var cached)) return cached;
        }
        Bitmap? bitmap = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is not null)
            {
                using var image = icon.ToBitmap();
                using var stream = new MemoryStream();
                image.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                stream.Position = 0;
                bitmap = new Bitmap(stream);
            }
        }
        catch (Exception problem) when (problem is IOException or ArgumentException or ExternalException or UnauthorizedAccessException) { }
        lock (Icons) Icons[path] = bitmap;
        return bitmap;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
