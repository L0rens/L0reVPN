using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LoreVpn.Core;

public sealed class ApiFailure(int code, string detail) : IOException(detail)
{
    public int Code { get; } = code;
    public string Detail { get; } = detail;
}

public sealed class VpnApi(Uri origin, ISecretStore secrets, HttpClient http)
{
    private sealed record Credentials(string AccessToken, string RefreshToken);
    private sealed record Provisioned(string ClientSessionToken);

    internal HttpClient? TunnelHttp { get; set; }
    private string? accessToken;
    private readonly string tokenKey = "refresh:" + origin;
    public Uri Origin { get; } = origin;

    public static Uri? ParseOrigin(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 ||
            url.AbsolutePath is not ("/" or "/api" or "/api/")) return null;
        return new UriBuilder(url) { Path = "/api/" }.Uri;
    }

    public async Task LoginAsync(string login, string password, CancellationToken ct) =>
        Save(await RequestAsync<Credentials>(HttpMethod.Post, "auth/login", new { login, password }, ct));

    public async Task<bool> RestoreAsync(CancellationToken ct)
    {
        if (secrets.Get(tokenKey) is null) return false;
        try
        {
            await RefreshAsync(ct);
            return true;
        }
        catch (ApiFailure error) when (error.Code == 401)
        {
            Clear();
            return false;
        }
    }

    public Task<Account> AccountAsync(CancellationToken ct) => AuthorizedAsync<Account>(HttpMethod.Get, "me", null, ct);
    public Task<VpnSubscription> SubscriptionAsync(CancellationToken ct) =>
        AuthorizedAsync<VpnSubscription>(HttpMethod.Get, "me/subscription", null, ct);
    public Task<VpnNode[]> ServersAsync(CancellationToken ct) =>
        AuthorizedAsync<VpnNode[]>(HttpMethod.Get, "servers", null, ct);
    public Task<ClientDevice[]> DevicesAsync(CancellationToken ct) =>
        AuthorizedAsync<ClientDevice[]>(HttpMethod.Get, "me/devices", null, ct);
    public Task RevokeDeviceAsync(Guid id, CancellationToken ct) =>
        AuthorizedAsync<JsonElement>(HttpMethod.Delete, $"me/devices/{id}", null, ct);

    public Task<ClientDevice> RegisterDeviceAsync(string publicKey, CancellationToken ct) =>
        AuthorizedAsync<ClientDevice>(HttpMethod.Post, "devices/register", new
        {
            deviceName = Environment.MachineName,
            platform = OperatingSystem.IsWindows() ? "windows" : "linux",
            platformVersion = Environment.OSVersion.VersionString,
            appVersion = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3),
            publicKey
        }, ct);

    public async Task<ClientLease> ProvisionAsync(Guid device, Guid server, CancellationToken ct)
    {
        var provisional = await AuthorizedAsync<Provisioned>(HttpMethod.Post, $"devices/{device}/provision", new { serverId = server }, ct);
        return await AuthorizedAsync<ClientLease>(HttpMethod.Get, "config/client-session", null, ct, provisional.ClientSessionToken);
    }

    public Task<Heartbeat> HeartbeatAsync(ClientLease lease, CancellationToken ct) =>
        AuthorizedAsync<Heartbeat>(HttpMethod.Post, "connections/heartbeat", new { lease.DeviceId, lease.ServerId }, ct);
    public Task<Heartbeat> ValidateConnectionAsync(ClientLease lease, CancellationToken ct) =>
        AuthorizedAsync<Heartbeat>(HttpMethod.Post, "connections/validate", new { lease.DeviceId, lease.ServerId }, ct);
    public Task DisconnectAsync(ClientLease lease, CancellationToken ct) =>
        AuthorizedAsync<JsonElement>(HttpMethod.Post, "connections/disconnect", new { lease.DeviceId, lease.ServerId }, ct);
    public Task ReportAsync(string? comment, string details, CancellationToken ct) =>
        AuthorizedAsync<JsonElement>(HttpMethod.Post, "reports", new
        {
            platform = OperatingSystem.IsWindows() ? "windows" : "linux",
            appVersion = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3),
            comment = string.IsNullOrWhiteSpace(comment) ? null : Clean(comment.Trim())[..Math.Min(Clean(comment.Trim()).Length, 1000)],
            details = Clean(details.Length > 16000 ? details[^16000..] : details),
        }, ct);
    private static string Clean(string value) => value.Replace("\0", "");
    public Task EventAsync(ClientLease lease, string eventType, CancellationToken ct) =>
        AuthorizedAsync<JsonElement>(HttpMethod.Post, "connections/events", new { lease.DeviceId, lease.ServerId, eventType }, ct);

    public async Task LogoutAsync(CancellationToken ct)
    {
        try { await AuthorizedAsync<JsonElement>(HttpMethod.Post, "auth/logout", new { }, ct); }
        finally { Clear(); }
    }

    public void Clear()
    {
        accessToken = null;
        secrets.Set(tokenKey, null);
    }

    private void Save(Credentials value)
    {
        secrets.Set(tokenKey, value.RefreshToken);
        accessToken = value.AccessToken;
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var token = secrets.Get(tokenKey) ?? throw new ApiFailure(401, "authentication_required");
        Save(await RequestAsync<Credentials>(HttpMethod.Post, "auth/refresh", new { refreshToken = token }, ct));
    }

    private async Task<T> AuthorizedAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, string? session = null)
    {
        if (accessToken is null) await RefreshAsync(ct);
        try { return await RequestAsync<T>(method, path, body, ct, accessToken, session); }
        catch (ApiFailure error) when (error.Code == 401)
        {
            await RefreshAsync(ct);
            return await RequestAsync<T>(method, path, body, ct, accessToken, session);
        }
    }

    private async Task<T> RequestAsync<T>(HttpMethod method, string path, object? payload, CancellationToken ct,
        string? bearer = null, string? oneTime = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(Origin, path));
        request.Headers.Add("X-VPN-Amneziawg", "1");
        // Never reuse a connection: one opened before the tunnel came up is bound to the
        // physical adapter and is silently dropped by the AmneziaWG kill-switch afterwards.
        request.Headers.ConnectionClose = true;
        if (payload is not null) request.Content = JsonContent.Create(payload, options: WireContract.Json);
        if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
        if (oneTime is not null) request.Headers.Add("X-Client-Session", oneTime);
        using var response = await (TunnelHttp ?? http).SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NoContent && typeof(T) == typeof(JsonElement)) return default!;
        if (!response.IsSuccessStatusCode)
        {
            var code = "request_failed";
            try
            {
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("detail", out var detail))
                    code = detail.GetString() ?? code;
            }
            catch (JsonException) { }
            throw new ApiFailure((int)response.StatusCode, code);
        }
        try { return await response.Content.ReadFromJsonAsync<T>(WireContract.Json, ct) ?? throw new IOException("empty_response"); }
        catch (JsonException error) { throw new IOException("invalid_response", error); }
    }
}
