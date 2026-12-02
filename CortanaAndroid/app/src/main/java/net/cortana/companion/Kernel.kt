package net.cortana.companion

import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URI
import java.net.URLEncoder
import org.json.JSONObject

internal data class Pairing(val base: URI, val key: String) {
    companion object {
        fun parse(base: String, key: String): Pairing {
            val uri = URI(base.trim())
            require(uri.scheme in listOf("https", "http") && !uri.host.isNullOrBlank() &&
                uri.rawUserInfo == null && uri.rawQuery == null && uri.rawFragment == null) {
                "Enter the private Kernel API URL, including /api/ if your dashboard uses it."
            }
            require(key.isNotBlank() && key.none { it.isISOControl() }) { "Enter the Kernel API key." }
            return Pairing(URI(uri.toString().trimEnd('/') + "/"), key.trim())
        }
    }
}

internal data class CompanionStatus(
    val timestamp: String,
    val mood: String,
    val sleep: Boolean,
    val desktopOnline: Boolean,
    val devices: List<CompanionDevice>,
    val androidAlerts: Boolean,
    val moodLabel: String,
    val moodReason: String,
    val concern: MoodConcern?,
)

internal data class CompanionDevice(val id: String, val name: String, val state: String, val shortcut: Boolean)
internal data class MoodConcern(val id: String, val reason: String)
internal data class StatusNotification(val line: String, val timestamp: String, val enabled: Boolean, val concern: MoodConcern? = null) {
    companion object {
        fun read(json: JSONObject) = StatusNotification(
            json.getString("statusLine"), json.getString("timestamp"), json.getBoolean("enabled"),
            json.optJSONObject("concern")?.moodConcern(),
        )
    }
}
private fun JSONObject.moodConcern() = MoodConcern(getString("id"), getString("reason"))
internal data class Alert(val message: String, val timestamp: String, val source: String)
internal enum class DesiredState { On, Off }
internal data class ShortcutAction(val deviceId: String?, val desired: DesiredState)

internal class Kernel(private val config: Pairing, private val commandTimeout: Boolean = false) {
    fun status(): CompanionStatus {
        val json = JSONObject(request("snapshot"))
        val devices = json.getJSONArray("devices")
        val sources = json.getJSONArray("sources")
        val settings = json.optJSONArray("settings")
        fun enabled(key: String, fallback: Boolean = false): Boolean {
            if (settings == null) return fallback
            for (index in 0 until settings.length()) {
                val setting = settings.getJSONObject(index)
                if (setting.optString("setting") == key) return setting.optString("value") == "On"
            }
            return fallback
        }
        val mood = json.getString("mood")
        val concerns = json.optJSONArray("concerns")
        val concern = if (mood == "Worried" && concerns != null)
            (0 until concerns.length()).asSequence().map(concerns::getJSONObject)
                .firstOrNull { !it.optBoolean("acknowledged") }?.moodConcern()
        else null
        return CompanionStatus(
            json.getString("timestamp"),
            mood,
            json.getJSONObject("automation").getBoolean("sleepMode"),
            (0 until sources.length()).any {
                val source = sources.getJSONObject(it)
                source.optString("kind") == "Computer" && source.optString("state") == "Online"
            },
            (0 until devices.length()).map {
                val device = devices.getJSONObject(it)
                val state = when {
                    device.optBoolean("uncertain") -> "Output state uncertain"
                    device.optBoolean("partial") -> "Partly on"
                    else -> device.getString("state")
                }
                CompanionDevice(
                    device.getString("device"), device.getString("name"), state,
                    device.optBoolean("shortcutEligible"),
                )
            },
            enabled("NotifyAndroid") && enabled("NotificationsEnabled", true),
            json.optString("moodLabel", mood), json.optString("moodReason"), concern,
        )
    }

    fun statusNotification(): StatusNotification = StatusNotification.read(JSONObject(request("notifications/status")))

    fun acknowledgeConcern(id: String) {
        request("mood/acknowledge", JSONObject().put("id", id).toString())
    }

