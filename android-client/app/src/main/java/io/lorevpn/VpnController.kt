package io.lorevpn

import android.app.Application
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.Network
import android.os.Build
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.runInterruptible
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.sync.withPermit
import org.amnezia.awg.backend.GoBackend
import org.amnezia.awg.backend.BackendException
import org.amnezia.awg.backend.Tunnel
import org.amnezia.awg.config.Config
import org.amnezia.awg.config.Interface
import org.amnezia.awg.config.Peer
import org.amnezia.awg.crypto.Key
import org.amnezia.awg.crypto.KeyPair
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.time.Instant
import java.time.OffsetDateTime
import java.util.concurrent.TimeUnit
import kotlin.math.roundToInt

private val ipv4Address = Regex("""(?:\d{1,3}\.){3}\d{1,3}""")
private val ipv6Address = Regex("""[0-9a-fA-F:.]{2,45}""")
private val replyTime = Regex("""\btime[=<]\s*([0-9]+(?:\.[0-9]+)?)\s*ms""")

/** Resolvers used inside the tunnel on every platform (same as the Windows client). */
internal const val TUNNEL_DNS = "1.1.1.1, 1.0.0.1"

/** Shown when the L0reVPN server could not be reached; cleared by the next successful refresh. */
internal const val NO_CONNECTION = "Нет связи с сервером L0reVPN. Проверь интернет и повтори."

class VpnApp : Application() {
    internal val controller by lazy { VpnController(this) }
}

