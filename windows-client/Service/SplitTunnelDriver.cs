using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LoreVpn.Service;

/// <summary>
/// Per-program split tunnelling on Windows with Mullvad's open-source, Microsoft-signed split tunnel
/// driver (mullvad-split-tunnel.sys 1.3, GPL-3.0, https://github.com/mullvad/win-split-tunnel), the same
/// driver AmneziaVPN and Mozilla VPN use. Excluded programs (and their child processes) bind to the
/// physical adapter, so their traffic goes past the tunnel.
/// </summary>
internal sealed class SplitTunnelDriver : IDisposable
{
    public const int MaxApps = 64;
    private const string ServiceName = "L0reVpnSplitTunnel";
    private const string DevicePath = @"\\.\MULLVADSPLITTUNNEL";
    private static readonly Guid BaselineSublayer = new("acee1201-05ae-4b88-976f-8e6398bac24c");
    private static readonly Guid DnsSublayer = new("ebaaa1ce-8f03-4e9b-a23e-f5bbca9eacb1");

    private const uint IoctlInitialize = 0x80000004;
    private const uint IoctlRegisterProcesses = 0x8000000C;
    private const uint IoctlRegisterIpAddresses = 0x80000010;
    private const uint IoctlSetConfiguration = 0x80000018;
    private const uint IoctlClearConfiguration = 0x80000023;
    private const uint IoctlGetState = 0x80000024;
    private const uint IoctlReset = 0x8000002F;
    private const int StateStarted = 1, StateInitialized = 2;

    private SafeFileHandle? device;

    public static string DriverFile => Path.Combine(AppContext.BaseDirectory, "split-tunnel", "mullvad-split-tunnel.sys");

    /// <summary>Only absolute paths of existing .exe files get through to the driver.</summary>
    public static IReadOnlyList<string> Validate(IReadOnlyCollection<string>? apps)
    {
        if (apps is null || apps.Count == 0) return [];
        if (apps.Count > MaxApps) throw new FormatException("invalid_apps");
        var result = new List<string>();
        foreach (var app in apps)
        {
            if (string.IsNullOrWhiteSpace(app) || app.Length > 1024 || app.Any(char.IsControl) ||
                !Path.IsPathFullyQualified(app) || !app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                app.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetFullPath(app) != app)
                throw new FormatException("invalid_apps");
            if (File.Exists(app)) result.Add(app);
        }
        return result;
    }

    /// <summary>Starts excluding the programs. Returns a warning code instead of failing the tunnel.</summary>
    public async Task<string?> StartAsync(IReadOnlyList<string> apps, IPAddress tunnelV4, IPAddress? tunnelV6,
        IPAddress server, CancellationToken ct)
    {
        Stop();
        if (apps.Count == 0) return null;
        if (!File.Exists(DriverFile)) return "split_apps_driver";
        try
        {
            if (Conflict()) return "split_apps_conflict";
            EnsureSublayers();
            await EnsureServiceAsync(ct);
            device = Open();
            var state = State(device);
            if (state >= StateInitialized)
            {
                Control(device, IoctlReset, []);
                state = State(device);
            }
            if (state != StateStarted) return "split_apps_driver";
            Control(device, IoctlInitialize, [.. BaselineSublayer.ToByteArray(), .. DnsSublayer.ToByteArray()]);
            Control(device, IoctlRegisterProcesses, ProcessBlob());
            Control(device, IoctlRegisterIpAddresses, AddressBlob(tunnelV4, tunnelV6, server));
            Control(device, IoctlSetConfiguration, ConfigurationBlob(apps));
            return null;
        }
        catch (Exception problem) when (problem is Win32Exception or IOException or InvalidOperationException)
        {
            Stop();
            return "split_apps_driver";
        }
    }

    public void Stop()
    {
        if (device is null) return;
        try
        {
            Control(device, IoctlClearConfiguration, []);
            Control(device, IoctlReset, []);
        }
        catch (Win32Exception) { }
        finally
        {
            device.Dispose();
            device = null;
        }
    }

    public void Dispose() => Stop();

