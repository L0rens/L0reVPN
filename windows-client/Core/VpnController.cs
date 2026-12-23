using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LoreVpn.Core;

public sealed class VpnController(ISecretStore secrets, ILocalBroker broker, HttpClient http,
    Func<Uri, ClientLease, HttpClient>? createTunnelClient = null)
{
    private readonly SemaphoreSlim guard = new(1, 1);
    private CancellationTokenSource? latencyProbe;
    private VpnApi? api;
    private ClientLease? connected;
    private ClientView current = new();
    // The server the user wants to be connected to; kept while the tunnel is down so it can be restored.
    private Guid? desired;
    private int retries;
    private DateTimeOffset retryAt;

    public ClientView Current => current;
    public event Action<ClientView>? Changed;

    /// <summary>Restore the connection by itself after failures, sleep and network changes.</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>Prefixes to route past the tunnel, resolved right before every tunnel start.</summary>
    public Func<CancellationToken, Task<string[]>>? Exclusions { get; set; }

    /// <summary>Full paths of programs whose traffic bypasses the tunnel.</summary>
    public Func<string[]>? ExcludedApps { get; set; }

    /// <summary>Linux launch scopes, mutually exclusive with global routes and site exclusions.</summary>
    public bool LinuxAppsOnly { get; set; }
    public bool ActiveAppsOnly { get; private set; }

    /// <summary>The broker can add excluded addresses to a running tunnel (Windows).</summary>
    public bool LiveExclusions { get; set; }

    /// <summary>How often the split-tunnel sites are resolved again while connected.</summary>
    internal TimeSpan ExclusionRefresh { get; set; } = TimeSpan.FromMinutes(5);

    // A heartbeat may fail for a while: the node keeps the peer until the lease runs out, so the tunnel is
    // rebuilt only when the lease is about to expire, not on every lost request.
    internal TimeSpan HeartbeatGrace { get; set; } = TimeSpan.FromSeconds(35);

    private string[] sentExclusions = [];
    private DateTimeOffset exclusionsCheckedAt;
    internal TimeSpan FirstExclusionCheck { get; set; } = TimeSpan.FromSeconds(20);

    internal static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(120, 10 * Math.Pow(2, Math.Max(0, attempt - 1))));

    private static bool CanProbe(ClientView view) =>
        view.Stage is VpnStage.Disconnected or VpnStage.Connected or VpnStage.Error or VpnStage.ServerUnavailable;

    private void Publish(ClientView next)
    {
        if (!CanProbe(next) || next.Nodes is not { Count: > 0 }) latencyProbe?.Cancel();
        current = next;
        Changed?.Invoke(next);
    }

    public Task RestoreAsync(string address, CancellationToken ct) => RunAsync(async () =>
    {
        if (VpnApi.ParseOrigin(address) is not { } parsed) return;
        api = new VpnApi(parsed, secrets, http);
        if (await api.RestoreAsync(ct)) await LoadAccountAsync(ct);
    }, ct);

    public Task LoginAsync(string address, string login, string password, CancellationToken ct) => RunAsync(async () =>
    {
        var parsed = VpnApi.ParseOrigin(address) ?? throw new ApiFailure(422, "invalid_api_origin");
        api = new VpnApi(parsed, secrets, http);
        await api.LoginAsync(login, password, ct);
        await LoadAccountAsync(ct);
    }, ct);

    public Task RefreshAsync(CancellationToken ct) => RunAsync(() => LoadCatalogAsync(ct), ct);
    public Task ConnectAsync(Guid server, CancellationToken ct) => RunAsync(async () =>
    {
        desired = server;
        retries = 0;
        var previous = connected?.ServerId;
        if (previous == server) return;
        if (previous.HasValue)
        {
            // Keep the existing tunnel while checking that the target is still advertised.
            await LoadCatalogAsync(ct);
            if (connected is null) return;
            if (current.Nodes?.Any(n => n.Id == server && n.Status == "online") != true)
            {
                Publish(current with { Message = "Новый узел недоступен. Остались на прежнем." });
                return;
            }
        }
        await DropAsync(ct);
        try { await AttemptAsync(server, false, ct, switching: previous.HasValue); }
        catch (Exception failure) when (previous.HasValue && !ct.IsCancellationRequested &&
            (Transient(failure, ct) || failure is IOException and not ApiFailure))
        {
            // Provision a fresh lease. The old peer was revoked on disconnect.
            await AttemptAsync(previous.Value, true, ct);
            Publish(current with { Message = "Смена узла не удалась. Вернулись на прежний." });
        }
    }, ct);

    public Task DisconnectAsync(CancellationToken ct) => RunAsync(async () =>
    {
        desired = null;
        retries = 0;
        Publish(current with { Stage = VpnStage.Disconnecting, RetryAt = null });
        await DropAsync(ct);
        Publish(current with { Stage = VpnStage.Disconnected, ConnectedServer = null, ConnectedAt = null, Message = null });
        StartLatencyProbe(ct);
    }, ct);

    public Task LogoutAsync(CancellationToken ct) => RunAsync(async () =>
    {
        desired = null;
        await DropAsync(ct);
        try { await Api().LogoutAsync(ct); }
        finally
        {
            api = null;
            Publish(new ClientView());
        }
    }, ct);

    public async Task<ClientDevice[]> DevicesAsync(CancellationToken ct)
    {
        await guard.WaitAsync(ct);
        try { return await Api().DevicesAsync(ct); }
        finally { guard.Release(); }
    }

    public Task RevokeAsync(Guid device, CancellationToken ct) => RunAsync(async () =>
    {
        if (connected?.DeviceId == device) await DropAsync(ct);
        await Api().RevokeDeviceAsync(device, ct);
    }, ct);

    public Task TickAsync(CancellationToken ct) => RunAsync(async () =>
    {
        if (current.Account is null) return;
        var lease = connected;
        if (lease is null)
        {
            if (desired is { } target && AutoReconnect && DateTimeOffset.UtcNow >= retryAt)
            {
                // Nodes may have been recreated while the tunnel was down: retry only a node that still exists.
                await LoadCatalogAsync(ct);
                if (current.Stage == VpnStage.SubscriptionExpired)
                {
                    desired = null;
                    return;
                }
                if (current.Nodes?.FirstOrDefault(node => node.Id == target) is not { } node)
                {
                    desired = null;
                    retries = 0;
                    FailureLog.Note("auto_reconnect_node_gone");
                    Publish(current with
                    {
                        Stage = VpnStage.Disconnected, RetryAt = null,
                        Message = "Выбранного узла больше нет в списке. Выбери другой узел.",
                    });
                    return;
                }
                if (node.Status != "online") throw new ApiFailure(503, "server_unavailable");
                FailureLog.Note("auto_reconnect", retries + 1);
                await AttemptAsync(target, true, ct);
                return;
            }
            await LoadCatalogAsync(ct);
            return;
        }

        try
        {
            Heartbeat response;
            try { response = await Api().HeartbeatAsync(lease, ct); }
            catch (Exception problem) when (Transient(problem, ct) &&
                lease.LeaseExpiresAt > DateTimeOffset.UtcNow.AddSeconds(15))
            {
                FailureLog.Write(FailureStage.Heartbeat, problem, attempt: 1);
                await Task.Delay(750, ct);
                response = await Api().HeartbeatAsync(lease, ct);
            }
            if (response.Changed(lease))
            {
                await DropAsync(ct);
                await AttemptAsync(lease.ServerId, true, ct);
                return;
            }
            else
            {
                await broker.SendAsync(new("renew", ExpiresAt: response.LeaseExpiresAt), ct);
                connected = lease with { LeaseExpiresAt = response.LeaseExpiresAt };
            }
            if (await RefreshExclusionsAsync(ct))
            {
                FailureLog.Note("exclusions_rebuild");
                await DropAsync(ct);
                await AttemptAsync(lease.ServerId, true, ct);
                return;
            }
        }
        catch (ApiFailure failure) when (failure.Code == 409 && AutoReconnect && desired is not null &&
            !failure.Detail.StartsWith("vip_", StringComparison.Ordinal))
        {
            // The lease ran out (often after sleep): provision a new one on the same server.
            FailureLog.Note("lease_expired_reconnect");
            await DropAsync(ct);
            await AttemptAsync(lease.ServerId, true, ct);
            return;
        }
        catch (ApiFailure failure) when (failure.Code is 401 or 403 or 409)
        {
            await DropAsync(ct);
            throw;
        }
        catch (Exception failure) when ((failure is IOException or HttpRequestException or TimeoutException ||
                failure is OperationCanceledException && !ct.IsCancellationRequested) &&
                failure is not ApiFailure { Code: >= 400 and < 500 and not 429 } &&
                lease.LeaseExpiresAt > DateTimeOffset.UtcNow + HeartbeatGrace)
        {
            // Lost heartbeat (packet loss, a slow API): the tunnel still works, try again on the next tick.
            FailureLog.Write(FailureStage.Heartbeat, failure, attempt: 2);
            return;
        }
        catch (Exception failure) when (failure is IOException or HttpRequestException or TimeoutException ||
                failure is OperationCanceledException && !ct.IsCancellationRequested)
        {
            await DropAsync(ct);
            await AttemptAsync(lease.ServerId, true, ct);
            return;
        }
        await LoadCatalogAsync(ct);
    }, ct, quiet: true);

    /// <summary>
    /// Resolves the split-tunnel sites again and hands new addresses to the running tunnel.
    /// Returns true when the tunnel has to be rebuilt to take them.
    /// </summary>
    private async Task<bool> RefreshExclusionsAsync(CancellationToken ct)
    {
        if (!LiveExclusions || Exclusions is null || DateTimeOffset.UtcNow - exclusionsCheckedAt < ExclusionRefresh)
            return false;
        exclusionsCheckedAt = DateTimeOffset.UtcNow;
        var fresh = await Exclusions(ct);
        var known = sentExclusions.ToHashSet();
        if (fresh.All(known.Contains)) return false;
        var list = sentExclusions.Concat(fresh.Where(prefix => !known.Contains(prefix))).Distinct()
            .Take(SplitTunnel.MaxPrefixes).ToArray();
        try
        {
            await broker.SendAsync(new("exclude", Exclusions: list), ct);
            FailureLog.Note("exclusions_extended", list.Length - sentExclusions.Length);
            sentExclusions = list;
            return false;
        }
        catch (IOException failure) when (failure is not ApiFailure && failure.Message == "broker_exclusions_rebuild")
        {
            return true;
        }
    }

    /// <summary>The physical network changed (another Wi-Fi, cable, back online).</summary>
    /// <param name="reconnect">Rebuild a working tunnel at once (Windows pins the route to the old gateway).</param>
    public Task NetworkChangedAsync(bool reconnect, CancellationToken ct) => RunAsync(async () =>
    {
        if (current.Account is null || !AutoReconnect) return;
        if (connected is { } lease)
        {
            if (!reconnect) return;
            FailureLog.Note("network_changed_reconnect");
            await DropAsync(ct);
            await AttemptAsync(lease.ServerId, true, ct);
        }
        else if (desired is { } target)
        {
            FailureLog.Note("network_changed_retry");
            retries = 0;
            await AttemptAsync(target, true, ct);
        }
    }, ct);

    /// <summary>Rebuilds the tunnel on the same server, for example to apply a new split-tunnel list.</summary>
    public Task ReconnectAsync(CancellationToken ct) => RunAsync(async () =>
    {
        if (connected is not { } lease) return;
        await DropAsync(ct);
        await AttemptAsync(lease.ServerId, true, ct);
    }, ct);

    /// <summary>The computer woke up: check the tunnel now and retry without waiting for the back-off.</summary>
    public Task WakeAsync(CancellationToken ct)
    {
        FailureLog.Note("resumed");
        retries = 0;
        retryAt = DateTimeOffset.MinValue;
        return TickAsync(ct);
    }

    /// <summary>Sends a problem report to the administrators (through the Telegram bot).</summary>
    public async Task SendReportAsync(string? comment, string details, CancellationToken ct)
    {
        await guard.WaitAsync(ct);
        try { await Api().ReportAsync(comment, details, ct); }
        finally { guard.Release(); }
    }

    private VpnApi Api() => api ?? throw new ApiFailure(401, "authentication_required");

    private async Task LoadAccountAsync(CancellationToken ct)
    {
        Publish(current with { Account = await Api().AccountAsync(ct), Stage = VpnStage.Disconnected, Message = null });
        await LoadCatalogAsync(ct);
    }

    private async Task LoadCatalogAsync(CancellationToken ct)
    {
        var vip = await Api().SubscriptionAsync(ct);
        if (!vip.Active)
        {
            await DropAsync(ct);
            Publish(current with { Subscription = vip, Nodes = [], Stage = VpnStage.SubscriptionExpired, Message = null });
            return;
        }
        var previous = current.Nodes?.ToDictionary(node => node.Id);
        var nodes = (await Api().ServersAsync(ct)).Select(node =>
            node.Status == "online" && previous?.GetValueOrDefault(node.Id) is { } old &&
            old.CurrentIp == node.CurrentIp && old.WireguardPort == node.WireguardPort
                ? node with { PingMs = old.PingMs } : node).ToArray();
        Publish(current with
        {
            Subscription = vip, Nodes = nodes,
            Message = current.Stage is VpnStage.Error or VpnStage.ServerUnavailable ? current.Message : null,
            Stage = current.Stage == VpnStage.SubscriptionExpired ? VpnStage.Disconnected : current.Stage
        });
        StartLatencyProbe(ct);
    }

    private void StartLatencyProbe(CancellationToken ct)
    {
        if (!CanProbe(current) || current.Nodes is not VpnNode[] { Length: > 0 } nodes) return;
        latencyProbe?.Cancel();
        latencyProbe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = MeasureCatalogAsync(nodes, connected, latencyProbe);
    }

    private async Task MeasureCatalogAsync(VpnNode[] nodes, ClientLease? lease, CancellationTokenSource probe)
    {
        var token = probe.Token;
        try
        {
            var measured = new VpnNode[nodes.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, nodes.Length),
                new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 12 },
                async (index, ct) =>
                {
                    var node = nodes[index];
                    measured[index] = lease is null || node.Id == lease.ServerId
                        ? await MeasureLatencyAsync(node, ActiveAppsOnly ? null : lease, ct) : node;
                });
            await guard.WaitAsync(token);
            try
            {
                if (ReferenceEquals(latencyProbe, probe) && ReferenceEquals(current.Nodes, nodes)
                    && current.ConnectedServer == lease?.ServerId && CanProbe(current))
                    Publish(current with { Nodes = measured });
            }
            finally { guard.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            await guard.WaitAsync();
            try
            {
                if (ReferenceEquals(latencyProbe, probe)) latencyProbe = null;
                probe.Dispose();
            }
            finally { guard.Release(); }
        }
    }

    private static async Task<VpnNode> MeasureLatencyAsync(VpnNode node, ClientLease? lease, CancellationToken ct)
    {
        // The tunnel DNS listener is reachable from peers even when the public endpoint is not.
        if (node.Status != "online" ||
            !IPAddress.TryParse(lease is null ? node.CurrentIp : lease.Dns.FirstOrDefault(), out var address))
            return node with { PingMs = null };
        if (lease is not null)
            return node with { PingMs = await MeasureTcpAsync(address, 53, ct) };

        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(address, TimeSpan.FromSeconds(1), cancellationToken: ct);
            if (reply.Status == IPStatus.Success)
                return node with { PingMs = (int)reply.RoundtripTime };
        }
        catch (Exception problem) when (problem is PingException or SocketException or PlatformNotSupportedException or ArgumentException)
        {
        }
        return node with
        {
            PingMs = node.WireguardPort is int port && port is >= 1 and <= 65535
                ? await MeasureTcpAsync(address, port, ct) : null
        };
    }

    private static async Task<int?> MeasureTcpAsync(IPAddress address, int port, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        using var socket = new TcpClient(address.AddressFamily);
        var elapsed = Stopwatch.StartNew();
        try
        {
            await socket.ConnectAsync(address, port, timeout.Token);
            return (int)elapsed.ElapsedMilliseconds;
        }
        catch (Exception problem) when (problem is SocketException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async Task AttemptAsync(Guid server, bool reconnect, CancellationToken ct, bool switching = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            Publish(current with { Stage = reconnect || attempt > 0 ? VpnStage.Reconnecting : VpnStage.Connecting, Message = null });
            try
            {
                await LoadCatalogAsync(ct);
                if (current.Subscription?.Active != true)
                    throw new ApiFailure(403, "vip_" + current.Subscription?.Status);
                if (current.Nodes?.Any(node => node.Id == server && node.Status == "online") != true)
                    throw new ApiFailure(503, "server_unavailable");
                var keyId = $"wireguard:{Api().Origin}:{current.Account!.Id}";
                var key = secrets.Get(keyId);
                if (key is null)
                {
                    key = WireContract.GenerateKey();
                    secrets.Set(keyId, key);
                }
                var device = await Api().RegisterDeviceAsync(WireContract.DerivePublicKey(key), ct);
                var lease = await Api().ProvisionAsync(device.Id, server, ct);
                if (lease.DeviceId != device.Id || lease.ServerId != server) throw new IOException("invalid_lease");
                connected = lease;
                await RecordAsync(lease, "connect_started", ct);
                var only = OperatingSystem.IsLinux() && LinuxAppsOnly;
                var excluded = only || Exclusions is null ? null : await Exclusions(ct);
                var apps = only ? null : ExcludedApps?.Invoke();
                await broker.SendAsync(new(only ? "up-selected" : "up", lease, key, Exclusions: excluded is { Length: > 0 } ? excluded : null,
                    Apps: apps is { Length: > 0 } ? apps : null), ct);
                ActiveAppsOnly = only;
                sentExclusions = excluded ?? [];
                // The first check runs soon: before the tunnel the sites were resolved by the provider's DNS,
                // inside it the browser asks the tunnel's resolver, which may answer with other addresses.
                exclusionsCheckedAt = DateTimeOffset.UtcNow - ExclusionRefresh + FirstExclusionCheck;
                var warning = (broker as IBrokerWarnings)?.TakeWarning();
                if (createTunnelClient != null) Api().TunnelHttp = createTunnelClient(Api().Origin, lease);
                await CheckConnectionAsync(lease, ct);
                desired = server;
                retries = 0;
                if (warning is not null) FailureLog.Note(warning.Length <= 40 && warning.All(c => c is >= 'a' and <= 'z' or '_') ? warning : "broker_warning");
                Publish(current with { Stage = VpnStage.Connected, ConnectedServer = server, ConnectedAt = DateTimeOffset.Now,
                    RetryAt = null, Message = warning is null ? null : WarningText(warning) });
                StartLatencyProbe(ct);
                await RecordAsync(lease, "connected", ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { await DropAsync(CancellationToken.None); }
                catch (Exception cleanup) when (cleanup is IOException or TimeoutException) { }
                throw;
            }
            catch (Exception failure) when (failure is IOException or HttpRequestException or TimeoutException ||
                failure is OperationCanceledException && !ct.IsCancellationRequested)
            {
                FailureLog.Write(FailureStage.Connect, failure, attempt: attempt + 1);
                try { await DropAsync(ct); }
                catch (Exception cleanup) when (cleanup is IOException or TimeoutException) { }
                if (switching || failure is ApiFailure { Code: >= 400 and < 500 } || attempt >= 2 ||
                    failure.Message.StartsWith("amneziawg_stopped_", StringComparison.Ordinal) ||
                    failure.Message is "broker_awg_missing" or "broker_awg_start" or "broker_awg_status" or "broker_invalid_lease" or
                        "broker_windows_no_handshake" or "broker_no_traffic")
                    throw;
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct);
            }
        }
    }

    private static bool Transient(Exception error, CancellationToken ct) =>
        !ct.IsCancellationRequested && error is HttpRequestException or TimeoutException or OperationCanceledException
            or ApiFailure { Code: 502 or 503 or 504 };

    private async Task CheckConnectionAsync(ClientLease lease, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var confirmed = await Api().ValidateConnectionAsync(lease, ct);
                if (confirmed.Changed(lease) || confirmed.LeaseExpiresAt <= DateTimeOffset.UtcNow)
                    throw new IOException("invalid_lease");
                return;
            }
            catch (Exception problem) when (Transient(problem, ct))
            {
                FailureLog.Write(FailureStage.Validate, problem, attempt: attempt + 1);
                if (attempt >= 3 || lease.LeaseExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(14))
                    throw new IOException("broker_no_traffic", problem);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    private async Task DropAsync(CancellationToken ct)
    {
        var lease = connected;
        connected = null;
        ActiveAppsOnly = false;
        if (lease is null) return;
        Api().TunnelHttp?.Dispose();
        Api().TunnelHttp = null;
        try { await broker.SendAsync(new("down"), ct); }
        finally
        {
            Publish(current with { ConnectedServer = null, ConnectedAt = null, Stage = VpnStage.Disconnected });
            try { await Api().DisconnectAsync(lease, ct); }
            catch (Exception problem) when (problem is IOException or HttpRequestException or OperationCanceledException) { }
        }
    }

    private async Task RecordAsync(ClientLease lease, string name, CancellationToken ct)
    {
        try { await Api().EventAsync(lease, name, ct); }
        catch (Exception problem) when (problem is IOException or HttpRequestException or TimeoutException ||
            problem is OperationCanceledException && !ct.IsCancellationRequested) { }
    }

    /// <param name="quiet">A background poll: a network hiccup is logged, not shown to the user.
    /// The tunnel and auto-reconnect logic still react to it.</param>
    private async Task RunAsync(Func<Task> action, CancellationToken ct, bool quiet = false)
    {
        await guard.WaitAsync(ct);
        try
        {
            var failed = !await RunGuardedAsync(action, ct, quiet);
            if (failed && connected is null && desired is not null && AutoReconnect && current.Account is not null)
            {
                retries++;
                retryAt = DateTimeOffset.UtcNow + RetryDelay(retries);
                Publish(current with { RetryAt = retryAt });
            }
            else if (current.RetryAt is not null && (connected is not null || desired is null))
                Publish(current with { RetryAt = null });
        }
        finally { guard.Release(); }
    }

    internal const string ApiUnreachable =
        "Нет связи с сервером L0reVPN. Проверь интернет и повтори.";

    internal static string WarningText(string code) => code switch
    {
        "split_apps_conflict" => "VPN работает, но программы из списка идут через VPN: драйвер раздельного туннеля занят другим VPN (Mullvad или AmneziaVPN).",
        "split_apps_driver" => "VPN работает, но программы из списка идут через VPN: не удалось запустить драйвер раздельного туннеля.",
        "split_apps_unsupported" => "VPN работает, но программы из списка идут через VPN: нужны cgroup v2 и nftables.",
        _ => "VPN работает, но раздельный туннель для программ не включился.",
    };

    /// <summary>The API could not be reached for a moment (not a local VPN service problem).</summary>
    internal static bool NetworkHiccup(Exception failure) =>
        failure is HttpRequestException or TimeoutException or OperationCanceledException ||
        failure is IOException { Message: "api_unreachable" };

    private static bool Permanent(ApiFailure failure) =>
        failure.Code is 401 or 403 or 404 or 422 ||
        failure.Detail is "client_update_required" or "device_revoked" or "device_registration_denied" or "peer_revoked"
            or "server_full" ||
        failure.Detail.StartsWith("vip_", StringComparison.Ordinal);

    /// <returns>false when the action failed.</returns>
    private async Task<bool> RunGuardedAsync(Func<Task> action, CancellationToken ct, bool quiet = false)
    {
        try
        {
            await action();
            return true;
        }
        catch (ApiFailure failure)
        {
            if (Permanent(failure)) desired = null;
            FailureLog.Write(FailureStage.Api, failure);
            if (quiet && (failure.Code == 429 || failure.Code >= 500) && !failure.Detail.StartsWith("vip_", StringComparison.Ordinal))
                return false;
            if (failure.Code == 401)
            {
                try { await DropAsync(ct); }
                catch (Exception problem) when (problem is IOException or TimeoutException) { }
                api?.Clear();
                Publish(new ClientView(Message: "Войдите с действующим аккаунтом."));
            }
            else if (failure.Detail.StartsWith("vip_", StringComparison.Ordinal))
            {
                await DropAsync(ct);
                Publish(current with { Subscription = new(failure.Detail[4..], current.Subscription?.ExpiresAt),
                    Nodes = [], Stage = VpnStage.SubscriptionExpired, Message = null });
            }
            else
            {
                Publish(current with
                {
                    Stage = connected is not null ? VpnStage.Connected : failure.Code == 503 ? VpnStage.ServerUnavailable : VpnStage.Error,
                    Message = failure.Detail switch
                    {
                        "invalid_api_origin" => "Укажите адрес API с https://.",
                        "invalid_input" => "Проверьте введённые данные.",
                        "server_unavailable" => "Сервер недоступен. Выберите другой.",
                        "server_full" => "Узел заполнен. Выбери другой узел.",
                        "rate_limit" => "Слишком много запросов. Повторите через минуту.",
                        "device_revoked" or "device_registration_denied" or "peer_revoked" or "peer_unavailable" =>
                            "Доступ устройства отозван или сеанс закончился.",
                        _ => "Запрос не выполнен.",
                    },
                });
            }
            return false;
        }
        catch (Exception failure) when (failure is IOException or HttpRequestException or TimeoutException or OperationCanceledException or FormatException)
        {
            if (ct.IsCancellationRequested) desired = null;
            if (failure.Message is "broker_permission" or "broker_awg_missing" or "broker_invalid_exclusions") desired = null;
            if (!ct.IsCancellationRequested) FailureLog.Write(FailureStage.Client, failure);
            // A background poll that failed on the network says nothing: the next one or auto-reconnect follows.
            if (quiet && NetworkHiccup(failure)) return false;
            Publish(current with
            {
                Stage = connected is null ? VpnStage.Error : VpnStage.Connected,
                Message = failure.Message switch
                {
                    "broker_permission" => "Нет доступа к службе VPN. Войди в графическую сессию заново, чтобы применилась группа lorevpn.",
                    "broker_unavailable" => "Нет связи с локальной службой VPN. Перезапусти её: sudo systemctl restart lorevpn-broker.",
                    "broker_timeout" => "Локальная служба VPN не ответила вовремя.",
                    "broker_dns_unavailable" => "Служба DNS недоступна. Для AmneziaWG на Linux запусти systemd-resolved.",
                    "broker_tunnel_setup" => "Linux не смог поднять VPN-интерфейс. Выбери другой узел или повтори.",
                    "broker_no_handshake" => "Узел не ответил. Выбери другой узел или повтори позже.",
                    "broker_windows_no_handshake" => "Узел не ответил. Выбери другой узел или повтори позже.",
                    "broker_no_traffic" when OperatingSystem.IsWindows() && failure.InnerException is { } cause =>
                        $"VPN поднялся, но связь через него не проверилась ({FailureLog.Code(cause)}). Выбери другой узел или повтори.",
                    "broker_no_traffic" => "VPN поднялся, но связь через него не проверилась. Выбери другой узел или повтори.",
                    "broker_awg_missing" => "Служба AmneziaWG не установлена. Переустанови L0reVPN.",
                    "broker_awg_start" => "Windows не смогла запустить туннель AmneziaWG.",
                    "broker_awg_status" => "Windows запустила AmneziaWG, но служба туннеля не отвечает.",
                    var message when message.StartsWith("amneziawg_stopped_", StringComparison.Ordinal) =>
                        $"Служба AmneziaWG остановилась. Коды Windows и туннеля {message["amneziawg_stopped_".Length..].Replace('_', '/')}.",
                    "broker_invalid_lease" => "Время VPN-сеанса истекло. Проверь дату и время Windows.",
                    "broker_invalid_exclusions" => "Список раздельного туннеля не принят. Проверь адреса в настройках.",
                    "broker_failure" => "Системная служба VPN не выполнила команду.",
                    "api_unreachable" => ApiUnreachable,
                    _ when failure is OperationCanceledException { InnerException: TimeoutException } || failure is TimeoutException =>
                        ApiUnreachable,
                    _ when failure is HttpRequestException => ApiUnreachable,
                    _ => "Не удалось подключиться к выбранному узлу.",
                },
            });
            return false;
        }
    }
}
