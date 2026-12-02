package net.cortana.companion

import org.junit.Assert.assertEquals
import org.junit.Test

class NotificationTextTest {
    private val status = "Coding · 🖥💡 · 💠 19.8°C"
    private val alert = "10s · Temperature warning"

    @Test
    fun regularNotificationShowsAppNameAboveStatusInEitherMode() {
        for (placement in AlertPlacement.entries) {
            assertEquals(
                NotificationText("Cortana", status),
                placement.notificationText("Cortana", status, alert = null),
            )
        }
    }

    @Test
    fun alertInTitleKeepsStatusInBody() {
        assertEquals(NotificationText(alert, status), AlertPlacement.Title.notificationText("Cortana", status, alert))
    }

    @Test
    fun alertInBodyMovesStatusIntoTitle() {
        assertEquals(NotificationText(status, alert), AlertPlacement.Body.notificationText("Cortana", status, alert))
    }
}
