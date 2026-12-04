package io.lorevpn

import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONArray
import org.json.JSONObject
import org.json.JSONTokener
import java.io.IOException
import java.util.concurrent.TimeUnit

internal fun obj(vararg values: Pair<String, Any>): JSONObject = JSONObject(mapOf(*values))
internal fun JSONArray.objects() = (0 until length()).map { getJSONObject(it) }

internal class ApiFailure(val code: Int, val detail: String) : IOException(detail)

internal class Api(
    private val vault: CredentialStore, val origin: HttpUrl,
    private val client: OkHttpClient = OkHttpClient.Builder()
        .callTimeout(10, TimeUnit.SECONDS)
        .followRedirects(false)
        .followSslRedirects(false)
        .build(),
) {
    private var access: String? = null
    private val json = "application/json".toMediaType()
    private val credential = "refresh:${origin}"

    @Synchronized
    fun login(email: String, password: String) {
        save(send("auth/login", obj("email" to email, "password" to password)) as JSONObject)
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

    fun public(path: String, data: JSONObject) = send(path, data)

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
        if (accessToken != null) request.header("Authorization", "Bearer $accessToken")
        if (clientSession != null) request.header("X-Client-Session", clientSession)
        client.newCall(request.build()).execute().use { response ->
            val text = response.body?.string().orEmpty()
            if (!response.isSuccessful) {
                val detail = runCatching { JSONObject(text).getString("detail") }.getOrDefault("request_failed")
                throw ApiFailure(response.code, detail)
            }
            return if (text.isBlank()) JSONObject() else JSONTokener(text).nextValue()
        }
    }
}

internal fun apiOrigin(text: String): HttpUrl? {
    val parsed = text.trim().toHttpUrlOrNull() ?: return null
    if (!parsed.isHttps || parsed.username.isNotEmpty() || parsed.password.isNotEmpty() ||
        parsed.query != null || parsed.fragment != null || parsed.encodedPath !in setOf("/", "/api", "/api/")) return null
    return parsed.newBuilder().encodedPath("/api/").build()
}
