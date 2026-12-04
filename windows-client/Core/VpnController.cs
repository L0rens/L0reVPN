namespace LoreVpn.Core;

public sealed class VpnController(ISecretStore secrets, ILocalBroker broker, HttpClient http)
{
    private readonly SemaphoreSlim guard = new(1, 1);
    private VpnApi? api;
    private ClientLease? connected;
    private int refreshTick;
    private ClientView current = new();

    public ClientView Current => current;
    public event Action<ClientView>? Changed;

    private void Publish(ClientView next)
    {
        current = next;
        Changed?.Invoke(next);
    }

    public Task RestoreAsync(string address, CancellationToken ct) => RunAsync(async () =>
    {
        if (VpnApi.ParseOrigin(address) is not { } parsed) return;
        api = new VpnApi(parsed, secrets, http);
        if (await api.RestoreAsync(ct)) await LoadAccountAsync(ct);
    }, ct);

    public Task LoginAsync(string address, string email, string password, bool register, CancellationToken ct) => RunAsync(async () =>
    {
        var parsed = VpnApi.ParseOrigin(address) ?? throw new ApiFailure(422, "invalid_api_origin");
        api = new VpnApi(parsed, secrets, http);
        if (register) await api.PublicAsync("auth/register", new { email, password }, ct);
        await api.LoginAsync(email, password, ct);
        await LoadAccountAsync(ct);
    }, ct);

    public Task RecoverAsync(string address, string email, string token, string password, CancellationToken ct) => RunAsync(async () =>
    {
        var parsed = VpnApi.ParseOrigin(address) ?? throw new ApiFailure(422, "invalid_api_origin");
        var visitor = new VpnApi(parsed, secrets, http);
        if (token.Length == 0) await visitor.PublicAsync("auth/forgot-password", new { email }, ct);
        else await visitor.PublicAsync("auth/reset-password", new { resetToken = token, password }, ct);
        Publish(current with { Message = token.Length == 0 ? "Если аккаунт существует, код будет отправлен на email." : "Пароль обновлён." });
    }, ct);

    public Task RefreshAsync(CancellationToken ct) => RunAsync(() => LoadCatalogAsync(ct), ct);
    public Task ConnectAsync(Guid server, CancellationToken ct) => RunAsync(async () =>
    {
        await DropAsync(ct);
        await AttemptAsync(server, false, ct);
    }, ct);

    public Task DisconnectAsync(CancellationToken ct) => RunAsync(async () =>
    {
        Publish(current with { Stage = VpnStage.Disconnecting });
        await DropAsync(ct);
        Publish(current with { Stage = VpnStage.Disconnected, ConnectedServer = null, ConnectedAt = null });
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
            if (++refreshTick % 6 == 0) await LoadCatalogAsync(ct);
            return;
        }

        try
        {
            var response = await Api().HeartbeatAsync(lease, ct);
            if (response.Changed(lease))
            {
                await DropAsync(ct);
                await AttemptAsync(lease.ServerId, true, ct);
            }
            else
            {
                await broker.SendAsync(new("renew", ExpiresAt: response.LeaseExpiresAt), ct);
                connected = lease with { LeaseExpiresAt = response.LeaseExpiresAt };
                if (++refreshTick % 3 == 0) await LoadCatalogAsync(ct);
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
        }
    }, ct);

    private VpnApi Api() => api ?? throw new ApiFailure(401, "authentication_required");

    private async Task LoadAccountAsync(CancellationToken ct)
    {
        Publish(current with { Account = await Api().AccountAsync(ct), Stage = VpnStage.Disconnected });
        await LoadCatalogAsync(ct);
    }

    private async Task LoadCatalogAsync(CancellationToken ct)
    {
        var vip = await Api().SubscriptionAsync(ct);
        if (!vip.Active)
        {
            await DropAsync(ct);
            Publish(current with { Subscription = vip, Nodes = [], Stage = VpnStage.SubscriptionExpired });
            return;
        }
        var nodes = await Api().ServersAsync(ct);
        Publish(current with
        {
            Subscription = vip, Nodes = nodes,
            Stage = current.Stage == VpnStage.SubscriptionExpired ? VpnStage.Disconnected : current.Stage
        });
    }

    private async Task AttemptAsync(Guid server, bool reconnect, CancellationToken ct)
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
                Publish(current with { Stage = VpnStage.Connected, ConnectedServer = server, ConnectedAt = DateTimeOffset.Now });
                await RecordAsync(lease, "connected", ct);
                return;
            }
            catch (Exception failure) when (failure is IOException or HttpRequestException or TimeoutException ||
                failure is OperationCanceledException && !ct.IsCancellationRequested)
            {
                await DropAsync(ct);
                if (failure is ApiFailure { Code: >= 400 and < 500 } || attempt >= 2) throw;
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct);
            }
        }
    }

    private async Task DropAsync(CancellationToken ct)
    {
        var lease = connected;
        connected = null;
        if (lease is null) return;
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
        catch (Exception problem) when (problem is IOException or HttpRequestException) { }
    }

    private async Task RunAsync(Func<Task> action, CancellationToken ct)
    {
        await guard.WaitAsync(ct);
        try { await action(); }
        catch (ApiFailure failure)
        {
            if (failure.Code == 401)
            {
                try { await DropAsync(ct); }
                catch (Exception problem) when (problem is IOException or TimeoutException) { }
                api?.Clear();
                Publish(new ClientView(Message: "Войдите с действующим аккаунтом."));
            }
            else if (failure.Detail.StartsWith("vip_", StringComparison.Ordinal))
            {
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
                        "email_in_use" => "Этот email уже используется.",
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
            Publish(current with
            {
                Stage = connected is null ? VpnStage.Error : VpnStage.Connected,
                Message = failure.Message == "broker_failure" ? "Системная служба VPN не выполнила команду."
                    : "Проверьте интернет, наличие системной службы и доступность VPN-сервера.",
            });
        }
        finally { guard.Release(); }
    }
}
