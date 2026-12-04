package io.lorevpn

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

internal interface CredentialStore {
    fun read(name: String): String?
    fun write(name: String, value: String?)
}

internal class Vault(context: Context) : CredentialStore {
    private val store = context.getSharedPreferences("private_records", Context.MODE_PRIVATE)
    private val alias = "lorevpn.credentials.v1"

    @Synchronized
    private fun key(): SecretKey {
        val keystore = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        return (keystore.getKey(alias, null) as? SecretKey) ?:
            KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").run {
                init(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .build())
                generateKey()
            }
    }

    override fun read(name: String): String? {
        val encoded = store.getString(name, null) ?: return null
        return runCatching {
            val value = Base64.decode(encoded, Base64.NO_WRAP)
            require(value.size > 12)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, value, 0, 12))
            cipher.updateAAD(name.toByteArray())
            cipher.doFinal(value, 12, value.size - 12).decodeToString()
        }.getOrNull()
    }

    override fun write(name: String, value: String?) {
        val edit = store.edit()
        if (value == null) {
            edit.remove(name)
        } else {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.ENCRYPT_MODE, key())
            cipher.updateAAD(name.toByteArray())
            edit.putString(name, Base64.encodeToString(cipher.iv + cipher.doFinal(value.toByteArray()), Base64.NO_WRAP))
        }
        check(edit.commit()) { "secure_storage_unavailable" }
    }
}
