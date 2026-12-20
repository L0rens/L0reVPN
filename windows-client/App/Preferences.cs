using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LoreVpn.Core;

namespace LoreVpn.App;

/// <summary>Sites and addresses the user chose to open past the VPN.</summary>
internal static class SplitTunnelList
{
    private static string FilePath => Path.Combine(Settings.Data, "split-tunnel.json");

    public static List<string> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            var stored = JsonSerializer.Deserialize<string[]>(File.ReadAllText(FilePath)) ?? [];
            return stored.Select(SplitTunnel.Normalize).OfType<string>().Distinct().Take(SplitTunnel.MaxEntries).ToList();
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static void Save(IEnumerable<string> entries)
    {
        Directory.CreateDirectory(Settings.Data);
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(entries.Distinct().Take(SplitTunnel.MaxEntries).ToArray()));
        File.Move(temporary, FilePath, true);
    }

    public static Task<string[]> ResolveAsync(CancellationToken ct) => SplitTunnel.ResolveAsync(Load(), ct);
}

internal static class AutoReconnectSetting
{
    private static string OffMarker => Path.Combine(Settings.Data, "no-autoreconnect");
    public static bool Enabled => !File.Exists(OffMarker);

    public static void Set(bool enabled)
    {
        Directory.CreateDirectory(Settings.Data);
        if (enabled) File.Delete(OffMarker);
        else File.WriteAllText(OffMarker, "");
    }
}

/// <summary>
/// Raises <see cref="Changed"/> when the physical network changes (another Wi-Fi, cable, back online).
/// The VPN's own adapter is ignored, so tunnel start and stop never trigger it.
/// </summary>
internal sealed class NetworkWatch : IDisposable
{
    private readonly Timer debounce;
    private string signature;
    public event Action? Changed;

    public NetworkWatch()
    {
        signature = Signature();
        debounce = new Timer(_ => Check(), null, Timeout.Infinite, Timeout.Infinite);
        NetworkChange.NetworkAddressChanged += OnChange;
        NetworkChange.NetworkAvailabilityChanged += OnAvailability;
    }

    private void OnChange(object? sender, EventArgs args) => debounce.Change(4000, Timeout.Infinite);
    private void OnAvailability(object? sender, NetworkAvailabilityEventArgs args) => debounce.Change(4000, Timeout.Infinite);

    private void Check()
    {
        var now = Signature();
        if (now == signature) return;
        signature = now;
        if (now.Length > 0) Changed?.Invoke();
    }

    internal static string Signature()
    {
        try
        {
            return string.Join(";", NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                    !IsVpnAdapter(adapter))
                // IPv4 only: the tunnel pins its server route to the IPv4 gateway and split tunnelling binds
                // excluded programs to the adapter's IPv4 address. IPv6 gateways and temporary addresses come
                // and go with router advertisements and must not tear a working tunnel down.
                .Select(adapter => (adapter.Id, Properties: adapter.GetIPProperties()))
                .Select(entry => (entry.Id,
                    Gateways: string.Join(",", entry.Properties.GatewayAddresses.Select(gateway => gateway.Address)
                        .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any))
                        .Select(address => address.ToString()).Order()),
                    Addresses: string.Join(",", entry.Properties.UnicastAddresses.Select(unicast => unicast.Address)
                        .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(address => address.ToString()).Order())))
                .Where(entry => entry.Gateways.Length > 0)
                .OrderBy(entry => entry.Id)
                .Select(entry => entry.Id + "=" + entry.Gateways + "@" + entry.Addresses));
        }
        catch (NetworkInformationException) { return ""; }
    }

    internal static bool IsVpnAdapter(NetworkInterface adapter) =>
        adapter.Name == WireContract.InterfaceName ||
        adapter.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
        adapter.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
        adapter.Description.Contains("Amnezia", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnChange;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailability;
        debounce.Dispose();
    }
}

