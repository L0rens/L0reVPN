using System.ComponentModel;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Text.RegularExpressions;

namespace LoreVpn.Core;

public enum FailureStage { Client, Connect, TunnelStart, Validate, Heartbeat, TunnelStop, UpdateCheck, UpdateInstall, Api, Resolve, Tcp }
public enum ApiRoute { None, Dns, Direct, Relay }

public static class FailureLog
{
    private static readonly object Gate = new();
    private static readonly Queue<string> RecentLines = new();

    /// <summary>The latest failures and connection events of this run (all platforms), for problem reports.</summary>
    public static string[] Recent()
    {
        lock (Gate) return RecentLines.ToArray();
    }

    /// <summary>Records a connection event such as an automatic reconnect. Names are fixed codes, never user data.</summary>
    public static void Note(string code, int attempt = 0)
    {
        if (!Regex.IsMatch(code, @"\A[a-z_]{1,40}\z")) return;
        Remember($"{DateTimeOffset.UtcNow:O} event={code}" + (attempt > 0 ? $" attempt={attempt}" : ""));
    }

    private static void Remember(string line)
    {
        lock (Gate)
        {
            RecentLines.Enqueue(line);
            while (RecentLines.Count > 60) RecentLines.Dequeue();
        }
    }
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "L0reVPN", "failures.log");

    // Never log arbitrary exception messages, response bodies, URLs or request data.
    public static string Code(Exception failure)
    {
        if (failure is IOException { Message: "broker_no_traffic", InnerException: { } inner }) return Code(inner);
        if (failure is ApiFailure api) return $"HTTP_{api.Code}";
        if (failure is HttpRequestException { StatusCode: { } status }) return $"HTTP_{(int)status}";
        if (failure is IOException && (failure.Message is "broker_permission" or "broker_unavailable" or
            "broker_timeout" or "broker_dns_unavailable" or "broker_tunnel_setup" or "broker_no_handshake" or
            "broker_windows_no_handshake" or "broker_awg_missing" or "broker_awg_start" or "broker_awg_status" or
            "broker_invalid_lease" or "broker_failure" or "invalid_lease" or "invalid_response" or
            "invalid_broker_identity" or "broker_service_query_failed" or "broker_service_unavailable" || Regex.IsMatch(failure.Message, @"\Aamneziawg_stopped_[0-9]{1,10}_[0-9]{1,10}\z")))
            return failure.Message;
        for (Exception? cause = failure; cause != null; cause = cause.InnerException)
        {
            if (cause is SocketException socket) return $"SOCKET_{socket.NativeErrorCode}";
            if (cause is AuthenticationException) return "TLS";
            if (cause.Message == "tunnel_adapter_not_ready") return "ADAPTER_NOT_READY";
            if (cause.Message == "tunnel_duplicate_address") return "DUPLICATE_ADDRESS";
            if (cause.Message == "tunnel_source_mismatch") return "WRONG_SOURCE";
            if (cause is HttpRequestException { Message: "api_dns_failed" }) return "DNS";
            if (cause is Win32Exception native) return $"WIN32_{native.NativeErrorCode}";
        }
        return failure switch
        {
            OperationCanceledException or TimeoutException => "TIMEOUT",
            HttpRequestException http => $"HTTP_{http.HttpRequestError}",
            InvalidDataException => "INVALID_DATA",
            UnauthorizedAccessException => "ACCESS_DENIED",
            _ => $"ERROR_{failure.HResult:X8}"
        };
    }

    public static void Write(FailureStage stage, Exception failure, ApiRoute route = ApiRoute.None, int attempt = 0)
    {
        Remember($"{DateTimeOffset.UtcNow:O} stage={stage} route={route} attempt={attempt} code={Code(failure)}");
        if (!OperatingSystem.IsWindows()) return;
        try { Append(FilePath, stage, failure, route, attempt); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException) { }
    }

    internal static void Append(string path, FailureStage stage, Exception failure, ApiRoute route, int attempt)
    {
        var version = Assembly.GetEntryAssembly()?.GetName().Version;
        var line = $"{DateTimeOffset.UtcNow:O} v{version} stage={stage} route={route} attempt={attempt} code={Code(failure)}";
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length >= 512 * 1024)
                File.Move(path, path + ".1", true);
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }
}
