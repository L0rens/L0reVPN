package io.lorevpn

import okhttp3.OkHttpClient
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class ApiTest {
    @Test fun connectionUsesOneDeadlineAcrossCalls() {
        val attempt = ConnectAttempt()
        val first = attempt.remaining()
        val call = OkHttpClient().newCall(okhttp3.Request.Builder().url("https://example.org").build())
        attempt.bind(call)
        assertTrue(call.timeout().timeoutNanos() in 1L..first)
        attempt.cancel()
        assertTrue(call.isCanceled())
        assertEquals("connection_cancelled", assertThrows(ApiFailure::class.java) { attempt.remaining() }.detail)
        assertEquals("connection_timeout", assertThrows(ApiFailure::class.java) {
            ConnectAttempt(System.nanoTime() - 1).remaining()
        }.detail)
    }

    @Test fun restoreOnlyOnTransportOrNodeFailure() {
        assertTrue(canRestoreTunnel(ApiFailure(503, "tunnel_no_handshake")))
        assertTrue(canRestoreTunnel(java.net.SocketTimeoutException()))
        for (code in listOf(401, 403, 409, 429)) assertFalse(canRestoreTunnel(ApiFailure(code, "denied")))
        assertFalse(canRestoreTunnel(kotlinx.coroutines.CancellationException()))
    }

    @Test fun sessionCheckRetriesTransportButNotRevocation() = kotlinx.coroutines.runBlocking {
        var calls = 0
        val expiry = java.time.Instant.now().plusSeconds(90)
        val result = sessionCheck(expiry) {
            if (++calls == 1) throw java.net.SocketTimeoutException()
            "ok"
        }
        assertEquals("ok", result)
        assertEquals(2, calls)
        val failure = runCatching { sessionCheck<Unit>(expiry) {
            calls++
            throw ApiFailure(403, "vip_expired")
        } }.exceptionOrNull()
        assertTrue(failure is ApiFailure)
        assertEquals(3, calls)
    }

    @Test fun loginListAndRotateUseTheSameTlsOrigin() {
        val cert = HeldCertificate.Builder().commonName("localhost").addSubjectAlternativeName("localhost").build()
        val serverCertificates = HandshakeCertificates.Builder().heldCertificate(cert).build()
        val clientCertificates = HandshakeCertificates.Builder().addTrustedCertificate(cert.certificate).build()
        MockWebServer().use { server ->
            server.useHttps(serverCertificates.sslSocketFactory(), false)
            server.start()
            val records = mutableMapOf<String, String?>()
            val store = object : CredentialStore {
                override fun read(name: String) = records[name]
                override fun write(name: String, value: String?) { records[name] = value }
            }
            val client = OkHttpClient.Builder()
                .sslSocketFactory(clientCertificates.sslSocketFactory(), clientCertificates.trustManager).build()
            val api = Api(store, server.url("/api/"), client)
            server.enqueue(MockResponse().setBody("""{"access_token":"first","refresh_token":"refresh-one"}"""))
            api.login("test-member", "development-only-password")
            val login = server.takeRequest()
            assertEquals("/api/auth/login", login.path)
            val credentials = JSONObject(login.body.readUtf8())
            assertEquals("test-member", credentials.getString("login"))
            assertFalse(credentials.has("email"))
            assertEquals(listOf("refresh-one"), records.values.toList())

            api.attempt = ConnectAttempt(System.nanoTime() - 1)
            assertEquals("connection_timeout", assertThrows(ApiFailure::class.java) {
                api.authorized("servers")
            }.detail)
            assertEquals(1, server.requestCount)
            api.attempt = null
            server.enqueue(MockResponse().setResponseCode(401).setBody("""{"detail":"authentication_required"}"""))
            server.enqueue(MockResponse().setBody("""{"access_token":"second","refresh_token":"refresh-two"}"""))
            server.enqueue(MockResponse().setBody("""[
                {"id":"lt", "name":"Test", "country":"LT", "city":"Vilnius", "status":"online", "ping_ms":9,"load_percent":14,"connected_users":0}
            ]"""))
            val result = api.authorized("servers") as JSONArray
            val node = Node.from(result.getJSONObject(0))
            assertEquals("LT", node.country)
            assertEquals(0, node.connectedUsers)
            assertEquals("Bearer first", server.takeRequest().getHeader("Authorization"))
            val refresh = server.takeRequest()
            assertEquals("/api/auth/refresh", refresh.path)
            assertTrue(refresh.body.readUtf8().contains("refresh-one"))
            assertEquals("Bearer second", server.takeRequest().getHeader("Authorization"))
            assertEquals(listOf("refresh-two"), records.values.toList())
        }
    }
}
