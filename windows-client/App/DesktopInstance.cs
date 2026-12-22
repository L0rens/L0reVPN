using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace LoreVpn.App;

/// <summary>One desktop UI per OS user. No credentials or arguments cross the pipe.</summary>
internal sealed class DesktopInstance : IDisposable
{
    private readonly Mutex gate;
    private readonly string channel;
    private readonly CancellationTokenSource stop = new();
    private Task? listener;
    public bool IsPrimary { get; }

    public DesktopInstance(string? testName = null)
    {
        var user = Environment.UserDomainName + "/" + Environment.UserName;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user)))[..24];
        channel = testName ?? "L0reVPN.UI." + id;
        // Hold the named handle for the entire desktop lifetime, including time in the tray.
        gate = new Mutex(false, channel + ".gate", out var created);
        IsPrimary = created;
    }

    public bool RequestOpen(bool background)
    {
        if (IsPrimary || background) return false;
        try
        {
            using var client = new NamedPipeClientStream(".", channel, PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            client.Connect(4000);
            client.WriteByte(1);
            return true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            // A busy or exiting owner is never a reason to start a second broker client.
            return false;
        }
    }

    public void Listen(Action restore)
    {
        if (!IsPrimary || listener is not null) return;
        listener = ListenAsync(restore, stop.Token);
    }

    private async Task ListenAsync(Action restore, CancellationToken token)
    {
        var message = new byte[1];
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(channel, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                while (!token.IsCancellationRequested)
                {
                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    bool show = false;
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(1500);
                        show = await server.ReadAsync(message.AsMemory(), timeout.Token).ConfigureAwait(false) == 1
                            && message[0] == 1;
                    }
                    finally { if (server.IsConnected) server.Disconnect(); }
                    // Keep the Unix listening socket bound between activations.
                    if (show && !token.IsCancellationRequested) restore();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { listener?.GetAwaiter().GetResult(); }
        finally
        {
            stop.Dispose();
            gate.Dispose();
        }
    }
}
