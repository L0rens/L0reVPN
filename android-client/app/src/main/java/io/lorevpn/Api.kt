package io.lorevpn

import okhttp3.ConnectionPool
import okhttp3.HttpUrl
import okhttp3.Dns
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONArray
import org.json.JSONObject
import org.json.JSONTokener
import java.io.IOException
import java.net.InetAddress
import java.net.UnknownHostException
import java.util.concurrent.TimeUnit

internal fun obj(vararg values: Pair<String, Any>): JSONObject = JSONObject(mapOf(*values))
internal fun JSONArray.objects() = (0 until length()).map { getJSONObject(it) }

internal class ApiFailure(val code: Int, val detail: String) : IOException(detail)

// Only repeat a session check or renewal. Never replay a login or provisioning request.
internal suspend fun <T> sessionCheck(expiry: java.time.Instant, request: () -> T): T {
    return try {
        request()
    } catch (failure: IOException) {
        if (failure is ApiFailure && failure.code !in 502..504 ||
            expiry <= java.time.Instant.now().plusSeconds(16)) throw failure
        kotlinx.coroutines.delay(750)
        request()
    }
}

internal fun canRestoreTunnel(failure: Exception): Boolean = when (failure) {
    is ApiFailure -> failure.code in 502..504
    is IOException -> true
    else -> false
}

// One monotonic budget shared across all requests of a connection attempt.
internal class ConnectAttempt(private val end: Long = System.nanoTime() + 15_000_000_000L) {
    @Volatile var cancelled = false
        private set
    @Volatile private var current: okhttp3.Call? = null

    fun cancel() {
        cancelled = true
        current?.cancel()
    }

    fun remaining(): Long {
        if (cancelled) throw ApiFailure(499, "connection_cancelled")
        return (end - System.nanoTime()).also {
            if (it <= 0) throw ApiFailure(503, "connection_timeout")
        }
    }

    fun bind(call: okhttp3.Call) {
        current = call
        call.timeout().timeout(remaining(), TimeUnit.NANOSECONDS)
    }
}

internal class Api(
    private val vault: CredentialStore, val origin: HttpUrl,
    private val client: OkHttpClient = apiClient(origin),
) {
    @Volatile var attempt: ConnectAttempt? = null
    private var access: String? = null
    private val json = "application/json".toMediaType()
    private val credential = "refresh:${origin}"

    @Synchronized
    fun login(login: String, password: String) {
        save(send("auth/login", obj("login" to login, "password" to password)) as JSONObject)
    }

    @Synchronized
    fun restored(): Boolean {
        if (vault.read(credential) == null) return false
        return try {
            refresh()
            true
        } catch (failure: ApiFailure) {
            if (failure.code == 401) clear()
            if (failure.code == 401) false else throw failure
        }
    }

    @Synchronized
    fun clear() {
        access = null
        vault.write(credential, null)
    }

    @Synchronized
    fun authorized(path: String, data: JSONObject? = null, method: String = if (data == null) "GET" else "POST",
                   clientSession: String? = null): Any {
        if (access == null) refresh()
        try {
            return send(path, data, method, access, clientSession)
        } catch (failure: ApiFailure) {
            if (failure.code != 401) throw failure
            try {
                refresh()
            } catch (refreshFailure: ApiFailure) {
                if (refreshFailure.code == 401) clear()
                throw refreshFailure
            }
            return send(path, data, method, access, clientSession)
        }
    }

    private fun save(result: JSONObject) {
        vault.write(credential, result.getString("refresh_token"))
        access = result.getString("access_token")
    }

    private fun refresh() {
        val token = vault.read(credential) ?: throw ApiFailure(401, "authentication_required")
        save(send("auth/refresh", obj("refresh_token" to token)) as JSONObject)
    }

    private fun send(path: String, body: JSONObject?, method: String = if (body == null) "GET" else "POST",
                     accessToken: String? = null, clientSession: String? = null): Any {
        val url = origin.newBuilder().addPathSegments(path).build()
        val request = Request.Builder().url(url)
            .method(method, body?.toString()?.toRequestBody(json) ?: if (method == "POST") "{}".toRequestBody(json) else null)
            .header("Accept", "application/json")
            .header("X-VPN-Amneziawg", "1")
        if (accessToken != null) request.header("Authorization", "Bearer $accessToken")
        if (clientSession != null) request.header("X-Client-Session", clientSession)
        val call = client.newCall(request.build())
        if (path == "connections/disconnect" || path == "connections/events") {
            call.timeout().timeout(minOf(attempt?.remaining() ?: Long.MAX_VALUE, 1_500_000_000L), TimeUnit.NANOSECONDS)
        } else attempt?.bind(call)
        call.execute().use { response ->
            val text = response.body?.string().orEmpty()
            if (!response.isSuccessful) {
                val detail = runCatching { JSONObject(text).getString("detail") }.getOrDefault("request_failed")
                throw ApiFailure(response.code, detail)
            }
            return if (text.isBlank()) JSONObject() else JSONTokener(text).nextValue()
        }
    }
}

internal fun apiClient(origin: HttpUrl): OkHttpClient {
    val builder = OkHttpClient.Builder()
        .connectTimeout(3, TimeUnit.SECONDS)
        // Some providers accept the TCP connection to a blocked address and then drop the TLS handshake:
        // a short read timeout fails that address so OkHttp moves on to the next known one.
        .readTimeout(10, TimeUnit.SECONDS)
        .callTimeout(25, TimeUnit.SECONDS)
        .followRedirects(false)
        .followSslRedirects(false)
        // Do not keep idle connections: ones opened before the VPN starts are bound to the
        // underlying network and hang once the tunnel takes over the default route.
        .connectionPool(ConnectionPool(0, 1, TimeUnit.SECONDS))
    if (origin == apiOrigin(BuildConfig.API_URL)) {
        val relay = ApiEndpoints.parse(BuildConfig.API_RELAY_IP)
        // Next to DNS, try every known address of the API server (a stale DNS record must not take the
        // service down). OkHttp moves on to the next address when a connection fails within connectTimeout.
        builder.dns(object : Dns {
            override fun lookup(hostname: String): List<InetAddress> {
                if (hostname != origin.host) return Dns.SYSTEM.lookup(hostname)
                val resolved = try { Dns.SYSTEM.lookup(hostname) } catch (_: UnknownHostException) { emptyList() }
                // Known addresses first: DNS can be stale (that happened), and OkHttp tries the list in order,
                // remembering which addresses failed for the next requests.
                val addresses = (ApiEndpoints.all() + relay + resolved).distinct()
                if (addresses.isEmpty()) throw UnknownHostException(hostname)
                return addresses
            }
        })
    }
    return builder.build()
}

internal fun apiOrigin(text: String): HttpUrl? {
    val parsed = text.trim().toHttpUrlOrNull() ?: return null
    if (!parsed.isHttps || parsed.username.isNotEmpty() || parsed.password.isNotEmpty() ||
        parsed.query != null || parsed.fragment != null || parsed.encodedPath !in setOf("/", "/api", "/api/")) return null
    return parsed.newBuilder().encodedPath("/api/").build()
}