/// <summary>Diagnostics attached to a problem report. No passwords, keys, tokens or the split-tunnel list.</summary>
internal static class ProblemReport
{
    public static async Task<string> BuildAsync(ClientView view, CancellationToken ct)
    {
        var text = new StringBuilder();
        var version = typeof(ProblemReport).Assembly.GetName().Version;
        text.AppendLine($"Приложение: L0reVPN {version?.ToString(3)} ({(OperatingSystem.IsWindows() ? "Windows" : "Linux")})");
        text.AppendLine($"Система: {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}");
        text.AppendLine($"Состояние: {view.Stage}" + (view.Message is { } message ? $" — {message}" : ""));
        var nodes = view.Nodes ?? [];
        string Node(Guid? id) => nodes.FirstOrDefault(node => node.Id == id) is { } node
            ? $"{node.Name} ({node.City}, {node.Country}, {node.Status}, пинг {node.PingMs?.ToString() ?? "—"} мс)" : "—";
        text.AppendLine($"Подключён к: {Node(view.ConnectedServer)}" +
            (view.ConnectedAt is { } since ? $", с {since.ToUniversalTime():HH:mm:ss} UTC" : ""));
        if (view.RetryAt is { } retry) text.AppendLine($"Автоповтор: в {retry.ToUniversalTime():HH:mm:ss} UTC");
        text.AppendLine($"VIP: {view.Subscription?.Status ?? "—"}" +
            (view.Subscription?.ExpiresAt is { } until ? $" до {until.ToUniversalTime():yyyy-MM-dd HH:mm} UTC" : ""));
        var split = SplitTunnelList.Load().Count;
        var programs = SplitAppsList.Load().Count;
        text.AppendLine(split + programs == 0 ? "Раздельный туннель: выключен (kill-switch включён)"
            : $"Раздельный туннель: {programs} программ, {split} сайтов/адресов (kill-switch выключен)");
        text.AppendLine($"Автопереподключение: {(AutoReconnectSetting.Enabled ? "включено" : "выключено")}");
        text.AppendLine($"Серверы: {string.Join(", ", nodes.Select(node => $"{node.Name}={node.Status}/{node.PingMs?.ToString() ?? "—"}"))}");
        text.AppendLine($"Сеть: {Networks()}");
        text.AppendLine();
        text.AppendLine("События этого запуска:");
        foreach (var line in FailureLog.Recent()) text.AppendLine(line);
        if (OperatingSystem.IsWindows() && File.Exists(FailureLog.FilePath))
        {
            text.AppendLine();
            text.AppendLine("Журнал сбоев (последние строки):");
            try
            {
                foreach (var line in File.ReadLines(FailureLog.FilePath).TakeLast(40)) text.AppendLine(line);
            }
            catch (IOException) { text.AppendLine("недоступен"); }
        }
        if (OperatingSystem.IsLinux())
        {
            text.AppendLine();
            text.AppendLine("lorevpn-broker:");
            text.AppendLine(await JournalAsync(ct));
        }
        return text.ToString();
    }

    private static string Networks()
    {
        try
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(adapter => $"{adapter.NetworkInterfaceType}" + (NetworkWatch.IsVpnAdapter(adapter) ? "(VPN)" : "") +
                    (adapter.GetIPProperties().GatewayAddresses.Count > 0 ? "+шлюз" : ""));
            return string.Join(", ", adapters);
        }
        catch (NetworkInformationException) { return "неизвестно"; }
    }

    private static async Task<string> JournalAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var start = new ProcessStartInfo("journalctl")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            foreach (var argument in new[] { "-u", "lorevpn-broker", "-n", "30", "--no-pager", "-o", "short-iso" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new IOException("journalctl");
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return output.Length == 0 ? "нет записей или нет прав на чтение журнала" : output;
        }
        catch (Exception problem) when (problem is IOException or OperationCanceledException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "журнал недоступен";
        }
    }
}
