package net.cortana.companion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class PhoneChargerSettingsTest {
    private val charger = PhoneChargerSettings(enabled = true, deviceId = "charger", onBelow = 20, offAt = 80)

    @Test
    fun chargerTurnsOffWhenTheBatteryReachesTheConfiguredLimit() {
        assertEquals(DesiredState.On, charger.desiredAt(19))
        assertEquals(DesiredState.On, charger.desiredAt(20))
        assertNull(charger.desiredAt(21))
        assertNull(charger.desiredAt(79))
        assertEquals(DesiredState.Off, charger.desiredAt(80))
        assertEquals(DesiredState.Off, charger.desiredAt(81))
        assertNull(charger.copy(offAt = 100).desiredAt(99))
        assertEquals(DesiredState.Off, charger.copy(offAt = 100).desiredAt(100))
    }

    @Test
    fun turnOnAndTurnOffCanBeEnabledIndependently() {
        assertEquals(DesiredState.On, charger.copy(offAt = null).desiredAt(10))
        assertNull(charger.copy(offAt = null).desiredAt(90))
        assertNull(charger.copy(onBelow = null).desiredAt(10))
        assertEquals(DesiredState.Off, charger.copy(onBelow = null).desiredAt(90))
    }

    @Test
    fun disabledOrInvalidSettingsAndMissingBatteryReadingsDoNotSwitch() {
        assertNull(charger.copy(enabled = false).desiredAt(10))
        assertNull(charger.copy(deviceId = null).desiredAt(10))
        assertNull(charger.copy(onBelow = 90).desiredAt(85))
        assertNull(charger.desiredAt(null))
        assertNull(charger.desiredAt(-1))
        assertNull(charger.desiredAt(101))
    }

    @Test
    fun unpluggingTurnsOffOnlyWhenEnabledAndNotLow() {
        val stopOnly = charger.copy(onBelow = null, offAt = null, offWhenStopped = true)
        assertEquals(DesiredState.Off, stopOnly.desiredAt(50, stopped = true))
        assertEquals(DesiredState.Off, stopOnly.desiredAt(null, stopped = true))
        assertNull(stopOnly.desiredAt(50))
        assertNull(charger.copy(offWhenStopped = false).desiredAt(50, stopped = true))
        assertEquals(DesiredState.Off, charger.copy(offWhenStopped = true).desiredAt(50, stopped = true))
        assertEquals(DesiredState.On, charger.copy(offWhenStopped = true).desiredAt(10, stopped = true))
    }

    @Test
    fun notificationReasonNamesTheRuleThatSwitchedTheCharger() {
        val unplug = charger.copy(offWhenStopped = true)
        assertEquals("Battery is below 20%", charger.reason(DesiredState.On, 15, false))
        assertEquals("Battery reached 82%", charger.reason(DesiredState.Off, 82, false))
        assertEquals("The phone was unplugged", unplug.reason(DesiredState.Off, 50, true))
    }

    @Test
    fun batteryLevelBroadcastsAreOnlyNeededWhenThresholdsRequireThem() {
        val cutoffOnly = charger.copy(onBelow = null, offAt = 80, offWhenStopped = false)
        val unplugOnly = charger.copy(onBelow = null, offAt = null, offWhenStopped = true)

        assertEquals(true, charger.needsBatteryLevel(plugged = false))
        assertEquals(true, charger.needsBatteryLevel(plugged = true))

        assertEquals(false, cutoffOnly.needsBatteryLevel(plugged = false))
        assertEquals(true, cutoffOnly.needsBatteryLevel(plugged = true))
        assertEquals(true, cutoffOnly.needsBatteryLevel(plugged = null))

        assertEquals(false, unplugOnly.needsBatteryLevel(plugged = false))
        assertEquals(false, unplugOnly.needsBatteryLevel(plugged = true))
        assertEquals(false, unplugOnly.needsBatteryLevel(plugged = null))

        assertEquals(false, charger.copy(enabled = false).needsBatteryLevel(plugged = true))
    }
}
