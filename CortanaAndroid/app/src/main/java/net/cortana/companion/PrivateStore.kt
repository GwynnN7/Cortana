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
import org.json.JSONArray
import org.json.JSONObject

internal class PrivateStore(context: Context) {
    private val preferences = context.getSharedPreferences("private", Context.MODE_PRIVATE)

    fun pairing(): Pairing? {
        val encoded = preferences.getString("pairing", null) ?: return null
        synchronized(pairingCacheLock) {
            if (encoded == cachedPairingEncoded) return cachedPairing
        }
        val bytes = Base64.decode(encoded, Base64.NO_WRAP)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, bytes, 0, 12))
        val data = JSONObject(cipher.doFinal(bytes, 12, bytes.size - 12).toString(Charsets.UTF_8))
        val parsed = Pairing.parse(data.getString("url"), data.getString("key"))
        synchronized(pairingCacheLock) {
            cachedPairingEncoded = encoded
            cachedPairing = parsed
        }
        return parsed
    }

    fun hasPairing(): Boolean = preferences.contains("pairing")

    fun save(pairing: Pairing) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key())
        val content = JSONObject().put("url", pairing.base).put("key", pairing.key).toString()
        val encoded = Base64.encodeToString(cipher.iv + cipher.doFinal(content.toByteArray()), Base64.NO_WRAP)
        check(preferences.edit().putString("pairing", encoded).commit()) { "Could not save pairing." }
        synchronized(pairingCacheLock) {
            cachedPairingEncoded = encoded
            cachedPairing = pairing
        }
    }

    fun statusAlertsEnabled(): Boolean = preferences.getBoolean(STATUS_ALERTS_ENABLED, false)

    fun setStatusAlertsEnabled(enabled: Boolean) {
        if (preferences.contains(STATUS_ALERTS_ENABLED) && preferences.getBoolean(STATUS_ALERTS_ENABLED, false) == enabled) return
        preferences.edit().putBoolean(STATUS_ALERTS_ENABLED, enabled).apply()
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

    fun notificationActions(): List<ControlTarget> {
        val saved = preferences.getString(NOTIFICATION_ACTIONS, null) ?: return listOf(ControlTarget.Sleep)
        return runCatching {
            JSONArray(saved).let { array -> (0 until array.length()).map { readTarget(array.getString(it)) } }
        }.getOrDefault(emptyList()).take(MAX_NOTIFICATION_ACTIONS)
    }

    fun setNotificationActions(actions: List<ControlTarget>) {
        val encoded = JSONArray(actions.take(MAX_NOTIFICATION_ACTIONS).map(::writeTarget))
        preferences.edit().putString(NOTIFICATION_ACTIONS, encoded.toString()).apply()
    }

    fun observeNotificationActions(onChange: () -> Unit): AutoCloseable {
        val listener = SharedPreferences.OnSharedPreferenceChangeListener { _, key ->
            if (key == NOTIFICATION_ACTIONS) onChange()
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

    fun tile(slot: TileSlot): ControlTarget? {
        val saved = preferences.getString("tile-target:${slot.key}", null)
        if (saved != null) return saved.takeIf(String::isNotEmpty)?.let(::readTarget)
        val deviceId = preferences.getString("tile:${slot.key}", null) ?: return slot.initial
        val iconName = preferences.getString("tile-icon:${slot.key}", null)
        val icon = TileIcon.entries.firstOrNull { it.name == iconName } ?: TileIcon.default(slot.key)
        return ControlTarget(deviceId, deviceId, icon.drawable)
    }

    fun setTile(slot: TileSlot, target: ControlTarget?) {
        preferences.edit().putString("tile-target:${slot.key}", target?.let(::writeTarget).orEmpty()).apply()
    }

    fun phoneCharger(): PhoneChargerSettings {
        val encoded = preferences.getString("phone-charger", null) ?: return PhoneChargerSettings()
        val saved = JSONObject(encoded)
        return PhoneChargerSettings(
            enabled = saved.optBoolean("enabled"),
            deviceId = saved.optString("device").ifBlank { null },
            deviceName = saved.optString("name"),
            onBelow = saved.optInt("onBelow", -1).takeIf { it in 1..100 },
            offAt = saved.optInt("offAt", saved.optInt("offAbove", -1)).takeIf { it in 0..100 },
            offWhenStopped = saved.optBoolean("offWhenStopped"),
        )
    }

    fun setPhoneCharger(settings: PhoneChargerSettings) {
        val saved = JSONObject().put("enabled", settings.enabled).put("device", settings.deviceId)
            .put("name", settings.deviceName).put("onBelow", settings.onBelow).put("offAt", settings.offAt)
            .put("offWhenStopped", settings.offWhenStopped)
        preferences.edit().putString("phone-charger", saved.toString()).apply()
    }

    fun widget(id: Int): ControlTarget? = preferences.getString("widget:$id", null)?.let(::readTarget)

    fun setWidget(id: Int, target: ControlTarget) {
        preferences.edit().putString("widget:$id", writeTarget(target)).apply()
    }

    private fun readTarget(value: String): ControlTarget {
        val json = JSONObject(value)
        val deviceId = json.optString("device").ifEmpty { null }
        val automation = json.optBoolean("automation")
        val icon = TileIcon.entries.firstOrNull { it.name == json.optString("icon") }?.drawable ?: when {
            automation -> ControlTarget.Automation.icon
            deviceId == null -> ControlTarget.Sleep.icon
            else -> TileIcon.Device.drawable
        }
        return ControlTarget(json.getString("label"), deviceId, icon, automation)
    }

    private fun writeTarget(target: ControlTarget): String {
        val icon = TileIcon.entries.find { it.drawable == target.icon }?.name
        return JSONObject().put("label", target.label).put("device", target.deviceId)
            .put("automation", target.automation).put("icon", icon).toString()
    }

    fun deleteWidget(id: Int) {
        preferences.edit().remove("widget:$id").apply()
    }

    fun forget() {
        // Clearing the app's configuration also makes existing launcher shortcuts inert.
        synchronized(pairingCacheLock) {
            cachedPairingEncoded = null
            cachedPairing = null
        }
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
        const val NOTIFICATION_ACTIONS = "notification-actions"
        const val STATUS_ALERTS_ENABLED = "status-alerts-enabled"
        val pairingCacheLock = Any()
        var cachedPairingEncoded: String? = null
        var cachedPairing: Pairing? = null
    }
}

/** Android shows at most three action buttons under a notification */
internal const val MAX_NOTIFICATION_ACTIONS = 3
