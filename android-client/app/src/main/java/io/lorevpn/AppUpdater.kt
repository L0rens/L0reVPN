package io.lorevpn

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.Settings
import androidx.core.content.FileProvider
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.Dns
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.io.File
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.UnknownHostException
import java.security.KeyFactory
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.X509EncodedKeySpec
import java.util.Base64
import java.util.concurrent.TimeUnit

internal data class AppRelease(
    val version: String,
    val code: Int,
    val size: Long,
    val sha256: String,
    val parts: List<String>,
)

internal class UpdateRejected(message: String) : IOException(message)

/**
 * Self-update. Sources in order: the mirror on our own API server (reachable in Russia directly or through
 * the relay, GitHub is blocked there), then the "android-latest" GitHub release. CI publishes android-update.json, signed with the
 * same ECDSA P-256 key as the desktop manifests, and the APK split into parts. The APK is checked against
 * the signed size and SHA-256 before Android's installer is opened; Android itself also refuses an APK
 * signed with a different key than the installed app.
 */
internal class AppUpdater(private val context: Context) {
    private val source = BuildConfig.UPDATE_URL.trimEnd('/') + "/"
    private val client = OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(60, TimeUnit.SECONDS)
        .callTimeout(5, TimeUnit.MINUTES)
        .followRedirects(true)
        .followSslRedirects(false)
        .build()

    private val sources: MutableList<Pair<String, OkHttpClient>> = mutableListOf<Pair<String, OkHttpClient>>().apply {
        apiOrigin(BuildConfig.API_URL)?.let { api -> add(api.toString() + "updates/android/" to mirrorClient(api.host)) }
        add(source to client)
    }

    private fun mirrorClient(host: String): OkHttpClient {
        val builder = client.newBuilder().followRedirects(false)
        if (BuildConfig.API_RELAY_IP.isNotBlank()) {
            val relay = InetAddress.getByName(BuildConfig.API_RELAY_IP)
            builder.dns(object : Dns {
                override fun lookup(hostname: String): List<InetAddress> {
                    if (hostname != host) return Dns.SYSTEM.lookup(hostname)
                    val resolved = try { Dns.SYSTEM.lookup(hostname) } catch (_: UnknownHostException) { emptyList() }
                    return (resolved.take(1) + relay + resolved.drop(1)).distinct()
                }
            })
        }
        return builder.build()
    }

    val enabled get() = BuildConfig.UPDATE_PUBLIC_KEY.isNotBlank() && source.startsWith("https://")

    suspend fun check(): AppRelease? = withContext(Dispatchers.IO) {
        if (!enabled) return@withContext null
        var last: Exception = IOException("No update source")
        for (candidate in sources.toList()) {
            try {
                val manifest = fetch(candidate, "android-update.json", MANIFEST_LIMIT.toLong())
                val release = verify(manifest, BuildConfig.VERSION_CODE, BuildConfig.UPDATE_PUBLIC_KEY)
                sources.remove(candidate)
                sources.add(0, candidate)
                return@withContext release
            } catch (failure: Exception) {
                if (failure !is IOException && failure !is org.json.JSONException && failure !is IllegalArgumentException &&
                    failure !is java.security.GeneralSecurityException) throw failure
                last = failure
            }
        }
        throw last
    }

    suspend fun download(release: AppRelease, progress: (Int) -> Unit): File = withContext(Dispatchers.IO) {
        val directory = File(context.cacheDir, "update").apply { deleteRecursively(); mkdirs() }
        val apk = File(directory, "L0reVPN.apk")
        val digest = MessageDigest.getInstance("SHA-256")
        var downloaded = 0L
        apk.outputStream().use { output ->
            for (part in release.parts) {
                val chunk = fetchPart(part, release.size - downloaded)
                downloaded += chunk.size
                output.write(chunk)
                digest.update(chunk)
                progress((100 * downloaded / release.size).toInt())
            }
        }
        val hash = digest.digest().joinToString("") { "%02x".format(it) }
        if (downloaded != release.size || !MessageDigest.isEqual(hash.toByteArray(), release.sha256.toByteArray())) {
            apk.delete()
            throw UpdateRejected("Downloaded APK does not match the signed release")
        }
        apk
    }

