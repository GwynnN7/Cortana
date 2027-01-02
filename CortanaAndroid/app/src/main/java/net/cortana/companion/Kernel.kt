package net.cortana.companion

import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URI
import java.net.URLEncoder
import java.util.UUID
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
    val sleep: Boolean,
    val sleepAvailable: Boolean,
    val desktopOnline: Boolean,
    val activity: String,
    val devices: List<CompanionDevice>,
    val androidAlerts: Boolean,
    val automationAvailable: Boolean,
    val automationEnabled: Boolean,
)

internal data class CompanionDevice(val id: String, val name: String, val state: String, val shortcut: Boolean)
internal data class StatusNotification(
    val line: String,
    val timestamp: String,
    val enabled: Boolean,
    val inboxVersion: String? = null,
    val quiet: Boolean = false,
) {
    companion object {
        fun read(json: JSONObject) = StatusNotification(
            json.getString("statusLine"),
            json.getString("timestamp"),
            json.getBoolean("enabled"),
            json.text("inboxVersion"),
            json.optBoolean("quiet", false),
        )
    }
}
internal enum class InboxLevel(val label: String) {
    Critical("Critical"), Warning("Warnings"), Info("Info");

    companion object {
        fun read(value: String) = entries.firstOrNull { it.name.equals(value, ignoreCase = true) } ?: Info
    }
}

internal data class ChannelRoute(
    val channel: String,
    val enabled: Boolean,
    val minLevel: String,
    val categories: List<String>,
    val respectSleep: Boolean = true,
    val respectDesktopDnd: Boolean = false,
    val quietWhenAtDesk: Boolean = false,
) {
    val label: String get() = if (channel.equals("WebPush", ignoreCase = true)) "Web Push" else channel

    fun toJson(): JSONObject = JSONObject()
        .put("channel", channel)
        .put("enabled", enabled)
        .put("minLevel", minLevel)
        .put("categories", org.json.JSONArray(categories))
        .put("respectSleep", respectSleep)
        .put("respectDesktopDnd", respectDesktopDnd)
        .put("quietWhenAtDesk", quietWhenAtDesk)

    companion object {
        fun read(json: JSONObject): ChannelRoute {
            val cats = json.optJSONArray("categories")
            val list = if (cats == null) emptyList() else (0 until cats.length()).map(cats::getString)
            return ChannelRoute(
                channel = json.getString("channel"),
                enabled = json.getBoolean("enabled"),
                minLevel = json.optString("minLevel", "Warning"),
                categories = list,
                respectSleep = json.optBoolean("respectSleep", true),
                respectDesktopDnd = json.optBoolean("respectDesktopDnd", false),
                quietWhenAtDesk = json.optBoolean("quietWhenAtDesk", false),
            )
        }
    }
}

internal data class Alert(
    val message: String, val timestamp: String, val source: String,
    val id: String? = null, val version: String? = null, val type: String? = null, val level: String = "Info",
    val category: String? = null, val reason: String? = null, val state: String = "Active",
    val readAt: String? = null, val expiresAt: String? = null,
) {
    val priority get() = InboxLevel.read(level)
    val resolved get() = state.equals("Resolved", ignoreCase = true)
    val unread get() = readAt.isNullOrBlank() && !resolved
    val effectiveCategory: String get() = category ?: when {
        source.equals("Warnings", ignoreCase = true) -> "Alert"
        source.equals("Jobs", ignoreCase = true) -> "Job"
        source.equals("Cortana", ignoreCase = true) || source.equals("Ai", ignoreCase = true) || source.equals("Kernel", ignoreCase = true) -> "Message"
        source.equals("Sensors", ignoreCase = true) || source.equals("Devices", ignoreCase = true) || source.equals("Service", ignoreCase = true) -> "System"
        else -> "Activity"
    }
    val important get() = !resolved && (
        priority == InboxLevel.Critical ||
            (priority == InboxLevel.Warning && effectiveCategory in listOf("Message", "Job"))
    )

    companion object {
        fun read(json: JSONObject) = Alert(
            json.getString("message"), json.getString("timestamp"), json.getString("source"),
            json.text("id"), json.text("version"), json.text("type"), json.optString("level", "Info"),
            json.text("category"), json.text("reason"), json.optString("state", "Active"),
            json.text("readAt"), json.text("expiresAt"),
        )
    }
}

internal data class NativeTurn(val mine: Boolean, val text: String, val fromNotification: Boolean)
internal data class NativeChat(val id: String, val turns: List<NativeTurn>) {
    companion object {
        fun draft() = NativeChat("android-${UUID.randomUUID().toString().replace("-", "")}", emptyList())

        fun read(json: JSONObject) = NativeChat(json.getString("conversation"), json.objects("turns").map {
            NativeTurn(it.getBoolean("mine"), it.getString("text"), it.optBoolean("fromNotification"))
        })
    }
}
internal data class ChatSummary(val id: String, val title: String, val updatedAt: String?)

