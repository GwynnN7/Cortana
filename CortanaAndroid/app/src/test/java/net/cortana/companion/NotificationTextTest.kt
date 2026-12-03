package net.cortana.companion

import org.junit.Assert.assertEquals
import org.junit.Test

class NotificationTextTest {
    private val status = "Coding · 🖥💡 · 💨 · 19.8°C"

    @Test
    fun statusRemainsFirstWithAQuietUpdate() {
        assertEquals("$status\n\nFold 1 finished", expandedStatusText(status, "Fold 1 finished"))
    }

    @Test
    fun missingUpdateLeavesTheStatusLineAlone() {
        assertEquals(status, expandedStatusText(status, null))
        assertEquals(status, expandedStatusText(status, " "))
    }
}