    /** Android 8+ asks once to allow installs from L0reVPN. */
    fun canInstall(): Boolean = context.packageManager.canRequestPackageInstalls()

    fun allowInstallsIntent(): Intent =
        Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}"))
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)

    fun installIntent(apk: File): Intent {
        val uri = FileProvider.getUriForFile(context, "${context.packageName}.updates", apk)
        return Intent(Intent.ACTION_VIEW)
            .setDataAndType(uri, "application/vnd.android.package-archive")
            .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
    }

    /** One part from the preferred source; another source is tried when it fails (parts are at most 32 MB). */
    private fun fetchPart(name: String, remaining: Long): ByteArray {
        var last: IOException = IOException("No update source")
        for (candidate in sources.toList()) {
            try {
                return fetch(candidate, name, remaining, "Update is larger than signed")
            } catch (rejected: UpdateRejected) {
                throw rejected
            } catch (failure: IOException) {
                last = failure
            }
        }
        throw last
    }

    private fun fetch(from: Pair<String, OkHttpClient>, name: String, limit: Long,
                      tooLarge: String = "Manifest is too large"): ByteArray {
        val (base, http) = from
        http.newCall(Request.Builder().url(base + name).build()).execute().use { response ->
            if (!response.isSuccessful) throw IOException("HTTP ${response.code}")
            val body = response.body ?: throw IOException("Empty response")
            if (body.contentLength() > limit) throw UpdateRejected(tooLarge)
            val output = ByteArrayOutputStream()
            body.byteStream().use { input ->
                val buffer = ByteArray(64 * 1024)
                while (true) {
                    val count = input.read(buffer)
                    if (count < 0) break
                    output.write(buffer, 0, count)
                    if (output.size() > limit) throw UpdateRejected(tooLarge)
                }
            }
            if (output.size() == 0) throw IOException("Empty response")
            return output.toByteArray()
        }
    }

    companion object {
        private const val MANIFEST_LIMIT = 16 * 1024
        private const val APK_LIMIT = 256L * 1024 * 1024
        private val partName = Regex("""\A[a-z0-9][a-z0-9-]{0,80}\.bin\z""")
        private val versionName = Regex("""\A[0-9]+(\.[0-9]+){1,3}\z""")
        private val hex = Regex("""\A[0-9a-f]{64}\z""")

        /** Returns the release if the signature is valid and it is newer than [currentCode]. */
        fun verify(manifest: ByteArray, currentCode: Int, publicKey: String): AppRelease? {
            val signed = JSONObject(String(manifest, Charsets.UTF_8))
            val payload = Base64.getDecoder().decode(signed.getString("payload"))
            val signature = Base64.getDecoder().decode(signed.getString("signature"))
            val key = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(Base64.getDecoder().decode(publicKey)))
            val verifier = Signature.getInstance("SHA256withECDSA")
            verifier.initVerify(key)
            verifier.update(payload)
            if (!verifier.verify(signature)) throw UpdateRejected("Update signature is invalid")

            val json = JSONObject(String(payload, Charsets.UTF_8))
            val partsJson = json.getJSONArray("parts")
            val release = AppRelease(
                version = json.getString("version"),
                code = json.getInt("code"),
                size = json.getLong("size"),
                sha256 = json.getString("sha256"),
                parts = (0 until partsJson.length()).map { partsJson.getString(it) },
            )
            if (!versionName.matches(release.version) || release.code <= 0 ||
                release.size !in 1..APK_LIMIT || !hex.matches(release.sha256) ||
                release.parts.isEmpty() || release.parts.size > 16 || release.parts.toSet().size != release.parts.size ||
                release.parts.any { !partName.matches(it) }) throw UpdateRejected("Update metadata is invalid")
            return release.takeIf { it.code > currentCode }
        }
    }
}
