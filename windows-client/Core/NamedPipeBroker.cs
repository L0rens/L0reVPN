using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LoreVpn.Core;

public sealed class NamedPipeBroker : ILocalBroker, IBrokerWarnings
{
    public const string ServiceName = "L0reVPNBroker";
    private string? warning;

    public string? TakeWarning() => Interlocked.Exchange(ref warning, null);

    public async Task SendAsync(BrokerRequest request, CancellationToken cancellationToken)
    {
        try { warning = (await ExchangeAsync(request, cancellationToken)).Warning; }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
        {
            FailureLog.Write(request.Action switch
            {
                "up" => FailureStage.TunnelStart,
                "down" => FailureStage.TunnelStop,
                _ => FailureStage.Heartbeat
            }, failure);
            throw;
        }
    }

    private static async Task<BrokerResult> ExchangeAsync(BrokerRequest request, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var pipe = new NamedPipeClientStream(".", WireContract.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(2500, linked.Token);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var owner) || owner != ExpectedServiceProcess())
            throw new IOException("invalid_broker_identity");
        linked.CancelAfter(TimeSpan.FromSeconds(50));
        try
        {
            await WireContract.WriteAsync(pipe, request, linked.Token);
            var reply = await WireContract.ReadAsync<BrokerResult>(pipe, linked.Token);
            if (!reply.Ok) throw new IOException(reply.Error ?? "broker_failure");
            return reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("broker_timeout");
        }
    }

    internal static uint ExpectedServiceProcess(string serviceName = ServiceName)
    {
        using var manager = OpenSCManager(null, null, 1);
        if (manager.IsInvalid) throw new IOException("broker_service_query_failed");
        using var service = OpenService(manager, serviceName, 4);
        if (service.IsInvalid ||
            !QueryServiceStatusEx(service, 0, out var status, (uint)Marshal.SizeOf<ServiceStatus>(), out _) ||
            status.State != 4 || status.ProcessId == 0)
            throw new IOException("broker_service_unavailable");
        return status.ProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, State, Accepted, Win32Exit, ServiceExit, Checkpoint, Wait, ProcessId, Flags;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machineName, string? databaseName, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int level, out ServiceStatus status, uint size, out uint needed);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
