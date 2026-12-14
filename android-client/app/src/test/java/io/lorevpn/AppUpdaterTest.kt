package io.lorevpn

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64

class AppUpdaterTest {
    private val keys = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
    private val publicKey = Base64.getEncoder().encodeToString(keys.public.encoded)

    private fun manifest(payload: String, signWith: java.security.PrivateKey = keys.private): ByteArray {
        val signature = Signature.getInstance("SHA256withECDSA").apply { initSign(signWith); update(payload.toByteArray()) }.sign()
        val encoder = Base64.getEncoder()
        return """{"payload":"${encoder.encodeToString(payload.toByteArray())}","signature":"${encoder.encodeToString(signature)}"}"""
            .toByteArray()
    }

    private val payload = """{"version":"0.1.8","size":1000,"sha256":"${"a".repeat(64)}","parts":["android-part-00.bin"],"code":9}"""

    @Test fun acceptsNewerSignedRelease() {
        val release = AppUpdater.verify(manifest(payload), 8, publicKey)
        assertEquals("0.1.8", release?.version)
        assertEquals(listOf("android-part-00.bin"), release?.parts)
    }

    @Test fun ignoresSameOrOlderVersion() {
        assertNull(AppUpdater.verify(manifest(payload), 9, publicKey))
    }

    @Test fun rejectsForeignSignature() {
        val other = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        assertThrows(UpdateRejected::class.java) { AppUpdater.verify(manifest(payload, other.private), 8, publicKey) }
    }

    @Test fun rejectsUnsafePartNames() {
        val bad = payload.replace("android-part-00.bin", "../evil.bin")
        assertThrows(UpdateRejected::class.java) { AppUpdater.verify(manifest(bad), 8, publicKey) }
    }
}