    // Another VPN that loaded the same driver owns the device; using it would break both.
    private static bool Conflict()
    {
        foreach (var other in new[] { "MullvadVPN", "AmneziaVPNSplitTunnel", "MozillaVPNSplitTunnel" })
            if (ServiceState(other) == 4) return true;
        if (ServiceState(ServiceName) == 4) return false;
        using var loaded = CreateFile(DevicePath, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        return !loaded.IsInvalid;
    }

    private static async Task EnsureServiceAsync(CancellationToken ct)
    {
        if (ServiceState(ServiceName) == 0)
            await ScAsync(["create", ServiceName, "type=", "kernel", "start=", "demand", "error=", "normal",
                "binPath=", DriverFile, "DisplayName=", "L0reVPN Split Tunnel"], ct);
        if (ServiceState(ServiceName) != 4) await ScAsync(["start", ServiceName], ct, allow: 1056);
        for (var attempt = 0; attempt < 20 && ServiceState(ServiceName) != 4; attempt++) await Task.Delay(150, ct);
        if (ServiceState(ServiceName) != 4) throw new IOException("split_tunnel_service");
    }

    private static async Task ScAsync(string[] arguments, CancellationToken ct, int allow = 0)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("sc_failed");
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0 && process.ExitCode != allow) throw new IOException("sc_failed");
    }

    /// <summary>0 when missing, otherwise SERVICE_STATUS.dwCurrentState (4 = running).</summary>
    private static uint ServiceState(string name)
    {
        var manager = OpenSCManager(null, null, 1);
        if (manager == IntPtr.Zero) return 0;
        try
        {
            var service = OpenService(manager, name, 4);
            if (service == IntPtr.Zero) return 0;
            try { return QueryServiceStatus(service, out var status) ? status.State : 0; }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private static void EnsureSublayers()
    {
        // A non-dynamic session: the driver must be able to add filters to these sublayers.
        // They live until the next reboot.
        var session = new FwpmSession();
        var status = FwpmEngineOpen0(null, 10, IntPtr.Zero, ref session, out var engine);
        if (status != 0) throw new Win32Exception((int)status);
        try
        {
            AddSublayer(engine, BaselineSublayer, "L0reVPN split tunnel");
            AddSublayer(engine, DnsSublayer, "L0reVPN split tunnel DNS");
        }
        finally { FwpmEngineClose0(engine); }
    }

    private static void AddSublayer(IntPtr engine, Guid key, string name)
    {
        var lookup = key;
        if (FwpmSubLayerGetByKey0(engine, ref lookup, out var existing) == 0)
        {
            FwpmFreeMemory0(ref existing);
            return;
        }
        var sublayer = new FwpmSublayer { Key = key, Name = name, Description = name, Weight = 0xFFFF };
        var status = FwpmSubLayerAdd0(engine, ref sublayer, IntPtr.Zero);
        if (status != 0 && status != 0x80320009) throw new Win32Exception((int)status); // FWP_E_ALREADY_EXISTS
    }

    private static SafeFileHandle Open()
    {
        var handle = CreateFile(DevicePath, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    private static long State(SafeFileHandle handle)
    {
        var output = new byte[8];
        if (!DeviceIoControl(handle, IoctlGetState, null, 0, output, output.Length, out var returned, IntPtr.Zero) || returned == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return BitConverter.ToInt64(output);
    }

    private static void Control(SafeFileHandle handle, uint code, byte[] input)
    {
        if (!DeviceIoControl(handle, code, input.Length == 0 ? null : input, input.Length, null, 0, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // ST_CONFIGURATION_HEADER { SIZE_T NumEntries; SIZE_T TotalLength; } then
    // ST_CONFIGURATION_ENTRY { SIZE_T ImageNameOffset; USHORT ImageNameLength; } (16 bytes on x64), then strings.
    private static byte[] ConfigurationBlob(IReadOnlyList<string> apps)
    {
        var names = apps.Select(DeviceName).OfType<string>().Select(Encoding.Unicode.GetBytes).ToList();
        if (names.Count == 0) throw new IOException("no_valid_apps");
        var total = 16 + 16 * names.Count + names.Sum(name => name.Length);
        var blob = new byte[total];
        BitConverter.TryWriteBytes(blob.AsSpan(0), (long)names.Count);
        BitConverter.TryWriteBytes(blob.AsSpan(8), (long)total);
        var strings = 16 + 16 * names.Count;
        long offset = 0;
        for (var index = 0; index < names.Count; index++)
        {
            var entry = 16 + 16 * index;
            BitConverter.TryWriteBytes(blob.AsSpan(entry), offset);
            BitConverter.TryWriteBytes(blob.AsSpan(entry + 8), (ushort)names[index].Length);
            names[index].CopyTo(blob, strings + offset);
            offset += names[index].Length;
        }
        return blob;
    }

    // ST_PROCESS_DISCOVERY_HEADER, then ST_PROCESS_DISCOVERY_ENTRY { HANDLE Pid; HANDLE ParentPid;
    // SIZE_T ImageNameOffset; USHORT ImageNameLength; } (32 bytes on x64), then device-path strings.
    private static byte[] ProcessBlob()
    {
        var processes = new List<(long Id, long Parent, byte[] Name)>();
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                processes.Add((entry.ProcessId, entry.ParentProcessId, Encoding.Unicode.GetBytes(ImagePath(entry.ProcessId) ?? "")));
        }
        finally { CloseHandle(snapshot); }
        var total = 16 + 32 * processes.Count + processes.Sum(process => process.Name.Length);
        var blob = new byte[total];
        BitConverter.TryWriteBytes(blob.AsSpan(0), (long)processes.Count);
        BitConverter.TryWriteBytes(blob.AsSpan(8), (long)total);
        var strings = 16 + 32 * processes.Count;
        long offset = 0;
        for (var index = 0; index < processes.Count; index++)
        {
            var (id, parent, name) = processes[index];
            var at = 16 + 32 * index;
            BitConverter.TryWriteBytes(blob.AsSpan(at), id);
            BitConverter.TryWriteBytes(blob.AsSpan(at + 8), parent);
            BitConverter.TryWriteBytes(blob.AsSpan(at + 16), name.Length == 0 ? 0L : offset);
            BitConverter.TryWriteBytes(blob.AsSpan(at + 24), (ushort)name.Length);
            name.CopyTo(blob, strings + offset);
            offset += name.Length;
        }
        return blob;
    }

    private static string? ImagePath(uint processId)
    {
        var process = OpenProcess(0x1000, false, processId);
        if (process == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            return K32GetProcessImageFileNameW(process, buffer, buffer.Capacity) > 0 ? buffer.ToString() : null;
        }
        finally { CloseHandle(process); }
    }

    /// <summary>C:\Games\game.exe → \Device\HarddiskVolume3\Games\game.exe, the form the driver matches.</summary>
    private static string? DeviceName(string path)
    {
        var drive = path[..2];
        var buffer = new StringBuilder(1024);
        return QueryDosDeviceW(drive, buffer, buffer.Capacity) == 0 ? null : buffer + path[2..];
    }

    // ST_IP_ADDRESSES { IN_ADDR TunnelIpv4; IN_ADDR InternetIpv4; IN6_ADDR TunnelIpv6; IN6_ADDR InternetIpv6; }
    private static byte[] AddressBlob(IPAddress tunnelV4, IPAddress? tunnelV6, IPAddress server)
    {
        if (GetBestInterface(BitConverter.ToUInt32(server.GetAddressBytes()), out var index) != 0)
            throw new IOException("no_internet_interface");
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(candidate =>
        {
            try { return candidate.GetIPProperties().GetIPv4Properties()?.Index == index; }
            catch (NetworkInformationException) { return false; }
        }) ?? throw new IOException("no_internet_interface");
        var addresses = adapter.GetIPProperties().UnicastAddresses.Select(unicast => unicast.Address).ToList();
        var internetV4 = addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new IOException("no_internet_address");
        var internetV6 = addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetworkV6 &&
            !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal);
        var blob = new byte[40];
        tunnelV4.GetAddressBytes().CopyTo(blob, 0);
        internetV4.GetAddressBytes().CopyTo(blob, 4);
        tunnelV6?.GetAddressBytes().CopyTo(blob, 8);
        internetV6?.GetAddressBytes().CopyTo(blob, 24);
        return blob;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FwpmSession
    {
        public Guid Key;
        public string? Name, Description;
        public uint Flags, TransactionTimeout, ProcessId;
        public IntPtr Sid, UserName;
        public int KernelMode;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FwpmSublayer
    {
        public Guid Key;
        public string? Name, Description;
        public uint Flags;
        public IntPtr ProviderKey;
        public uint ProviderDataSize;
        public IntPtr ProviderData;
        public ushort Weight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { public uint Type, State, Accepted, Win32Exit, ServiceExit, Checkpoint, Wait; }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(string? server, uint authn, IntPtr identity, ref FwpmSession session, out IntPtr engine);
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engine);
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerGetByKey0(IntPtr engine, ref Guid key, out IntPtr sublayer);
    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmSubLayerAdd0(IntPtr engine, ref FwpmSublayer sublayer, IntPtr securityDescriptor);
    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr memory);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize,
        byte[]? output, int outputSize, out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint K32GetProcessImageFileNameW(IntPtr process, StringBuilder name, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string device, StringBuilder target, int size);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("iphlpapi.dll")]
    private static extern int GetBestInterface(uint destination, out int index);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
