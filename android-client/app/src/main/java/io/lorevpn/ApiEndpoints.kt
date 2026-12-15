package io.lorevpn

import android.content.Context
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.IOException
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress
import java.security.KeyFactory
import java.security.Signature
import java.security.spec.X509EncodedKeySpec
import java.util.Base64
import java.util.concurrent.TimeUnit

/**
 * Addresses of the API server that the app may connect to directly, next to what DNS says.
 * A stale DNS record must not take the service down. TLS is still checked against the API hostname,
 * so an address only decides where the connection goes, never whom the app trusts.
 *
 * Known addresses come from the build (deploy/api-endpoints.txt) and from a signed list
 * (api-endpoints.json, same key as the update manifests) refreshed from the API mirror and GitHub.
 */
internal object ApiEndpoints {
    const val FILE_NAME = "api-endpoints.json"
    private const val MAX_ADDRESSES = 8
    private const val GITHUB = "https://github.com/L0rens/L0reVPN/releases/download/api-endpoints/"
    private val ipv4 = Regex("""\A(?:\d{1,3}\.){3}\d{1,3}\z""")
    private val ipv6 = Regex("""\A[0-9a-fA-F:]{2,39}\z""")

    @Volatile private var cached: Pair<Long, List<InetAddress>>? = null
    @Volatile private var cacheFile: File? = null

    val built: List<InetAddress> by lazy { parse(BuildConfig.API_ADDRESSES) }

    /** Every known address: the newest signed list first, then the built-in ones. */
    fun all(): List<InetAddress> = ((cached?.second ?: emptyList()) + built).distinct()

    /** Parses "1.2.3.4, 2001:db8::1" (also ; | or spaces) without any DNS lookup. Private addresses are skipped. */
    fun parse(value: String?): List<InetAddress> = value.orEmpty()
        .split(',', ';', '|', ' ', '\n', '\r', '\t')
        .map { it.trim() }
        .filter { it.isNotEmpty() && (ipv4.matches(it) || ':' in it && ipv6.matches(it)) }
        .mapNotNull { runCatching { InetAddress.getByName(it) }.getOrNull() }
        .filter(::isPublic)
        .distinct()
        .take(MAX_ADDRESSES)

    private fun isPublic(address: InetAddress): Boolean = when (address) {
        is Inet4Address -> !(address.isAnyLocalAddress || address.isLoopbackAddress || address.isLinkLocalAddress ||
            address.isSiteLocalAddress || address.isMulticastAddress ||
            (address.address[0].toInt() and 0xFF) == 100 && (address.address[1].toInt() and 0xC0) == 64)
        is Inet6Address -> !(address.isAnyLocalAddress || address.isLoopbackAddress || address.isLinkLocalAddress ||
            address.isSiteLocalAddress || address.isMulticastAddress || (address.address[0].toInt() and 0xFE) == 0xFC)
        else -> false
    }

    /** Checks a signed list. Returns null when it is valid but for another API host. */
    fun verify(document: ByteArray, host: String, publicKey: String): Pair<Long, List<InetAddress>>? {
        val signed = JSONObject(String(document, Charsets.UTF_8))
        val payload = Base64.getDecoder().decode(signed.getString("payload"))
        val signature = Base64.getDecoder().decode(signed.getString("signature"))
        val key = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(Base64.getDecoder().decode(publicKey)))
        val verifier = Signature.getInstance("SHA256withECDSA")
        verifier.initVerify(key)
        verifier.update(payload)
        if (!verifier.verify(signature)) throw UpdateRejected("Endpoint list signature is invalid")
        val json = JSONObject(String(payload, Charsets.UTF_8))
        val serial = json.getLong("serial")
        val raw = json.getJSONArray("addresses")
        if (serial <= 0 || raw.length() !in 1..MAX_ADDRESSES) throw UpdateRejected("Endpoint list is invalid")
        if (!json.getString("host").equals(host, ignoreCase = true)) return null
        val addresses = parse((0 until raw.length()).joinToString(",") { raw.getString(it) })
        if (addresses.isEmpty()) throw UpdateRejected("Endpoint list is invalid")
        return serial to addresses
    }

    private fun host(): String? = apiOrigin(BuildConfig.API_URL)?.host

    /** Loads the stored list. Call once at start. */
    fun load(context: Context) {
        val file = File(context.filesDir, FILE_NAME)
        cacheFile = file
        val host = host() ?: return
        if (BuildConfig.UPDATE_PUBLIC_KEY.isBlank() || !file.isFile) return
        cached = runCatching { verify(file.readBytes(), host, BuildConfig.UPDATE_PUBLIC_KEY) }.getOrNull()
    }

    /** Stores a newer signed list. Returns true when the known addresses changed. */
    @Synchronized
    fun accept(document: ByteArray): Boolean {
        val host = host() ?: return false
        val file = cacheFile ?: return false
        val list = verify(document, host, BuildConfig.UPDATE_PUBLIC_KEY) ?: return false
        if ((cached?.first ?: 0L) >= list.first) return false
        val temporary = File(file.parentFile, "$FILE_NAME.tmp")
        temporary.writeBytes(document)
        if (!temporary.renameTo(file)) throw IOException("Could not store the endpoint list")
        cached = list
        return true
    }

    /** Fetches the newest signed list from the API mirror, then from GitHub. Never throws. */
    fun refresh() {
        if (BuildConfig.UPDATE_PUBLIC_KEY.isBlank()) return
        val origin = apiOrigin(BuildConfig.API_URL) ?: return
        val sources = listOf(
            origin.toString() + "updates/endpoints/" to apiClient(origin),
            GITHUB to OkHttpClient.Builder().connectTimeout(10, TimeUnit.SECONDS).callTimeout(30, TimeUnit.SECONDS).build(),
        )
        for ((base, client) in sources) {
            runCatching {
                client.newCall(Request.Builder().url(base + FILE_NAME).build()).execute().use { response ->
                    if (!response.isSuccessful) throw IOException("HTTP ${response.code}")
                    val output = ByteArrayOutputStream()
                    response.body?.byteStream()?.use { input ->
                        val buffer = ByteArray(4096)
                        while (true) {
                            val count = input.read(buffer)
                            if (count < 0) break
                            output.write(buffer, 0, count)
                            if (output.size() > 16 * 1024) throw UpdateRejected("Endpoint list is too large")
                        }
                    }
                    accept(output.toByteArray())
                }
            }
        }
    }
}
