package net.cortana.companion

internal const val UPDATE_DISPLAY_MILLIS = 10_000L

internal fun newestQuietUpdate(entries: List<Alert>, seen: Map<String, String>): Alert? =
    entries.firstOrNull { !it.important && it.id != null && it.version != null && seen[it.id] != it.version }

internal fun promotedTimeout(alert: Alert): Long =
    if (alert.source.equals("Warnings", ignoreCase = true)) UPDATE_DISPLAY_MILLIS else 0L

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
