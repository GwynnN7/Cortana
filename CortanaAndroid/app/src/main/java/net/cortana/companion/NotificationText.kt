package net.cortana.companion

import java.time.OffsetDateTime

internal const val UPDATE_DISPLAY_MILLIS = 10_000L

internal fun newestQuietUpdate(entries: List<Alert>, seen: Map<String, String>): Alert? =
    entries.firstOrNull { !it.resolved && !it.important && it.id != null && it.version != null && seen[it.id] != it.version }

internal fun promotedTimeout(alert: Alert, nowMillis: Long = System.currentTimeMillis()): Long {
    val raw = alert.expiresAt ?: return 0L
    val millis = runCatching { OffsetDateTime.parse(raw).toInstant().toEpochMilli() - nowMillis }.getOrNull() ?: return 0L
    return millis.coerceAtLeast(1_000L)
}

internal enum class AlertPlacement(val label: String) {
    Title("Title"),
    Body("Body");

    fun notificationText(status: String, update: String?): NotificationText =
        when {
            update.isNullOrBlank() -> NotificationText(null, status)
            this == Title -> NotificationText(update, status)
            else -> NotificationText(status, update)
        }

    companion object {
        fun fromPreference(name: String?): AlertPlacement = entries.firstOrNull { it.name == name } ?: Body
    }
}

internal data class NotificationText(val title: String?, val body: String)
