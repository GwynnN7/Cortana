package net.cortana.companion

import org.junit.Assert.assertEquals
import org.junit.Test

class NotificationTextTest {
    private val status = "Coding · 🖥💡 · 💠 · 💨 · 19.8°C"

    @Test
    fun quietUpdateFollowsTheSelectedPosition() {
        val update = "Air quality warning"
        assertEquals(NotificationText(update, status), AlertPlacement.Title.notificationText(status, update))
        assertEquals(NotificationText(status, update), AlertPlacement.Body.notificationText(status, update))
    }

    @Test
    fun missingUpdateLeavesTheStatusLineAlone() {
        for (placement in AlertPlacement.entries) {
            assertEquals(NotificationText(null, status), placement.notificationText(status, null))
            assertEquals(NotificationText(null, status), placement.notificationText(status, " "))
        }
    }

    @Test
    fun savedPositionIsReusedAndDefaultsToBody() {
        assertEquals(AlertPlacement.Title, AlertPlacement.fromPreference("Title"))
        assertEquals(AlertPlacement.Body, AlertPlacement.fromPreference("Body"))
        assertEquals(AlertPlacement.Body, AlertPlacement.fromPreference(null))
    }

    @Test
    fun quietUpdateIsOnlyShownOncePerInboxVersion() {
        val warning = Alert("Air quality warning", "2026-12-03T19:00:00Z", "Warnings",
            id = "air", version = "first", level = "Warning")
        val promoted = warning.copy(id = "other", level = "Critical")
        val seen = mapOf("air" to "first")
        assertEquals(null, newestQuietUpdate(listOf(promoted, warning), seen))
        val replacement = warning.copy(version = "second")
        assertEquals(replacement, newestQuietUpdate(listOf(promoted, replacement, warning), seen))
    }

    @Test
    fun promotedTimeoutUsesKernelExpiresAtWhenPresent() {
        val alert = Alert("Air quality warning", "2026-12-03T19:00:00Z", "Warnings", level = "Critical")
        assertEquals(0L, promotedTimeout(alert))
        val withExpiry = alert.copy(expiresAt = "2026-12-03T19:01:00Z")
        val now = java.time.OffsetDateTime.parse("2026-12-03T19:00:30Z").toInstant().toEpochMilli()
        assertEquals(30_000L, promotedTimeout(withExpiry, now))
    }
}
