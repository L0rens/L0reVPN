using System.Runtime.InteropServices;
using System.Text;

namespace LoreVpn.App;

// Keep the desktop entry as the identity of a launcher. Never replay a
// running process's cmdline: it can include URLs, tokens or child switches.
internal sealed record LinuxLauncher(string Name, string[] Arguments, string? Directory)
{
    internal static IEnumerable<ExcludedProgram> Installed()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        var dirs = Environment.GetEnvironmentVariable("XDG_DATA_DIRS");
        if (string.IsNullOrWhiteSpace(dirs)) dirs = "/usr/local/share:/usr/share";
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var data in dirs.Split(':').Prepend(local).Where(Path.IsPathFullyQualified).Distinct())
        {
            var root = Path.Combine(data, "applications");
            string[] entries;
            try { entries = System.IO.Directory.GetFiles(root, "*.desktop"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in entries)
            {
                if (!names.Add(Path.GetFileName(file)) || !SplitAppsList.Valid(file)) continue;
                var app = Read(file);
                if (app is not null) yield return new(file, app.Name);
            }
        }
    }

    internal static bool IsDesktop(string file) => file.EndsWith(".desktop", StringComparison.Ordinal);

    internal static LinuxLauncher? Read(string file)
    {
        try
        {
            if (new FileInfo(file).Length is <= 0 or > 262144) return null;
            return Parse(File.ReadLines(file), file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    internal static LinuxLauncher? Parse(IEnumerable<string> lines, string file)
    {
        var entry = new Dictionary<string, string>(StringComparer.Ordinal);
        bool inMain = false;
        foreach (var line in lines)
        {
            var value = line.Trim();
            if (value.StartsWith('['))
            {
                if (inMain) break;
                inMain = value == "[Desktop Entry]";
            }
            if (!inMain || value.Length == 0 || value[0] == '#') continue;
            var equal = value.IndexOf('=');
            if (equal > 0) entry.TryAdd(value[..equal].Trim(), value[(equal + 1)..].Trim());
        }
        if (entry.GetValueOrDefault("Type") != "Application" ||
            new[] { "NoDisplay", "Hidden", "Terminal" }.Any(k => entry.GetValueOrDefault(k) == "true") ||
            !entry.TryGetValue("Exec", out var command) || !entry.TryGetValue("Name", out var name) ||
            name.Length == 0 || name.Any(char.IsControl) || command.Length > 8192) return null;
        var tokens = Tokenize(command);
        if (tokens is not { Count: > 0 } || tokens[0].Contains('%')) return null;
        var args = new List<string>();
        foreach (var token in tokens)
        {
            switch (token)
            {
                case "%f": case "%F": case "%u": case "%U": continue;
                case "%c": args.Add(name); break;
                case "%k": args.Add(file); break;
                case "%i":
                    if (entry.TryGetValue("Icon", out var icon) && icon.Length > 0) args.AddRange(["--icon", icon]);
                    break;
                default:
                    if (token.Replace("%%", "").Contains('%')) return null;
                    args.Add(token.Replace("%%", "%"));
                    break;
            }
        }
        if (args.Count == 0 || args[0].Length == 0 || args[0].StartsWith('-') ||
            args[0].Contains('=') || (args[0].Contains('/') && !Path.IsPathFullyQualified(args[0]))) return null;
        // Portal, remote and Flatpak launches can leave the scope. Do not
        // present these as ordinary native launchers.
        if (args.Any(a => Path.GetFileName(a) is "lorevpn" or "LoreVpn" or "lorevpn-run" or "flatpak" or
            "gtk-launch" or "xdg-open" or "systemd-run" or "sh" or "bash" or "zsh" or "fish" || a.StartsWith("steam://", StringComparison.OrdinalIgnoreCase))) return null;
        var cwd = entry.GetValueOrDefault("Path");
        return new(name, args.ToArray(), cwd is not null && Path.IsPathFullyQualified(cwd) ? cwd : null);
    }

    // Only tokenize the Exec field. No shell, substitutions or implicit globbing.
    private static List<string>? Tokenize(string command)
    {
        var result = new List<string>();
        var part = new StringBuilder();
        var quoted = false;
        var started = false;
        for (int i = 0; i < command.Length; ++i)
        {
            char c = command[i];
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (started) result.Add(part.ToString());
                part.Clear();
                started = false;
                continue;
            }
            started = true;
            if (c == '"') { quoted = !quoted; continue; }
            if (c == '\\')
            {
                if (++i == command.Length) return null;
                c = command[i];
                if (c == 's') c = ' ';
                else if (c is not ('\\' or '"' or '$' or '\u0060' or ' ')) return null;
            }
            else if (!quoted && (c is ';' or '|' or '&' or '<' or '>' or '\u0027' or '\u0060')) return null;
            if (char.IsControl(c)) return null;
            part.Append(c);
        }
        if (quoted) return null;
        if (started) result.Add(part.ToString());
        return result;
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();

    internal static bool InScope(string scope)
    {
        var uid = GetUid();
        string file = $"/sys/fs/cgroup/user.slice/user-{uid}.slice/user@{uid}.service/lorevpnapps.slice/{scope}/cgroup.events";
        try { return File.ReadLines(file).Any(line => line == "populated 1"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
