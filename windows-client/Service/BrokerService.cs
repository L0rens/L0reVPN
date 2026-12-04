using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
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
    private bool installed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var owner = new SecurityIdentifier(File.ReadAllText(Path.Combine(stateDirectory, "owner.sid")).Trim());
        if (!File.Exists(Path.Combine(executableDirectory, "wireguard.exe")) ||
            !File.Exists(Path.Combine(executableDirectory, "wg.exe")))
            throw new InvalidOperationException("Official WireGuard installation is required.");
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
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(19));
            await tunnelLock.WaitAsync(requestTimeout.Token);
            BrokerResult response;
            try
            {
                switch (request.Action)
                {
                    case "up" when request.Lease is not null && request.PrivateKey is not null:
                        await CreateTunnelAsync(request.Lease, request.PrivateKey, requestTimeout.Token);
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
                response = new BrokerResult(true);
            }
            catch (Exception problem) when (problem is FormatException or IOException or Win32Exception or OperationCanceledException)
            {
                logger.LogWarning("A local WireGuard operation failed");
                response = new BrokerResult(false, "broker_failure");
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
            catch (Exception problem) when (problem is IOException or Win32Exception)
            { logger.LogError("The WireGuard lease expired and teardown will be retried"); }
            finally { tunnelLock.Release(); }
        }
    }

    private string ConfigPath => Path.Combine(stateDirectory, WireContract.InterfaceName + ".conf.dpapi");

    private async Task CreateTunnelAsync(ClientLease lease, string key, CancellationToken ct)
    {
        var config = WireContract.Config(lease, key);
        await RemoveTunnelAsync(ct);
        expiresAt = lease.LeaseExpiresAt;
        await File.WriteAllBytesAsync(ConfigPath, Protect(config), ct);
        installed = true;
        await RunAsync("wireguard.exe", ["/installtunnelservice", ConfigPath], ct);
        var stopwatch = Stopwatch.StartNew();
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            if (await HasHandshakeAsync(lease.ServerPublicKey, ct)) return;
        } while (stopwatch.Elapsed < TimeSpan.FromSeconds(7));
        await RemoveTunnelAsync(ct);
        throw new IOException("wireguard_handshake_timeout");
    }

    private async Task<bool> HasHandshakeAsync(string key, CancellationToken ct)
    {
        try
        {
            var output = await RunAsync("wg.exe", ["show", WireContract.InterfaceName, "latest-handshakes"], ct);
            return output.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Any(parts => parts.Length == 2 && parts[0] == key && long.TryParse(parts[1], out var value) && value > 0);
        }
        catch (IOException) { return false; }
    }

    private async Task RemoveTunnelAsync(CancellationToken ct)
    {
        var wasInstalled = installed;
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

    private async Task<string> RunAsync(string binary, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Path.Combine(executableDirectory, binary))
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("wireguard_launch_failed");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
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