internal class VpnController(private val app: Application) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val exclusive = Mutex()
    private val nativeLock = Any()
    @Volatile private var emergencyStopped = false
    @Volatile private var wanted: String? = null
    private val vault = Vault(app)
    private val preferences = app.getSharedPreferences("service", Context.MODE_PRIVATE)
    private val backend by lazy { GoBackend(app) }
    private val stateFlow = MutableStateFlow(VpnState())
    val state = stateFlow.asStateFlow()
    val address: String get() = BuildConfig.API_URL.ifBlank { preferences.getString("origin", "").orEmpty() }
    private var api: Api? = null
    private var account: String? = null
    private var active: Lease? = null
    private var heartbeat: Job? = null
    private var latencyProbe: Job? = null
    // The server the user wants; kept while the tunnel is down so it can be restored automatically.
    private var retryJob: Job? = null
    private var retries = 0
    private val events = ArrayDeque<String>()
    private val tunnel = object : Tunnel {
        override fun getName() = "l0revpn"
        override fun onStateChange(newState: Tunnel.State) {
            val reportedTunnel = this
            if (newState == Tunnel.State.DOWN) scope.launch {
                exclusive.withLock {
                    if (state.value.stage == Stage.Connected && backend.getState(reportedTunnel) == Tunnel.State.DOWN) {
                        stopActive()
                        stateFlow.update { it.copy(stage = Stage.Disconnected, connectedAt = null) }
                    }
                }
            }
        }
    }

    init {
        stateFlow.update {
            it.copy(autoReconnect = preferences.getBoolean("auto_reconnect", true), excludedApps = 0)
        }
        runCatching {
            app.getSystemService(ConnectivityManager::class.java).registerDefaultNetworkCallback(
                object : ConnectivityManager.NetworkCallback() {
                    override fun onAvailable(network: Network) {
                        // Back online or on another network: retry at once instead of waiting for the back-off.
                        if (retryJob?.isActive == true) {
                            note("network_available")
                            scheduleRetry(immediately = true)
                        }
                    }
                })
        }
        scope.launch {
            exclusive.withLock {
                try {
                    val origin = apiOrigin(address)
                    if (origin != null) {
                        api = Api(vault, origin)
                        if (api!!.restored()) loadAccount()
                    }
                } catch (_: Exception) {
                    stateFlow.update { it.copy(error = "Не удалось восстановить вход. Войдите снова.") }
                } finally {
                    stateFlow.update { it.copy(loading = false) }
                }
            }
        }
    }

    private fun submit(work: suspend () -> Unit) = scope.launch {
        exclusive.withLock {
            stateFlow.update { it.copy(error = null) }
            try {
                work()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (!emergencyStopped) applyFailure(failure)
            }
        }
    }

    private fun api() = api ?: throw ApiFailure(401, "authentication_required")

    fun authenticate(url: String, login: String, password: String) = submit {
        val origin = apiOrigin(url) ?: throw ApiFailure(422, "invalid_api_origin")
        val service = Api(vault, origin)
        service.login(login, password)
        if (BuildConfig.API_URL.isBlank()) preferences.edit().putString("origin", origin.toString()).apply()
        api = service
        loadAccount()
    }

    private fun loadAccount() {
        val info = api().authorized("me") as JSONObject
        account = info.getString("id")
        stateFlow.update { it.copy(login = info.getString("login"), stage = Stage.Disconnected) }
        loadCatalog()
    }

    private fun loadCatalog() {
        val vip = api().authorized("me/subscription") as JSONObject
        val status = vip.getString("status")
        val previous = state.value.nodes.associateBy { it.id }
        val nodes = if (status == "active") (api().authorized("servers") as JSONArray).objects().map { row ->
            val node = Node.from(row)
            val prior = previous[node.id]?.takeIf {
                it.currentIp == node.currentIp && it.wireguardPort == node.wireguardPort && node.status == "online"
            }
            node.copy(ping = prior?.ping)
        } else emptyList()
        if (status != "active") stopActive()
        stateFlow.update {
            it.copy(vip = status, vipExpiry = vip.optString("expires_at").takeUnless { value -> value == "null" || value.isBlank() },
                nodes = nodes, selected = it.selected?.takeIf { id -> nodes.any { node -> node.id == id } }
                    ?: nodes.firstOrNull { node -> node.status == "online" }?.id ?: nodes.firstOrNull()?.id,
                stage = if (status != "active" || it.stage == Stage.SubscriptionExpired) accessStage(status) else it.stage)
        }
        startLatencyProbe()
    }

    private fun startLatencyProbe() {
        latencyProbe?.cancel()
        val snapshot = state.value
        if (snapshot.nodes.isEmpty() || snapshot.stage !in listOf(Stage.Disconnected, Stage.Connected)) return
        val lease = active
        latencyProbe = scope.launch { measureCatalog(snapshot, lease) }
    }

    private suspend fun measureCatalog(snapshot: VpnState, lease: Lease?) {
        val slots = Semaphore(8)
        val measured = coroutineScope {
            snapshot.nodes.map { node ->
                async { slots.withPermit {
                    if (lease == null || lease.server == node.id) measureLatency(node, lease) else node
                } }
            }.awaitAll()
        }
        stateFlow.update { state ->
            if (state.nodes === snapshot.nodes && state.stage == snapshot.stage) state.copy(nodes = measured) else state
        }
    }

    private suspend fun measureLatency(node: Node, lease: Lease?): Node {
        if (node.status != "online") return node.copy(ping = null)
        val address = (if (lease == null) node.currentIp else lease.dns.substringBefore(',').trim())
            ?: return node.copy(ping = null)
        val command = when {
            ipv4Address.matches(address) -> "/system/bin/ping"
            ':' in address && ipv6Address.matches(address) -> "/system/bin/ping6"
            else -> return node.copy(ping = null)
        }
        // The tunnel DNS listener is reachable from peers even when the public endpoint is not.
        if (lease != null) return node.copy(ping = measureTcp(address, 53))

        val icmp = runInterruptible {
            try {
                val process = ProcessBuilder(command, "-n", "-c", "1", "-W", "1", address)
                    .redirectErrorStream(true).apply { environment()["LC_ALL"] = "C" }.start()
                try {
                    if (!process.waitFor(1500, TimeUnit.MILLISECONDS) || process.exitValue() != 0) return@runInterruptible null
                    val output = process.inputStream.bufferedReader().use { it.readText() }
                    replyTime.find(output)?.groupValues?.get(1)?.toDoubleOrNull()?.roundToInt()
                } finally {
                    process.destroyForcibly()
                }
            } catch (_: IOException) {
                null
            }
        }
        if (icmp != null) return node.copy(ping = icmp)
        val port = node.wireguardPort ?: return node.copy(ping = null)
        return node.copy(ping = measureTcp(address, port))
    }

    private suspend fun measureTcp(address: String, port: Int, source: String? = null): Int? = runInterruptible {
        try {
            Socket().use { socket ->
                if (source != null) socket.bind(InetSocketAddress(source, 0))
                val start = System.nanoTime()
                socket.connect(InetSocketAddress(address, port), 1_000)
                ((System.nanoTime() - start) / 1_000_000L).toInt()
            }
        } catch (_: IOException) {
            null
        }
    }

    fun select(server: String) {
        stateFlow.update { it.copy(selected = server) }
    }

    fun refresh() = submit { loadCatalog() }

    /**
     * The periodic catalog refresh. A network hiccup here is only noted: the next refresh, the heartbeat or
     * auto-reconnect follow by themselves, and an error every few minutes would only alarm the user.
     * An expired session or VIP still takes effect.
     */
    fun refreshQuietly() = scope.launch {
        exclusive.withLock {
            try {
                loadCatalog()
                if (state.value.error == NO_CONNECTION) stateFlow.update { it.copy(error = null) }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                val api = failure as? ApiFailure
                if (api != null && (api.code == 401 || api.detail.startsWith("vip_"))) applyFailure(failure)
                else note("background_refresh ${api?.let { "${it.code}_${it.detail}" } ?: failure.javaClass.simpleName}")
            }
        }
    }

    fun devices() = submit {
        val rows = (api().authorized("me/devices") as JSONArray).objects().map {
            Device(it.getString("id"), it.getString("device_name"), !it.isNull("revoked_at"))
        }
        stateFlow.update { it.copy(devices = rows) }
    }

    fun removeDevice(id: String) = submit {
        if (active?.device == id) stopActive()
        api().authorized("me/devices/$id", method = "DELETE")
        stateFlow.update { state -> state.copy(devices = state.devices.map { if (it.id == id) it.copy(revoked = true) else it }) }
    }

    fun logout() = submit {
        wanted = null
        cancelRetry()
        latencyProbe?.cancel()
        stopActive()
        try {
            api().authorized("auth/logout", obj())
        } finally {
            api?.clear()
            account = null
            stateFlow.value = VpnState(loading = false, autoReconnect = state.value.autoReconnect, excludedApps = state.value.excludedApps)
        }
    }

    fun denied() {
        stateFlow.update { it.copy(error = "Android не разрешил VPN. Подтвердите запрос при подключении.") }
    }

    fun connect() = submit {
        emergencyStopped = false
        val server = state.value.selected ?: throw ApiFailure(503, "server_unavailable")
        wanted = server
        cancelRetry()
        val previous = active?.server
        if (previous == server) return@submit
        if (previous != null) {
            stateFlow.update { it.copy(selected = previous) }
            loadCatalog()
            if (active == null) return@submit
            if (state.value.nodes.none { it.id == server && it.status == "online" }) {
                stateFlow.update { it.copy(selected = previous, error = "Новый узел недоступен. Остались на прежнем.") }
                return@submit
            }
        }
        latencyProbe?.cancel()
        stopActive()
        try {
            startMonitor()
            try {
                connectWithRetry(server, switching = previous != null)
            } catch (failure: Exception) {
                if (previous == null || !canRestoreTunnel(failure)) throw failure
                attemptedDown()
                connectWithRetry(previous, reconnect = true)
                stateFlow.update { it.copy(error = "Смена узла не удалась. Вернулись на прежний.") }
            }
            heartbeat = scope.launch { heartbeatLoop() }
            wanted = active?.server ?: server
        } catch (failure: Exception) {
            stopActive()
            runCatching { loadCatalog() }
            if (recoverable(failure)) scheduleRetry() else wanted = null
            throw failure
        }
    }

    private fun recoverable(failure: Exception): Boolean {
        val api = failure as? ApiFailure ?: return failure is IOException || failure is BackendException
        return api.code == 429 || api.code == 409 && api.detail == "peer_unavailable" || api.code >= 500
    }

    private fun note(event: String) {
        synchronized(events) {
            events.addLast("${Instant.now()} $event")
            while (events.size > 60) events.removeFirst()
        }
    }

    private fun cancelRetry() {
        retryJob?.cancel()
        retryJob = null
        retries = 0
        stateFlow.update { it.copy(retryAt = null) }
    }

    /** Keeps trying to restore the wanted server with a growing pause, until it works or the user stops it. */
    private fun scheduleRetry(immediately: Boolean = false) {
        if (emergencyStopped || !state.value.autoReconnect || wanted == null) return
        retryJob?.cancel()
        if (immediately) retries = 0
        val pause = if (immediately) 2L else retryDelaySeconds(++retries)
        stateFlow.update { it.copy(retryAt = Instant.now().plusSeconds(pause)) }
        retryJob = scope.launch {
            delay(pause * 1000)
            exclusive.withLock {
                val target = wanted ?: return@withLock
                if (active != null || state.value.login == null) return@withLock
                note("auto_reconnect $retries")
                stateFlow.update { it.copy(retryAt = null, error = null) }
                try {
                    startMonitor()
                    connectWithRetry(target, reconnect = true)
                    heartbeat = scope.launch { heartbeatLoop() }
                    retries = 0
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    stopActive()
                    applyFailure(failure)
                    if (recoverable(failure)) scope.launch { scheduleRetry() } else wanted = null
                }
            }
        }
    }

    fun setAutoReconnect(enabled: Boolean) {
        preferences.edit().putBoolean("auto_reconnect", enabled).apply()
        stateFlow.update { it.copy(autoReconnect = enabled) }
        if (!enabled) cancelRetry()
    }

    fun sites(): Set<String> = preferences.getStringSet("excluded_sites", null)?.toSet().orEmpty()

    fun saveSites(values: Set<String>) {
        val names = values.mapNotNull(SiteRoutes::normalize).take(20).toSet()
        preferences.edit().putStringSet("excluded_sites", names).apply()
    }

    /** Rebuilds the tunnel on the same server, for example to apply the split-tunnel list. */
    fun reconnect() = submit {
        val lease = active ?: return@submit
        attemptedDown()
        try {
            connectWithRetry(lease.server, reconnect = true)
        } catch (failure: Exception) {
            stopActive()
            if (recoverable(failure)) scheduleRetry()
            throw failure
        }
    }

    fun sendReport(comment: String) = scope.launch {
        stateFlow.update { it.copy(reportBusy = true, reportStatus = "Отправляю…") }
        val result = try {
            val payload = obj("platform" to "android", "app_version" to BuildConfig.VERSION_NAME,
                "details" to reportDetails().takeLast(16000).replace("\u0000", ""))
            comment.trim().replace("\u0000", "").take(1000).takeIf { it.isNotEmpty() }?.let { payload.put("comment", it) }
            api().authorized("reports", payload)
            "Отправлено. Администратор получит отчёт в Telegram."
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: ApiFailure) {
            if (failure.code == 429) "Слишком много отчётов. Попробуй позже."
            else "Не удалось отправить (HTTP ${failure.code}). Напиши администратору напрямую."
        } catch (failure: Exception) {
            "Не удалось отправить: сервер L0reVPN недоступен. Напиши администратору напрямую."
        }
        stateFlow.update { it.copy(reportBusy = false, reportStatus = result) }
    }

    fun clearReportStatus() = stateFlow.update { it.copy(reportStatus = null) }

    private fun reportDetails(): String {
        val current = state.value
        val node = { id: String? -> current.nodes.firstOrNull { it.id == id }?.let { "${it.name} (${it.city}, ${it.country}, ${it.status}, пинг ${it.ping ?: "—"} мс)" } ?: "—" }
        val lines = mutableListOf(
            "Приложение: L0reVPN ${BuildConfig.VERSION_NAME} (Android)",
            "Система: Android ${Build.VERSION.RELEASE} (API ${Build.VERSION.SDK_INT}), ${Build.MANUFACTURER} ${Build.MODEL}",
            "Состояние: ${current.stage}" + (current.error?.let { " — $it" } ?: ""),
            "Подключён к: " + (if (current.stage == Stage.Connected) node(current.selected) else "—") +
                (current.connectedAt?.let { ", с $it" } ?: ""),
            "Выбран: ${node(current.selected)}",
            "Автоповтор: " + (current.retryAt?.toString() ?: "нет"),
            "VIP: ${current.vip}" + (current.vipExpiry?.let { " до $it" } ?: ""),
            "Раздельный туннель: " + "сайтов: ${sites().size}",
            "Автопереподключение: " + if (current.autoReconnect) "включено" else "выключено",
            "Серверы: " + current.nodes.joinToString(", ") { "${it.name}=${it.status}/${it.ping ?: "—"}" },
            "",
            "События:",
        )
        synchronized(events) { lines.addAll(events) }
        return lines.joinToString("\n")
    }

    private suspend fun connectWithRetry(server: String, reconnect: Boolean = false, switching: Boolean = false) {
        var last: Exception = ApiFailure(503, "server_unavailable")
        repeat(MAX_ATTEMPTS) { attempt ->
            stateFlow.update {
                it.copy(stage = if (reconnect || attempt > 0) Stage.Reconnecting else Stage.Connecting)
            }
            try {
                loadCatalog()
                if (state.value.vip != "active") throw ApiFailure(403, "vip_" + state.value.vip)
                connectOnce(server)
                return
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (switching) throw failure
                last = failure
                if (failure is ApiFailure && (failure.code in 400..499 || failure.detail == "tunnel_no_traffic")) throw failure
                attemptedDown()
                if (attempt + 1 < MAX_ATTEMPTS) delay(1000L * (attempt + 1))
            }
        }
        throw last
    }

    private suspend fun connectOnce(server: String) {
        if (emergencyStopped) throw CancellationException("Emergency stop")
        val direct = SiteRoutes.resolve(sites())
        val id = account ?: throw ApiFailure(401, "authentication_required")
        val alias = "wireguard:${api().origin}:$id"
        val pair = vault.read(alias)?.let { KeyPair(Key.fromBase64(it)) } ?: KeyPair().also {
            vault.write(alias, it.privateKey.toBase64())
        }
        val device = (api().authorized("devices/register", obj(
            "device_name" to Build.MODEL.take(100), "platform" to "android", "platform_version" to Build.VERSION.RELEASE,
            "app_version" to BuildConfig.VERSION_NAME, "public_key" to pair.publicKey.toBase64(),
        )) as JSONObject).getString("id")
        val provisioned = api().authorized("devices/$device/provision", obj("server_id" to server)) as JSONObject
        val lease = Lease.from(api().authorized("config/client-session",
            clientSession = provisioned.getString("client_session_token")) as JSONObject)
        require(lease.device == device && lease.server == server && lease.expiry > Instant.now())
        active = lease
        emitEvent(lease, "connect_started")
        val config = Config.Builder()
            .setInterface(Interface.Builder().setKeyPair(pair).parseAddresses(lease.addresses)
                // Cloudflare through the tunnel: the node's own resolver (lease.dns) does not answer on some nodes.
                .parseDnsServers(TUNNEL_DNS).apply {
                lease.amnezia?.let { profile ->
                    setJunkPacketCount(profile.getInt("jc"))
                    setJunkPacketMinSize(profile.getInt("jmin"))
                    setJunkPacketMaxSize(profile.getInt("jmax"))
                    setInitPacketJunkSize(profile.getInt("s1"))
                    setResponsePacketJunkSize(profile.getInt("s2"))
                    setInitPacketMagicHeader(profile.getLong("h1").toString())
                    setResponsePacketMagicHeader(profile.getLong("h2").toString())
                    setUnderloadPacketMagicHeader(profile.getLong("h3").toString())
                    setTransportPacketMagicHeader(profile.getLong("h4").toString())
                }
            }.build())
            .addPeer(Peer.Builder().parseEndpoint(tunnelEndpoint(lease.endpoint)).parsePublicKey(lease.serverKey)
                .parseAllowedIPs(SiteRoutes.allowed(lease.routes, direct)).setPersistentKeepalive(lease.keepalive).build())
            .build()
        synchronized(nativeLock) {
            if (emergencyStopped) throw CancellationException("Emergency stop")
            if (backend.setState(tunnel, Tunnel.State.UP, config) != Tunnel.State.UP) throw ApiFailure(503, "server_unavailable")
        }
        val serverKey = Key.fromBase64(lease.serverKey)
        val deadline = System.nanoTime() + 18_000_000_000
        val tunnelDns = lease.dns.substringBefore(',').trim()
        val tunnelSource = lease.addresses.substringBefore(',').substringBefore('/').trim()
        while ((backend.getStatistics(tunnel).peer(serverKey)?.latestHandshakeEpochMillis() ?: 0L) == 0L) {
            if (System.nanoTime() > deadline) throw ApiFailure(503, "tunnel_no_handshake")
            if (ipv4Address.matches(tunnelDns) && ipv4Address.matches(tunnelSource) &&
                measureTcp(tunnelDns, 53, tunnelSource) != null) break
            delay(350)
        }
        val confirmed = try {
            sessionCheck(lease.expiry) { api().authorized("connections/validate", connection(lease)) as JSONObject }
        } catch (failure: IOException) {
            if (failure is ApiFailure) throw failure
            throw ApiFailure(503, "tunnel_no_traffic")
        }
        if (heartbeatRequiresReconnect(lease, confirmed.getString("endpoint"), confirmed.getString("server_public_key")) ||
            OffsetDateTime.parse(confirmed.getString("lease_expires_at")).toInstant() <= Instant.now())
            throw ApiFailure(503, "server_unavailable")
        synchronized(nativeLock) {
            if (emergencyStopped) throw CancellationException("Emergency stop")
            stateFlow.update { it.copy(stage = Stage.Connected, selected = server, connectedAt = Instant.now()) }
        }
        startLatencyProbe()
        emitEvent(lease, "connected")
    }

    private fun connection(lease: Lease) = obj("device_id" to lease.device, "server_id" to lease.server)

    private fun emitEvent(lease: Lease, type: String) {
        runCatching { api().authorized("connections/events", obj(
            "device_id" to lease.device, "server_id" to lease.server, "event_type" to type,
        )) }
    }

    private suspend fun heartbeatLoop() {
        while (scope.isActive) {
            delay(25_000)
            val keepGoing = exclusive.withLock {
                val lease = active ?: return@withLock false
                try {
                    val result = sessionCheck(lease.expiry) { api().authorized("connections/heartbeat", connection(lease)) as JSONObject }
                    val endpoint = result.getString("endpoint")
                    val key = result.getString("server_public_key")
                    if (heartbeatRequiresReconnect(lease, endpoint, key)) {
                        attemptedDown()
                        connectWithRetry(lease.server, reconnect = true)
                    } else {
                        active = lease.copy(expiry = OffsetDateTime.parse(result.getString("lease_expires_at")).toInstant())
                    }
                    true
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: Exception) {
                    attemptedDown()
                    val denied = failure is ApiFailure && failure.code in 400..499 && failure.code != 429
                    if (!denied) {
                        try {
                            connectWithRetry(lease.server, reconnect = true)
                            return@withLock true
                        } catch (retry: CancellationException) {
                            throw retry
                        } catch (retry: Exception) {
                            applyFailure(retry)
                        }
                    } else {
                        applyFailure(failure)
                    }
                    stopActive(cancelHeartbeat = false)
                    if (!denied || failure is ApiFailure && failure.code == 409 && failure.detail == "peer_unavailable") {
                        note("heartbeat_lost")
                        scheduleRetry()
                    } else wanted = null
                    false
                }
            }
            if (!keepGoing) break
        }
    }

    // Bypass the API-operation mutex: a dead network must not prevent local shutdown.
    fun emergencyDisconnect() {
        emergencyStopped = true
        wanted = null
        cancelRetry()
        heartbeat?.cancel()
        latencyProbe?.cancel()
        stateFlow.update { it.copy(stage = Stage.Disconnecting, retryAt = null) }
        scope.launch {
            val stopped = synchronized(nativeLock) {
                runCatching {
                    backend.setState(tunnel, Tunnel.State.DOWN, null)
                    backend.getState(tunnel) == Tunnel.State.DOWN
                }.getOrDefault(false)
            }
            if (stopped) {
                app.stopService(Intent(app, VpnMonitor::class.java))
                stateFlow.update { it.copy(stage = accessStage(it.vip), connectedAt = null, error = null) }
                exclusive.withLock {
                    if (emergencyStopped) stopActive()
                }
            } else {
                stateFlow.update { it.copy(stage = Stage.Error, error = "Не удалось остановить VPN. Отключите его в настройках Android.") }
            }
        }
    }

    fun disconnect() = submit {
        wanted = null
        cancelRetry()
        stateFlow.update { it.copy(stage = Stage.Disconnecting) }
        stopActive()
        stateFlow.update { it.copy(stage = accessStage(it.vip), connectedAt = null) }
    }

    private fun attemptedDown() {
        val lease = active
        active = null
        synchronized(nativeLock) { runCatching { backend.setState(tunnel, Tunnel.State.DOWN, null) } }
        if (lease != null) runCatching { api().authorized("connections/disconnect", connection(lease)) }
    }

    private fun stopActive(cancelHeartbeat: Boolean = true) {
        if (cancelHeartbeat) {
            heartbeat?.cancel()
            heartbeat = null
        }
        if (active != null) attemptedDown()
        app.stopService(Intent(app, VpnMonitor::class.java))
        stateFlow.update { it.copy(connectedAt = null) }
    }

    private fun startMonitor() {
        app.startForegroundService(Intent(app, VpnMonitor::class.java))
    }

    private fun applyFailure(failure: Exception) {
        note("failure ${(failure as? ApiFailure)?.let { "${it.code}_${it.detail}" } ?: failure.javaClass.simpleName}")
        val apiFailure = failure as? ApiFailure
        val detail = apiFailure?.detail.orEmpty()
        val nativeFailure = failure as? BackendException
        if (detail.startsWith("vip_")) {
            stopActive()
            stateFlow.update { it.copy(vip = detail.removePrefix("vip_"), nodes = emptyList(),
                selected = null, stage = Stage.SubscriptionExpired, error = null) }
            return
        }
        if (apiFailure?.code == 401 && state.value.login != null) {
            stopActive()
            api?.clear()
            account = null
            stateFlow.value = VpnState(loading = false, autoReconnect = state.value.autoReconnect, excludedApps = state.value.excludedApps, error = "Сессия истекла. Войдите снова.")
            return
        }
        val message = when (detail) {
            "site_route_limit" -> "Слишком много адресов для исключения. Сократи список сайтов и повтори."
            "invalid_api_origin" -> "Укажите адрес API с https://."
            "authentication_required" -> "Проверьте логин и пароль."
            "invalid_input" -> "Проверьте введённые данные."
            "device_revoked", "device_registration_denied", "peer_revoked", "peer_unavailable" -> "Доступ устройства отозван или сеанс закончился."
            "rate_limit" -> "Слишком много запросов. Повторите через минуту."
            "server_unavailable", "server_not_found" -> "Сервер недоступен. Выберите другой или повторите позже."
            "server_full" -> "Узел заполнен. Выбери другой узел."
            "tunnel_no_traffic" -> "VPN поднялся, но связь через него не проверилась. Выбери другой узел или повтори."
            "tunnel_no_handshake" -> "Узел не ответил. Выбери другой узел или повтори позже."
            else -> if (nativeFailure != null) "Android не смог запустить туннель AmneziaWG (${nativeFailure.reason})."
                else NO_CONNECTION
        }
        stateFlow.update {
            it.copy(error = message, stage = when {
                it.login == null -> Stage.AuthenticationRequired
                it.stage == Stage.Connected && active != null -> Stage.Connected
                apiFailure?.code == 503 -> Stage.ServerUnavailable
                else -> Stage.Error
            })
        }
    }
}
