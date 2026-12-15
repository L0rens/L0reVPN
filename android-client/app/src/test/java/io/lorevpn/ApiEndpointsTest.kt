package io.lorevpn

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress
import java.security.KeyPairGenerator
import java.security.PrivateKey
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64

class ApiEndpointsTest {
    private val keys = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
    private val publicKey = Base64.getEncoder().encodeToString(keys.public.encoded)

    private fun list(host: String, serial: Long, vararg addresses: String, key: PrivateKey = keys.private): ByteArray {
        val payload = """{"host":"$host","serial":$serial,"addresses":[${addresses.joinToString(",") { "\"$it\"" }}]}""".toByteArray()
        val signature = Signature.getInstance("SHA256withECDSA").apply { initSign(key); update(payload) }.sign()
        val encoder = Base64.getEncoder()
        return """{"payload":"${encoder.encodeToString(payload)}","signature":"${encoder.encodeToString(signature)}"}""".toByteArray()
    }

    @Test fun parsesLiteralAddressesOnly() {
        val parsed = ApiEndpoints.parse("104.143.207.93, 2605:e440:17::20; 10.0.0.1 | example.com 192.168.1.1")
        assertEquals(listOf(InetAddress.getByName("104.143.207.93"), InetAddress.getByName("2605:e440:17::20")), parsed)
        assertTrue(ApiEndpoints.parse("").isEmpty())
    }

    @Test fun acceptsOnlySignedListsForTheSameHost() {
        val verified = ApiEndpoints.verify(list("vpn.test", 7, "104.143.207.93"), "VPN.test", publicKey)
        assertEquals(7L, verified?.first)
        assertEquals(listOf(InetAddress.getByName("104.143.207.93")), verified?.second)
        assertNull(ApiEndpoints.verify(list("vpn.test", 7, "104.143.207.93"), "other.test", publicKey))
        val other = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        assertThrows(UpdateRejected::class.java) {
            ApiEndpoints.verify(list("vpn.test", 8, "1.2.3.4", key = other.private), "vpn.test", publicKey)
        }
        assertThrows(UpdateRejected::class.java) { ApiEndpoints.verify(list("vpn.test", 9, "10.0.0.1"), "vpn.test", publicKey) }
    }
}