    fun apply(action: ShortcutAction): String {
        val route = if (action.deviceId == null) "automation/sleep" else {
            val id = URLEncoder.encode(action.deviceId, Charsets.UTF_8.name()).replace("+", "%20")
            "devices/$id/desired-state"
        }
        val payload = JSONObject().put("action", action.desired.name).toString()
        return JSONObject(request(route, payload)).getString("message")
    }

    fun alerts(
        keepGoing: () -> Boolean,
        receive: (Alert) -> Unit,
        receiveStatus: ((StatusNotification) -> Unit)? = null,
        connected: () -> Unit = {},
    ) {
        val route = "events/notifications?channel=Android" + if (receiveStatus == null) "" else "&status=true"
        val connection = connect(route, "text/event-stream")
        try {
            ensureSuccess(connection)
            connected()
            connection.inputStream.buffered().use { stream ->
                var event = ""
                var data: String? = null
                while (keepGoing()) {
                    val line = stream.readSseLine() ?: break
                    when {
                        line.startsWith("event: ") -> event = line.substring(7)
                        line.startsWith("data: ") -> data = line.substring(6)
                        line.isEmpty() -> {
                            if (data != null) when (event) {
                                "notification" -> {
                                    val entry = JSONObject(data).getJSONObject("notification")
                                    receive(Alert(entry.getString("message"), entry.getString("timestamp"), entry.getString("source")))
                                }
                                "status" -> receiveStatus?.invoke(StatusNotification.read(JSONObject(data)))
                            }
                            event = ""
                            data = null
                        }
                    }
                }
            }
        } finally {
            connection.disconnect()
        }
    }

    private fun request(path: String, payload: String? = null): String {
        val connection = connect(path, "application/json")
        try {
            if (payload != null) {
                val bytes = payload.toByteArray(Charsets.UTF_8)
                connection.requestMethod = "POST"
                connection.doOutput = true
                connection.setRequestProperty("Content-Type", "application/json")
                connection.setFixedLengthStreamingMode(bytes.size)
                connection.outputStream.use { it.write(bytes) }
            }
            ensureSuccess(connection)
            return connection.inputStream.use { it.readBounded(1024 * 1024) }
        } finally {
            connection.disconnect()
        }
    }

    private fun connect(path: String, accept: String) =
        (config.base.resolve(path).toURL().openConnection() as HttpURLConnection).apply {
            instanceFollowRedirects = false
            connectTimeout = if (commandTimeout) 1500 else 5000
            readTimeout = when {
                accept == "text/event-stream" -> 25000
                commandTimeout -> 3000
                else -> 7000
            }
            useCaches = false
            setRequestProperty("Accept", accept)
            setRequestProperty("X-Api-Key", config.key)
            setRequestProperty("X-Cortana-Surface", "Android")
        }

    private fun ensureSuccess(connection: HttpURLConnection) {
        val code = connection.responseCode
        if (code in 200..299) return
        val body = connection.errorStream?.use { it.readBounded(16384) }.orEmpty()
        val detail = runCatching { JSONObject(body).optString("detail") }.getOrNull()
        throw KernelFailure(
            when {
                code == 401 || code == 403 -> "The Kernel rejected the API key."
                !detail.isNullOrBlank() -> detail
                code == 404 -> "That registration or API route is unavailable."
                code in 300..399 -> "Use the final Kernel API URL. Redirects are disabled."
                else -> "Kernel request failed (HTTP $code)."
            },
        )
    }
}

internal class KernelFailure(message: String) : Exception(message)

private fun InputStream.readBounded(limit: Int): String {
    val bytes = java.io.ByteArrayOutputStream()
    val buffer = ByteArray(4096)
    while (true) {
        val size = read(buffer)
        if (size < 0) return bytes.toString(Charsets.UTF_8.name())
        if (bytes.size() + size > limit) throw KernelFailure("The Kernel response is too large.")
        bytes.write(buffer, 0, size)
    }
}

private fun InputStream.readSseLine(): String? {
    val bytes = java.io.ByteArrayOutputStream()
    while (true) {
        val next = read()
        if (next < 0) return null
        if (next == '\n'.code) return bytes.toString(Charsets.UTF_8.name()).trimEnd('\r')
        if (bytes.size() >= 65536) throw KernelFailure("The alert is too large.")
        bytes.write(next)
    }
}
