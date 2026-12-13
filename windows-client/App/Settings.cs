using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using LoreVpn.Core;
using Microsoft.Win32;

namespace LoreVpn.App;

internal static class Settings
{
    internal static string Data { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "L0reVPN");

    internal static string ConfiguredOrigin =>
        BuildSetting("L0reVpn.ApiUrl");

    internal static string ConfiguredRelayIp =>
        BuildSetting("L0reVpn.ApiRelayIp");

    private static string BuildSetting(string key) =>
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => metadata.Key == key)?.Value ?? "";

    internal static string Origin => !string.IsNullOrWhiteSpace(ConfiguredOrigin) ? ConfiguredOrigin :
        File.Exists(Path.Combine(Data, "origin")) ? File.ReadAllText(Path.Combine(Data, "origin")) : "";

    internal static void SaveOrigin(string value)
    {
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "origin"), value);
    }

    private static string LinuxStartup => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "autostart", "lorevpn.desktop");

    internal static bool LinuxAutoStartEnabled => File.Exists(LinuxStartup);

    internal static void LinuxAutoStart(bool enabled)
    {
        if (!enabled)
        {
            File.Delete(LinuxStartup);
            return;
        }
        var executable = Environment.ProcessPath ?? throw new IOException("Application path unavailable");
        executable = executable.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("$", "\\$").Replace("`", "\\`").Replace("%", "%%");
        Directory.CreateDirectory(Path.GetDirectoryName(LinuxStartup)!);
        File.WriteAllText(LinuxStartup, $"[Desktop Entry]\nType=Application\nName=L0reVPN\nExec=\"{executable}\"\n");
    }

    [SupportedOSPlatform("windows")]
    internal static void AutoStart(bool enabled)
    {
        using var entry = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled)
        {
            var executable = Environment.ProcessPath ?? throw new IOException("Application path unavailable");
            entry.SetValue("L0reVPN", $"\"{executable}\" --background");
        }
        else entry.DeleteValue("L0reVPN", false);
    }

    [SupportedOSPlatform("windows")]
    internal static bool AutoStartEnabled()
    {
        using var entry = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        return entry?.GetValue("L0reVPN") is string;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsSecrets : ISecretStore
{
    private static string PathFor(string name) =>
        Path.Combine(Settings.Data, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))) + ".dpapi");

    public string? Get(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) return null;
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
    }

    public void Set(string name, string? value)
    {
        var path = PathFor(name);
        if (value is null)
        {
            File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Settings.Data);
        var temporary = path + ".tmp";
        var plaintext = Encoding.UTF8.GetBytes(value);
        try
        {
            File.WriteAllBytes(temporary, ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser));
            File.Move(temporary, path, true);
        }
        finally
        {
            Array.Clear(plaintext);
            File.Delete(temporary);
        }
    }
}
