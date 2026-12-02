package net.cortana.companion

internal enum class AlertPlacement(val label: String) {
    Title("Title"),
    Body("Body");

    fun notificationText(status: String, alert: String?): NotificationText =
        when {
            alert == null -> NotificationText(null, status)
            this == Title -> NotificationText(alert, status)
            else -> NotificationText(status, alert)
        }
}

internal data class NotificationText(val title: String?, val body: String)
