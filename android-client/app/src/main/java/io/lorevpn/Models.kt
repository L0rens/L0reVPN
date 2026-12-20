package io.lorevpn

import org.json.JSONObject
import java.time.Instant
import java.time.OffsetDateTime

internal enum class Stage {
    Disconnected, Connecting, Connected, Disconnecting, Reconnecting, Error,
    SubscriptionExpired, ServerUnavailable, AuthenticationRequired,
}

internal data class Node(
    val id: String, val name: String, val country: String, val city: String,
    val status: String, val ping: Int?, val connectedUsers: Int? = null, val protocol: String = "wireguard",
    val currentIp: String? = null, val vpnTrafficBps: Long? = null,
    val wireguardPort: Int? = null,
    /** The administrators' limit of simultaneous users on this node is reached. */
    val full: Boolean = false,
) {
    companion object {
        fun from(json: JSONObject) = Node(json.getString("id"), json.getString("name"),
            json.getString("country"), json.getString("city"), json.getString("status"),
            null, json.optInt("connected_users", -1).takeIf { it >= 0 }, json.optString("protocol", "wireguard"),
            json.optString("current_ip").takeUnless { json.isNull("current_ip") },
            json.optLong("vpn_traffic_bps", -1).takeIf { it >= 0 },
            json.optInt("wireguard_port", -1).takeIf { it in 1..65535 },
            full = json.optBoolean("is_full", false))
    }
}

internal data class Device(val id: String, val name: String, val revoked: Boolean)

internal data class VpnState(
    val loading: Boolean = true,
    val login: String? = null,
    val vip: String = "pending",
    val vipExpiry: String? = null,
    val nodes: List<Node> = emptyList(),
    val devices: List<Device> = emptyList(),
    val selected: String? = null,
    val stage: Stage = Stage.AuthenticationRequired,
    val connectedAt: Instant? = null,
    val error: String? = null,
    /** When the next automatic reconnect attempt runs; null when none is pending. */
    val retryAt: Instant? = null,
    val autoReconnect: Boolean = true,
    /** Number of apps that bypass the VPN (split tunnelling). */
    val excludedApps: Int = 0,
    val reportBusy: Boolean = false,
    val reportStatus: String? = null,
)

/** A launchable app the user can route past the VPN. */
internal data class InstalledApp(val packageName: String, val label: String)

/** Back-off between automatic reconnect attempts: 10, 20, 40, 80 and then every 120 seconds. */
internal fun retryDelaySeconds(attempt: Int): Long = minOf(120L, 10L shl (attempt - 1).coerceIn(0, 4))

internal data class Lease(val server: String, val device: String, val endpoint: String, val serverKey: String,
                          val expiry: Instant, val addresses: String, val dns: String, val routes: String, val keepalive: Int,
                          val amnezia: JSONObject? = null) {
    companion object {
        fun from(json: JSONObject): Lease {
            fun strings(name: String): String {
                val list = json.getJSONArray(name)
                return (0 until list.length()).joinToString(", ") { list.getString(it) }
            }
            return Lease(json.getString("server_id"), json.getString("device_id"), json.getString("endpoint"),
                json.getString("server_public_key"), OffsetDateTime.parse(json.getString("lease_expires_at")).toInstant(),
                strings("addresses"), strings("dns"), strings("allowed_ips"), json.getInt("keepalive_seconds"), json.optJSONObject("amnezia"))
        }
    }
}

internal const val MAX_ATTEMPTS = 3

internal fun heartbeatRequiresReconnect(old: Lease, endpoint: String, key: String) =
    old.endpoint != endpoint || old.serverKey != key

private val managedEndpointPattern = Regex("""(\d{1,3})-(\d{1,3})-(\d{1,3})-(\d{1,3})\.sslip\.io:(\d{1,5})""",
    RegexOption.IGNORE_CASE)

internal fun tunnelEndpoint(endpoint: String): String {
    val match = managedEndpointPattern.matchEntire(endpoint) ?: return endpoint
    val octets = match.groupValues.subList(1, 5)
    if (octets.any { it.toInt() !in 0..255 || it != it.toInt().toString() }) return endpoint
    val port = match.groupValues[5]
    return if (port.toInt() in 1..65535) octets.joinToString(".") + ":" + port else endpoint
}

internal fun accessStage(subscription: String): Stage =
    if (subscription == "active") Stage.Disconnected else Stage.SubscriptionExpired
