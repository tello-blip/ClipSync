package com.crosscopy.clipsync

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** Settings. The shared PC key is stored encrypted with a key that never leaves the Android Keystore. */
class Config(context: Context) {
    private val prefs = context.applicationContext.getSharedPreferences("clipsync", Context.MODE_PRIVATE)

    var btAddress: String?
        get() = prefs.getString("btAddress", null)
        set(v) = prefs.edit().putString("btAddress", v).apply()

    var pcName: String?
        get() = prefs.getString("pcName", null)
        set(v) = prefs.edit().putString("pcName", v).apply()

    /** The user pressed "Avvia" (and did not press "Ferma"): restart after reboot. */
    var enabled: Boolean
        get() = prefs.getBoolean("enabled", false)
        set(v) = prefs.edit().putBoolean("enabled", v).apply()

    /** Id of the last clipboard item applied, so a reconnect does not paste the same thing again. */
    var lastId: Long
        get() = prefs.getLong("lastId", 0)
        set(v) = prefs.edit().putLong("lastId", v).apply()

    fun key(): ByteArray? {
        val stored = prefs.getString("key", null) ?: return null
        return try {
            val data = Base64.decode(stored, Base64.NO_WRAP)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, keystoreKey(), GCMParameterSpec(128, data, 0, 12))
            cipher.doFinal(data, 12, data.size - 12)
        } catch (e: Exception) {
            null
        }
    }

    fun setKey(key: ByteArray) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, keystoreKey())
        val data = cipher.iv + cipher.doFinal(key)
        prefs.edit().putString("key", Base64.encodeToString(data, Base64.NO_WRAP)).putLong("lastId", 0).apply()
    }

    private fun keystoreKey(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        gen.init(
            KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build()
        )
        return gen.generateKey()
    }

    private companion object {
        const val ALIAS = "clipsync-master"
    }
}
