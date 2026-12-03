package net.cortana.companion

import android.content.Context
import android.content.SharedPreferences
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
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

    fun dashboard(): String? = preferences.getString("dashboard", null)

    fun setDashboard(url: String?) {
        preferences.edit().putString("dashboard", url).apply()
    }

    fun alertPlacement(): AlertPlacement = AlertPlacement.fromPreference(preferences.getString(ALERT_PLACEMENT, null))

    fun setAlertPlacement(placement: AlertPlacement) {
        preferences.edit().putString(ALERT_PLACEMENT, placement.name).apply()
    }

    fun observeAlertPlacement(onChange: () -> Unit): AutoCloseable {
        val listener = SharedPreferences.OnSharedPreferenceChangeListener { _, key ->
            if (key == ALERT_PLACEMENT) onChange()
        }
        preferences.registerOnSharedPreferenceChangeListener(listener)
        return AutoCloseable { preferences.unregisterOnSharedPreferenceChangeListener(listener) }
    }

    fun seenAlerts(): Map<String, String> {
        val json = JSONObject(preferences.getString("seen-alerts", "{}") ?: "{}")
        return json.keys().asSequence().associateWith(json::getString)
    }

    fun saveSeenAlerts(values: Map<String, String>) {
        preferences.edit().putString("seen-alerts", JSONObject(values).toString()).apply()
    }

    fun tile(slot: Int): String? = preferences.getString("tile:$slot", null)

    fun setTile(slot: Int, id: String) {
        preferences.edit().putString("tile:$slot", id).apply()
    }

    fun tileIcon(slot: Int): TileIcon {
        val name = preferences.getString("tile-icon:$slot", null)
        return TileIcon.entries.firstOrNull { it.name == name } ?: TileIcon.default(slot)
    }

    fun setTileIcon(slot: Int, icon: TileIcon) {
        preferences.edit().putString("tile-icon:$slot", icon.name).apply()
    }

    fun widget(id: Int): ControlTarget? {
        val value = preferences.getString("widget:$id", null) ?: return null
        val widget = JSONObject(value)
        val deviceId = widget.optString("device").ifEmpty { null }
        val iconName = widget.optString("icon")
        val icon = if (deviceId == null) ControlTarget.Sleep.icon
            else (TileIcon.entries.find { it.name == iconName } ?: TileIcon.Device).drawable
        return ControlTarget(widget.getString("label"), deviceId, icon)
    }

    fun setWidget(id: Int, target: ControlTarget) {
        val icon = TileIcon.entries.find { it.drawable == target.icon }?.name
        val value = JSONObject().put("label", target.label).put("device", target.deviceId).put("icon", icon)
        preferences.edit().putString("widget:$id", value.toString()).apply()
    }

    fun deleteWidget(id: Int) {
        preferences.edit().remove("widget:$id").apply()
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

    private companion object {
        const val ALERT_PLACEMENT = "alert-placement"
    }
}