private fun JSONObject.text(key: String): String? =
    takeUnless { it.isNull(key) }?.optString(key)?.takeIf(String::isNotBlank)

private fun JSONObject.objects(key: String): List<JSONObject> = getJSONArray(key).let { array ->
    (0 until array.length()).map(array::getJSONObject)
}
internal enum class DesiredState { On, Off }
internal data class ShortcutAction(val deviceId: String?, val desired: DesiredState, val automation: Boolean = false)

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
        val features = json.optJSONArray("plugins")
        fun moduleEnabled(id: String, fallback: Boolean = true): Boolean =
            (0 until (features?.length() ?: 0))
                .mapNotNull { features?.optJSONObject(it) }
                .firstOrNull { it.optString("id") == id }
                ?.optBoolean("active") ?: fallback
        val desktopOnline = (0 until sources.length()).any {
            val source = sources.getJSONObject(it)
            source.optString("kind") == "Computer" && source.optString("state") == "Online"
        }
        val activity = json.optJSONObject("activity")
        val activityName = when {
            !desktopOnline -> "Home"
            activity?.optBoolean("locked") == true -> "Locked"
            else -> activity?.text("category") ?: "Idle"
        }
        val routes = json.optJSONArray("notificationRoutes")
        val androidRouteEnabled = if (routes == null) true else (0 until routes.length())
            .mapNotNull { routes.optJSONObject(it) }
            .firstOrNull { it.optString("channel").equals("Android", ignoreCase = true) }
            ?.optBoolean("enabled") ?: false
        val automation = json.getJSONObject("automation")
        val automationAvailable = moduleEnabled("automation")
        return CompanionStatus(
            json.getString("timestamp"),
            automation.getBoolean("sleepMode"),
            automationAvailable && enabled("SleepEnabled", true),
            desktopOnline,
            activityName,
            (0 until devices.length()).map {
                val device = devices.getJSONObject(it)
                val state = when {
                    device.optBoolean("uncertain") -> device.text("statusDetail") ?: "Output state uncertain"
                    device.optBoolean("partial") -> "Partly on"
                    else -> device.getString("state")
                }
                CompanionDevice(
                    device.getString("device"), device.getString("name"), state,
                    device.optBoolean("shortcutEligible"),
                )
            },
            androidRouteEnabled && moduleEnabled("notifications"),
            automationAvailable,
            automation.optBoolean("enabled"),
        )
    }

    fun statusNotification(): StatusNotification = StatusNotification.read(JSONObject(request("notifications/status")))

    fun inbox(androidOnly: Boolean = false): List<Alert> =
        JSONObject(request("notifications/inbox" + (if (androidOnly) "?channel=Android" else ""), maxBytes = 4 * 1024 * 1024))
            .objects("entries").map(Alert::read)

    fun dismiss(id: String, version: String) {
        request("notifications/inbox/${id.segment()}/${version.segment()}", method = "DELETE")
    }

    fun markAllRead() {
        request("notifications/inbox/read-all", "{}")
    }

    fun clearInbox() {
        request("notifications", method = "DELETE")
    }

    fun openNotice(id: String, version: String): NativeChat =
        NativeChat.read(JSONObject(request(
            "notifications/inbox/${id.segment()}/${version.segment()}/chat", "{}", responseTimeout = 45000,
        )))

    fun chats(): List<ChatSummary> = JSONObject(request("ai/conversations")).objects("conversations").map {
        ChatSummary(it.getString("id"), it.getString("title"), it.text("updatedAt"))
    }

    fun chat(id: String): NativeChat = NativeChat.read(JSONObject(request("ai/${id.segment()}")))

    fun deleteChat(id: String) {
        request("ai/${id.segment()}", method = "DELETE")
    }

    fun send(id: String, text: String, onChunk: ((String) -> Unit)? = null): String {
        val body = JSONObject().put("message", text).put("conversation", id).put("remember", true)
        val connection = connect("ai", "text/event-stream", responseTimeout = 120000)
        try {
            connection.requestMethod = "POST"
            val bytes = body.toString().toByteArray(Charsets.UTF_8)
            connection.doOutput = true
            connection.setRequestProperty("Content-Type", "application/json")
            connection.setFixedLengthStreamingMode(bytes.size)
            connection.outputStream.use { it.write(bytes) }
            ensureSuccess(connection)

            val accumulated = StringBuilder()
            connection.inputStream.buffered().use { stream ->
                var event = ""
                var data: String? = null
                while (true) {
                    val line = stream.readSseLine() ?: break
                    when {
                        line.startsWith("event:") -> event = line.substring(6).trim()
                        line.startsWith("data:") -> {
                            val chunk = line.substring(5).trim()
                            data = if (data == null) chunk else "$data\n$chunk"
                        }
                        line.isEmpty() -> {
                            if (data != null) {
                                when (event) {
                                    "delta" -> {
                                        val piece = JSONObject(data).optString("text")
                                        if (piece.isNotEmpty()) {
                                            accumulated.append(piece)
                                            onChunk?.invoke(piece)
                                        }
                                    }
                                    "done" -> return JSONObject(data).getString("reply")
                                    "error" -> throw KernelFailure(
                                        JSONObject(data).optString("error").ifBlank { "Request failed" },
                                    )
                                }
                            }
                            event = ""
                            data = null
                        }
                    }
                }
            }
            val partial = accumulated.toString().trim()
            if (partial.isNotEmpty()) return partial
            throw KernelFailure("Incomplete response from Cortana")
        } finally {
            connection.disconnect()
        }
    }

    /** Posts an external/device update through the Kernel, which decides where it is delivered. */
    fun publish(
        type: String,
        message: String,
        level: String = "Critical",
        category: String? = null,
        source: String? = null,
    ) {
        val body = JSONObject().put("type", type).put("message", message).put("level", level)
        if (category != null) body.put("category", category)
        if (source != null) body.put("source", source)
        request("notifications/incoming", body.toString())
    }

    fun notificationRoutes(): List<ChannelRoute> =
        JSONObject(request("notifications/routing")).objects("channels").map(ChannelRoute::read)

    fun saveRoute(route: ChannelRoute) {
        request("notifications/routing/${route.channel.segment()}", route.toJson().toString(), method = "PUT")
    }

    private fun String.segment() = URLEncoder.encode(this, Charsets.UTF_8.name()).replace("+", "%20")

    fun apply(action: ShortcutAction): String {
        val route = when {
            action.automation -> "automation"
            action.deviceId == null -> "automation/sleep"
            else -> "devices/${action.deviceId.segment()}/desired-state"
        }
        val payload = JSONObject().put("action", action.desired.name).toString()
        return JSONObject(request(route, payload)).getString("message")
    }

    fun alerts(
        keepGoing: () -> Boolean,
        receive: (Alert) -> Unit,
        receiveStatus: ((StatusNotification) -> Unit)? = null,
        connected: () -> Unit = {},
        onAbortHandle: (((() -> Unit)?)) -> Unit = {},
    ) {
        val route = "events/notifications?channel=Android" +
            if (receiveStatus == null) "" else "&status=true&heartbeat=$SSE_HEARTBEAT_SECONDS"
        val connection = connect(route, "text/event-stream")
        onAbortHandle { runCatching { connection.disconnect() } }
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
                                    receive(Alert.read(entry))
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
            onAbortHandle(null)
            connection.disconnect()
        }
    }

    private fun request(
        path: String, payload: String? = null, method: String = if (payload == null) "GET" else "POST",
        maxBytes: Int = 1024 * 1024, responseTimeout: Int? = null,
    ): String {
        val connection = connect(path, "application/json", responseTimeout)
        var disconnect = true
        try {
            connection.requestMethod = method
            if (payload != null) {
                val bytes = payload.toByteArray(Charsets.UTF_8)
                connection.doOutput = true
                connection.setRequestProperty("Content-Type", "application/json")
                connection.setFixedLengthStreamingMode(bytes.size)
                connection.outputStream.use { it.write(bytes) }
            }
            ensureSuccess(connection)
            // Closing the drained stream without disconnect() lets Android reuse the TCP/TLS connection.
            val body = connection.inputStream.use { it.readBounded(maxBytes) }
            disconnect = false
            return body
        } finally {
            if (disconnect) connection.disconnect()
        }
    }

    private fun connect(path: String, accept: String, responseTimeout: Int? = null) =
        (config.base.resolve(path).toURL().openConnection() as HttpURLConnection).apply {
            instanceFollowRedirects = false
            connectTimeout = if (commandTimeout) 1500 else 5000
            readTimeout = responseTimeout ?: when {
                accept == "text/event-stream" -> SSE_READ_TIMEOUT_MILLIS
                commandTimeout -> 3000
                else -> 7000
            }
            useCaches = false
            setRequestProperty("Accept", accept)
            setRequestProperty("X-Api-Key", config.key)
            setRequestProperty("X-Cortana-Surface", "Android")
        }

    companion object {
        const val SSE_HEARTBEAT_SECONDS = 90
        const val SSE_READ_TIMEOUT_MILLIS = 105_000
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
        if (bytes.size() >= 65536) throw KernelFailure("The message is too large.")
        bytes.write(next)
    }
}
