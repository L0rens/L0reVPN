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

    public ClientView Current => current;
    public event Action<ClientView>? Changed;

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
        Publish(current with { Stage = VpnStage.Disconnecting });
        await DropAsync(ct);
        Publish(current with { Stage = VpnStage.Disconnected, ConnectedServer = null, ConnectedAt = null });
        StartLatencyProbe(ct);
    }, ct);

    public Task LogoutAsync(CancellationToken ct) => RunAsync(async () =>
    {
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
        }
        catch (ApiFailure failure) when (failure.Code is 401 or 403 or 409)
        {
            await DropAsync(ct);
            throw;
        }
        catch (Exception failure) when (failure is IOException or HttpRequestException or TimeoutException ||
                failure is OperationCanceledException && !ct.IsCancellationRequested)
        {
            await DropAsync(ct);
            await AttemptAsync(lease.ServerId, true, ct);
            return;
        }
        await LoadCatalogAsync(ct);
    }, ct);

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
                        ? await MeasureLatencyAsync(node, lease, ct) : node;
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
                await broker.SendAsync(new("up", lease, key), ct);
                if (createTunnelClient != null) Api().TunnelHttp = createTunnelClient(Api().Origin, lease);
                await CheckConnectionAsync(lease, ct);
                Publish(current with { Stage = VpnStage.Connected, ConnectedServer = server, ConnectedAt = DateTimeOffset.Now });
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

    private async Task RunAsync(Func<Task> action, CancellationToken ct)
    {
        await guard.WaitAsync(ct);
        try { await action(); }
        catch (ApiFailure failure)
        {
            FailureLog.Write(FailureStage.Api, failure);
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
                        "rate_limit" => "Слишком много запросов. Повторите через минуту.",
                        "device_revoked" or "device_registration_denied" or "peer_revoked" or "peer_unavailable" =>
                            "Доступ устройства отозван или сеанс закончился.",
                        _ => "Запрос не выполнен.",
                    },
                });
            }
        }
        catch (Exception failure) when (failure is IOException or HttpRequestException or TimeoutException or OperationCanceledException or FormatException)
        {
            if (!ct.IsCancellationRequested) FailureLog.Write(FailureStage.Client, failure);
            Publish(current with
            {
                Stage = connected is null ? VpnStage.Error : VpnStage.Connected,
                Message = failure.Message switch
                {
                    "broker_permission" => "Нет доступа к службе VPN. Войди в графическую сессию заново, чтобы применилась группа lorevpn.",
                    "broker_unavailable" => "Нет связи с локальной службой VPN. Проверь состояние lorevpn-broker.",
                    "broker_timeout" => "Локальная служба VPN не ответила вовремя.",
                    "broker_dns_unavailable" => "Служба DNS недоступна. Для AmneziaWG на Linux запусти systemd-resolved.",
                    "broker_tunnel_setup" => "Linux не смог поднять VPN-интерфейс. Подробности в журнале lorevpn-broker.",
                    "broker_no_handshake" => "Узел не ответил на VPN-рукопожатие. Проверь доступность UDP-порта узла.",
                    "broker_windows_no_handshake" => "Туннель запущен, но VPN-сервер не ответил на рукопожатие.",
                    "broker_no_traffic" when OperatingSystem.IsWindows() && failure.InnerException is { } cause =>
                        $"Проверка API через VPN не прошла ({FailureLog.Code(cause)}). Настройки → Журнал сбоев.",
                    "broker_no_traffic" => "Рукопожатие прошло, но запрос через VPN не дошёл до API L0reVPN.",
                    "broker_awg_missing" => "Служба AmneziaWG отсутствует. Установи полную сборку L0reVPN.",
                    "broker_awg_start" => "Windows не смогла запустить туннель AmneziaWG.",
                    "broker_awg_status" => "Windows запустила AmneziaWG, но служба туннеля не отвечает.",
                    var message when message.StartsWith("amneziawg_stopped_", StringComparison.Ordinal) =>
                        $"Служба AmneziaWG остановилась. Коды Windows и туннеля {message["amneziawg_stopped_".Length..].Replace('_', '/')}.",
                    "broker_invalid_lease" => "Время VPN-сеанса истекло. Проверь дату и время Windows.",
                    "broker_failure" => "Системная служба VPN не выполнила команду.",
                    "api_unreachable" => "Сервер входа недоступен напрямую и через Хельсинки.",
                    _ when failure is HttpRequestException => "Запрос к API L0reVPN не прошёл. Проверь связь с сервером API.",
                    _ => "Не удалось подключиться к выбранному узлу.",
                },
            });
        }
        finally { guard.Release(); }
    }
}
