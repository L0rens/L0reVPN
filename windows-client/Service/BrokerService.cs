using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using LoreVpn.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LoreVpn.Service;

internal sealed class BrokerService(ILogger<BrokerService> logger) : BackgroundService
{
    private readonly SemaphoreSlim tunnelLock = new(1, 1);
    private readonly string stateDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "L0reVPN");
    private readonly string executableDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WireGuard");
    private DateTimeOffset expiresAt;
    private readonly SplitTunnelDriver splitApps = new();
    private string? warning;
    private bool installed;
    private bool amneziaInstalled;
    private const string AmneziaService = "AmneziaWGTunnel$l0revpn";
    private const string AmneziaStatusPipe = @"ProtectedPrefix\Administrators\AmneziaWG\" + WireContract.InterfaceName;
    private string RuntimeDirectory => Path.Combine(AppContext.BaseDirectory, "awg-runtime");
    private bool HasAmneziaRuntime => File.Exists(Path.Combine(RuntimeDirectory, "lorevpn-awg-service.exe")) &&
        File.Exists(Path.Combine(RuntimeDirectory, "awg.exe")) && File.Exists(Path.Combine(RuntimeDirectory, "wintun.dll"));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var owner = new SecurityIdentifier(File.ReadAllText(Path.Combine(stateDirectory, "owner.sid")).Trim());
        if (!HasAmneziaRuntime && (!File.Exists(Path.Combine(executableDirectory, "wireguard.exe")) ||
            !File.Exists(Path.Combine(executableDirectory, "wg.exe"))))
            throw new InvalidOperationException("Install the AmneziaWG runtime or official WireGuard.");
        await RemoveTunnelAsync(stoppingToken);
        using var watchdogLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var watchdog = WatchdogAsync(watchdogLifetime.Token);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await using var pipe = CreatePipe(owner);
                await pipe.WaitForConnectionAsync(stoppingToken);
                await HandleAsync(pipe, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            watchdogLifetime.Cancel();
            try { await watchdog; }
            catch (OperationCanceledException) { }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await RemoveTunnelAsync(timeout.Token); }
            catch (Exception problem) when (problem is IOException or OperationCanceledException or Win32Exception)
            { logger.LogError("Could not remove the WireGuard tunnel during broker shutdown"); }
        }
    }

    private static NamedPipeServerStream CreatePipe(SecurityIdentifier owner)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(WireContract.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 8192, 8192, security);
    }

    private async Task HandleAsync(Stream pipe, CancellationToken stoppingToken)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var request = await WireContract.ReadAsync<BrokerRequest>(pipe, requestTimeout.Token);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(48));
            await tunnelLock.WaitAsync(requestTimeout.Token);
            BrokerResult response;
            try
            {
                switch (request.Action)
                {
                    case "up" when request.Lease is not null && request.PrivateKey is not null:
                        await CreateTunnelAsync(request.Lease, request.PrivateKey,
                            SplitTunnel.Validate(request.Exclusions), SplitTunnelDriver.Validate(request.Apps),
                            requestTimeout.Token);
                        break;
                    case "exclude" when request.Exclusions is not null && installed:
                        await ExtendExclusionsAsync(SplitTunnel.Validate(request.Exclusions), requestTimeout.Token);
                        break;
                    case "renew" when request.ExpiresAt is { } expiry && installed:
                        WireContract.ValidateExpiry(expiry);
                        expiresAt = expiry;
                        break;
                    case "down":
                        await RemoveTunnelAsync(requestTimeout.Token);
                        break;
                    default:
                        throw new FormatException("invalid_broker_request");
                }
                response = new BrokerResult(true, Warning: request.Action == "up" ? warning : null);
            }
            catch (Exception problem) when (problem is FormatException or IOException or Win32Exception or OperationCanceledException or InvalidOperationException)
            {
                var code = problem.Message switch
                {
                    "amneziawg_runtime_missing" => "broker_awg_missing",
                    "amneziawg_start_failed" => "broker_awg_start",
                    "amneziawg_status_failed" => "broker_awg_status",
                    _ when problem.Message.StartsWith("amneziawg_stopped_", StringComparison.Ordinal) => problem.Message,
                    "wireguard_handshake_timeout" => "broker_windows_no_handshake",
                    "invalid_lease" => "broker_invalid_lease",
                    "invalid_exclusions" or "invalid_apps" => "broker_invalid_exclusions",
                    "exclusions_rebuild" => "broker_exclusions_rebuild",
                    _ => "broker_failure",
                };
                logger.LogWarning("Local VPN operation failed with code {Code}", code);
                response = new BrokerResult(false, code);
            }
            finally { tunnelLock.Release(); }
            await WireContract.WriteAsync(pipe, response, requestTimeout.Token);
        }
        catch (Exception problem) when (problem is IOException or System.Text.Json.JsonException or OperationCanceledException)
        { logger.LogDebug("The local broker request was closed"); }
    }

    private async Task WatchdogAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(ct))
        {
            await tunnelLock.WaitAsync(ct);
            try
            {
                if (installed && expiresAt <= DateTimeOffset.UtcNow) await RemoveTunnelAsync(ct);
            }
            catch (Exception problem) when (problem is IOException or Win32Exception or InvalidOperationException)
            { logger.LogError("The WireGuard lease expired and teardown will be retried"); }
            finally { tunnelLock.Release(); }
        }
    }

    private string ConfigPath => Path.Combine(stateDirectory, WireContract.InterfaceName + ".conf.dpapi");
    private string AmneziaConfigPath => Path.Combine(stateDirectory, WireContract.InterfaceName + ".awg.dpapi");

    private async Task CreateTunnelAsync(ClientLease lease, string key,
        IReadOnlyList<(IPAddress Network, int Length)> exclusions, IReadOnlyList<string> apps, CancellationToken ct)
    {
        warning = null;
        // Leave room for AWG encapsulation on links where large TLS records stall.
        var mtu = lease.Amnezia is null ? 1376 : 1280;
        // Excluded sites and programs leave through the physical adapter, which the kill-switch would block:
        // with split tunnelling AllowedIPs never holds 0.0.0.0/0 or ::/0, so the service keeps it off.
        var split = exclusions.Count > 0 || apps.Count > 0;
        var config = WireContract.Config(lease, key, useLiteralSslipAddress: true, mtu: mtu, exclusions: exclusions, split: split);
        await RemoveTunnelAsync(ct);
        expiresAt = lease.LeaseExpiresAt;
        splitLease = split ? lease : null;
        tunnelAllowedIps = WireContract.AllowedIps(lease, exclusions: exclusions, split: split);
        tunnelExclusions = exclusions.Select(prefix => $"{prefix.Network}/{prefix.Length}").ToHashSet();
        // Kill-switch: with a host route to the server outside the tunnel, the tunnel can take 0.0.0.0/0 and
        // the AmneziaWG service blocks everything that does not go through it. Without the pinned route the
        // encrypted packets would loop back into the tunnel, so fall back to routing around the server.
        // Split tunnelling needs traffic outside the tunnel, so it runs without the kill-switch.
        if (lease.Amnezia is not null && !split && await PinServerRouteAsync(lease, ct))
        {
            config = WireContract.Config(lease, key, useLiteralSslipAddress: true, mtu: mtu, excludeServer: false);
            tunnelAllowedIps = WireContract.AllowedIps(lease, excludeServer: false);
        }
        if (lease.Amnezia is not null)
        {
            if (!HasAmneziaRuntime) throw new IOException("amneziawg_runtime_missing");
            await File.WriteAllBytesAsync(AmneziaConfigPath, Protect(config), ct);
            amneziaInstalled = installed = true;
            var service = Path.Combine(RuntimeDirectory, "lorevpn-awg-service.exe");
            try
            {
                await ServiceCommandAsync(["create", AmneziaService, "binPath=", "\"" + service + "\"",
                    "start=", "demand", "depend=", "Nsi/TcpIp"], ct);
                await ServiceCommandAsync(["sidtype", AmneziaService, "unrestricted"], ct);
                await ServiceCommandAsync(["start", AmneziaService], ct, TimeSpan.FromSeconds(20));
            }
            catch (Exception problem) when (problem is IOException or Win32Exception)
            {
                throw new IOException("amneziawg_start_failed", problem);
            }
        }
        else
        {
            await File.WriteAllBytesAsync(ConfigPath, Protect(config), ct);
            installed = true;
            await RunAsync("wireguard.exe", ["/installtunnelservice", ConfigPath], ct);
        }
        var stopwatch = Stopwatch.StartNew();
        var statusAvailable = false;
        var statusFailure = "amneziawg_status_failed";
        using var tunnelService = amneziaInstalled ? new ServiceController(AmneziaService) : null;
        using var tunnelHandle = tunnelService?.ServiceHandle;
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            if (tunnelHandle is not null && QueryServiceStatus(tunnelHandle, out var state)
                && state.State == 1) // SERVICE_STOPPED
            {
                logger.LogWarning("AmneziaWG stopped during startup. Windows code {SystemCode}, tunnel code {TunnelCode}",
                    state.Win32ExitCode, state.ServiceExitCode);
                statusFailure = $"amneziawg_stopped_{state.Win32ExitCode}_{state.ServiceExitCode}";
                break;
            }
            try
            {
                if (await HasHandshakeAsync(lease.ServerPublicKey, ct))
                {
                    await SetTunnelDnsAsync(ct);
                    await StartSplitAppsAsync(lease, apps, ct);
                    return;
                }
                statusAvailable = true;
            }
            catch (Exception problem) when (!ct.IsCancellationRequested &&
                problem is IOException or System.TimeoutException or OperationCanceledException or UnauthorizedAccessException)
            {
                // The tunnel service can report Running before it opens its status pipe.
            }
            if (amneziaInstalled && await ReachesTunnelDnsAsync(lease, ct))
            {
                await SetTunnelDnsAsync(ct);
                await StartSplitAppsAsync(lease, apps, ct);
                return;
            }
        } while (stopwatch.Elapsed < TimeSpan.FromSeconds(14));
        var unavailable = amneziaInstalled && !statusAvailable;
        if (unavailable)
        {
            using var service = new ServiceController(AmneziaService);
            try { logger.LogWarning("AmneziaWG status and tunnel DNS probes failed. Service state: {State}", service.Status); }
            catch (InvalidOperationException) { logger.LogWarning("Could not query the AmneziaWG service state"); }
        }
        tunnelHandle?.Dispose();
        await RemoveTunnelAsync(ct);
        throw new IOException(statusFailure != "amneziawg_status_failed" || unavailable
            ? statusFailure : "wireguard_handshake_timeout");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, State, Accepted, Win32ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(SafeHandle service, out ServiceStatus status);

    private static async Task<bool> ReachesTunnelDnsAsync(ClientLease lease, CancellationToken ct)
    {
        var source = IPAddress.Parse(lease.Addresses[0].Split('/')[0]);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            using var socket = await TunnelSocket.ConnectAsync(source,
                new IPEndPoint(IPAddress.Parse(lease.Dns[0]), 53), timeout.Token);
            return true;
        }
        catch (Exception problem) when (!ct.IsCancellationRequested &&
            problem is NetworkInformationException or IOException or SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<bool> HasHandshakeAsync(string key, CancellationToken ct)
    {
        if (amneziaInstalled)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var pipe = new NamedPipeClientStream(".", AmneziaStatusPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(1000, timeout.Token);
            await pipe.WriteAsync("get=1\n\n"u8.ToArray(), timeout.Token);
            using var reader = new StreamReader(pipe);
            return await AmneziaStatus.ReadHandshakeAsync(reader, key, timeout.Token);
        }
        var output = await RunAsync("wg.exe", ["show", WireContract.InterfaceName, "latest-handshakes"], ct);
        return output.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Any(parts => parts.Length == 2 && parts[0] == key && long.TryParse(parts[1], out var value) && value > 0);
    }

    private async Task RemoveTunnelAsync(CancellationToken ct)
    {
        var wasInstalled = installed && !amneziaInstalled;
        if (amneziaInstalled || File.Exists(AmneziaConfigPath))
        {
            using var service = new ServiceController(AmneziaService);
            ServiceControllerStatus? status;
            try { status = service.Status; }
            catch (InvalidOperationException failure) when (failure.InnerException is Win32Exception { NativeErrorCode: 1060 })
            { status = null; }
            if (status.HasValue)
            {
                if (status != ServiceControllerStatus.Stopped)
                {
                    if (status != ServiceControllerStatus.StopPending)
                    {
                        try { service.Stop(); }
                        catch (InvalidOperationException failure) when (failure.InnerException is Win32Exception { NativeErrorCode: 1062 })
                        {
                            // The tunnel exited between the status query and Stop.
                        }
                    }
                    try
                    {
                        await Task.Run(() => service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(6)), ct);
                    }
                    catch (System.ServiceProcess.TimeoutException failure)
                    {
                        throw new IOException("amneziawg_stop_timeout", failure);
                    }
                }
                await ServiceCommandAsync(["delete", AmneziaService], ct);
            }
            File.Delete(AmneziaConfigPath);
            amneziaInstalled = false;
        }
        await UnpinServerRouteAsync(ct);
        await RemoveExclusionRoutesAsync(ct);
        splitLease = null;
        splitApps.Stop();
        // A protected configuration can survive a crash before the service starts.
        if (wasInstalled || File.Exists(ConfigPath))
        {
            try { await RunAsync("wireguard.exe", ["/uninstalltunnelservice", WireContract.InterfaceName], ct); }
            catch (IOException)
            {
                if (await IsTunnelUpAsync(ct)) throw;
            }
            File.Delete(ConfigPath);
        }
        installed = false;
    }

    private async Task<bool> IsTunnelUpAsync(CancellationToken ct)
    {
        var output = await RunAsync("wg.exe", ["show", "interfaces"], ct);
        return output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(WireContract.InterfaceName);
    }

    /// <summary>
    /// The embedded amneziawg-windows service never calls SetDNS on the adapter, so Windows kept
    /// asking the LAN router (routed into the tunnel and dropped by the node) and nothing resolved.
    /// Put the tunnel's resolvers on the adapter ourselves; the service's firewall allows exactly these.
    /// </summary>
    private async Task StartSplitAppsAsync(ClientLease lease, IReadOnlyList<string> apps, CancellationToken ct)
    {
        if (apps.Count == 0) return;
        var tunnelV4 = IPAddress.Parse(lease.Addresses[0].Split('/')[0]);
        var tunnelV6 = IPAddress.TryParse(lease.Addresses[1].Split('/')[0], out var v6) ? v6 : null;
        if (WireContract.EndpointAddress(lease.Endpoint) is not { } server)
        {
            warning = "split_apps_driver";
            return;
        }
        warning = await splitApps.StartAsync(apps, tunnelV4, tunnelV6, server, ct);
        if (warning is not null) logger.LogWarning("Split tunnelling for programs is off: {Code}", warning);
    }

    private async Task SetTunnelDnsAsync(CancellationToken ct)
    {
        if (!amneziaInstalled) return;
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        string[][] commands =
        [
            ["interface", "ipv4", "set", "dnsservers", "name=" + WireContract.InterfaceName, "source=static",
                "address=1.1.1.1", "register=none", "validate=no"],
            ["interface", "ipv4", "add", "dnsservers", "name=" + WireContract.InterfaceName,
                "address=1.0.0.1", "index=2", "validate=no"],
            ["interface", "ipv4", "set", "interface", WireContract.InterfaceName, "metric=1"],
        ];
        foreach (var command in commands)
        {
            try { await RunExecutableAsync(netsh, command, ct); }
            catch (IOException) { logger.LogWarning("netsh {Command} failed while setting tunnel DNS", string.Join(' ', command)); }
        }
    }

    private string? pinnedServer;
    private ClientLease? splitLease;
    private string tunnelAllowedIps = "";
    private HashSet<string> tunnelExclusions = [];
    private readonly HashSet<string> routedExclusions = [];

    /// <summary>
    /// Sites in the split-tunnel list change addresses (CDNs, and the resolver inside the tunnel answers
    /// for the node's country), so the app re-resolves them while connected and sends the full list here.
    /// New IPv4 addresses get a host route outside the tunnel through the physical gateway, without
    /// rebuilding the tunnel. When that cannot work (the tunnel runs with the kill-switch, or a tunnel route
    /// is as specific), the app is told to rebuild the tunnel with the new list.
    /// </summary>
    private async Task ExtendExclusionsAsync(IReadOnlyList<(IPAddress Network, int Length)> exclusions, CancellationToken ct)
    {
        var added = exclusions.Where(prefix => prefix.Network.AddressFamily == AddressFamily.InterNetwork)
            .Select(prefix => (prefix.Network, prefix.Length, Text: $"{prefix.Network}/{prefix.Length}"))
            .Where(prefix => !tunnelExclusions.Contains(prefix.Text) && !routedExclusions.Contains(prefix.Text))
            .ToList();
        if (added.Count == 0) return;
        if (splitLease is not { } lease || !amneziaInstalled ||
            routedExclusions.Count + added.Count > SplitTunnel.MaxPrefixes ||
            added.Any(prefix => !SplitTunnel.RoutableOutside(tunnelAllowedIps, prefix.Network, prefix.Length)) ||
            WireContract.EndpointAddress(lease.Endpoint) is not { } server)
            throw new IOException("exclusions_rebuild");
        var list = string.Join(",", added.Select(prefix => $"'{prefix.Text}'"));
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $route = Find-NetRoute -RemoteIPAddress '{{server}}' | Where-Object { $_.NextHop } | Select-Object -First 1
            if (-not $route -or $route.InterfaceAlias -eq '{{WireContract.InterfaceName}}') { exit 3 }
            foreach ($prefix in @({{list}})) {
                Remove-NetRoute -DestinationPrefix $prefix -InterfaceIndex $route.InterfaceIndex -Confirm:$false -ErrorAction SilentlyContinue
                New-NetRoute -DestinationPrefix $prefix -InterfaceIndex $route.InterfaceIndex -NextHop $route.NextHop -RouteMetric 1 -PolicyStore ActiveStore | Out-Null
            }
            """;
        foreach (var prefix in added) routedExclusions.Add(prefix.Text);
        try { await RunExecutableAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", script], ct, TimeSpan.FromSeconds(30)); }
        catch (IOException)
        {
            logger.LogWarning("Could not route {Count} new split-tunnel addresses outside the tunnel", added.Count);
            throw new IOException("exclusions_rebuild");
        }
        logger.LogInformation("Routed {Count} new split-tunnel addresses outside the tunnel", added.Count);
    }

    private async Task RemoveExclusionRoutesAsync(CancellationToken ct)
    {
        if (routedExclusions.Count == 0) return;
        var list = string.Join(",", routedExclusions.Select(prefix => $"'{prefix}'"));
        routedExclusions.Clear();
        try
        {
            await RunExecutableAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-Command",
                $"foreach ($prefix in @({list})) {{ Remove-NetRoute -DestinationPrefix $prefix -Confirm:$false -ErrorAction SilentlyContinue }}"],
                ct, TimeSpan.FromSeconds(30));
        }
        catch (IOException) { logger.LogWarning("Could not remove the split-tunnel routes"); }
    }

    private static string PowerShell => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>Adds a temporary (ActiveStore) /32 route to the server through the current physical gateway.</summary>
    private async Task<bool> PinServerRouteAsync(ClientLease lease, CancellationToken ct)
    {
        if (WireContract.EndpointAddress(lease.Endpoint) is not { } server) return false;
        var ip = server.ToString();
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $route = Find-NetRoute -RemoteIPAddress '{{ip}}' | Where-Object { $_.NextHop } | Select-Object -First 1
            if (-not $route -or $route.InterfaceAlias -eq '{{WireContract.InterfaceName}}') { exit 3 }
            Remove-NetRoute -DestinationPrefix '{{ip}}/32' -Confirm:$false -ErrorAction SilentlyContinue
            New-NetRoute -DestinationPrefix '{{ip}}/32' -InterfaceIndex $route.InterfaceIndex -NextHop $route.NextHop -RouteMetric 1 -PolicyStore ActiveStore | Out-Null
            """;
        try
        {
            await RunExecutableAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", script], ct, TimeSpan.FromSeconds(20));
            pinnedServer = ip;
            return true;
        }
        catch (IOException)
        {
            logger.LogWarning("Could not pin a route to {Server}; the tunnel runs without the kill-switch", ip);
            return false;
        }
    }

    private async Task UnpinServerRouteAsync(CancellationToken ct)
    {
        if (pinnedServer is not { } ip) return;
        pinnedServer = null;
        try
        {
            await RunExecutableAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-Command",
                $"Remove-NetRoute -DestinationPrefix '{ip}/32' -Confirm:$false -ErrorAction SilentlyContinue"], ct,
                TimeSpan.FromSeconds(20));
        }
        catch (IOException) { logger.LogWarning("Could not remove the pinned route to {Server}", ip); }
    }

    private Task<string> RunAsync(string binary, string[] args, CancellationToken ct) =>
        RunExecutableAsync(Path.Combine(executableDirectory, binary), args, ct);

    private static Task<string> ServiceCommandAsync(string[] args, CancellationToken ct, TimeSpan? commandTimeout = null) =>
        RunExecutableAsync(Path.Combine(Environment.SystemDirectory, "sc.exe"), args, ct, commandTimeout);

    private static async Task<string> RunExecutableAsync(string executable, string[] args, CancellationToken ct,
        TimeSpan? commandTimeout = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("wireguard_launch_failed");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(commandTimeout ?? TimeSpan.FromSeconds(7));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            if (process.ExitCode != 0) throw new IOException("wireguard_command_failed");
            return await output;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill(true);
            throw new IOException("wireguard_command_timeout");
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    private static byte[] Protect(string config)
    {
        var bytes = Encoding.UTF8.GetBytes(config);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = bytes.Length, Data = pin.AddrOfPinnedObject() };
            if (!CryptProtectData(ref input, WireContract.InterfaceName, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero, 1, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var protectedBytes = new byte[output.Size];
                Marshal.Copy(output.Data, protectedBytes, 0, output.Size);
                return protectedBytes;
            }
            finally { LocalFree(output.Data); }
        }
        finally
        {
            Array.Clear(bytes);
            pin.Free();
        }
    }
}
