package net.cortana.companion

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec
import org.json.JSONObject

internal class PrivateStore(context: Context) {
    private val preferences = context.getSharedPreferences("private", Context.MODE_PRIVATE)

    fun pairing(): Pairing? {
        val encoded = preferences.getString("pairing", null) ?: return null
        val bytes = Base64.decode(encoded, Base64.NO_WRAP)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, bytes, 0, 12))
        val data = JSONObject(cipher.doFinal(bytes, 12, bytes.size - 12).toString(Charsets.UTF_8))
        return Pairing.parse(data.getString("url"), data.getString("key"))
    }

    fun save(pairing: Pairing) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key())
        val content = JSONObject().put("url", pairing.base).put("key", pairing.key).toString()
        val encoded = Base64.encodeToString(cipher.iv + cipher.doFinal(content.toByteArray()), Base64.NO_WRAP)
        check(preferences.edit().putString("pairing", encoded).commit()) { "Could not save pairing." }
    }

    fun forget() {
        // Clearing the app's configuration also makes existing launcher shortcuts inert.
        preferences.edit().clear().apply()
    }

    fun shortcut(token: String): ShortcutAction? {
        val encoded = preferences.getString("shortcut:$token", null) ?: return null
        val json = JSONObject(encoded)
        return ShortcutAction(json.optString("device").ifEmpty { null }, DesiredState.valueOf(json.getString("desired")))
    }

    fun newShortcut(action: ShortcutAction): String {
        val id = "shortcut-id:${action.deviceId?.let { "device:$it" } ?: "sleep"}:${action.desired.name}"
        preferences.getString(id, null)?.let { return it }
        val token = UUID.randomUUID().toString()
        val data = JSONObject().put("device", action.deviceId.orEmpty()).put("desired", action.desired.name)
        check(preferences.edit().putString("shortcut:$token", data.toString()).putString(id, token).commit()) { "Could not save shortcut." }
        return token
    }

    private fun key(): SecretKey {
        val keystore = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        val alias = "cortana-private-api"
        (keystore.getKey(alias, null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").run {
            init(
                KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .build(),
            )
            generateKey()
        }
    }
}
