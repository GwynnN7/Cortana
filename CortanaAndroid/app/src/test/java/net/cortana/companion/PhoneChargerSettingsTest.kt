package net.cortana.companion

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class PhoneChargerSettingsTest {
    private val charger = PhoneChargerSettings(enabled = true, deviceId = "charger", onBelow = 20, offAt = 80)

    @Test
    fun chargerTurnsOffWhenTheBatteryReachesTheConfiguredLimit() {
        assertEquals(DesiredState.On, charger.desiredAt(19))
        assertNull(charger.desiredAt(20))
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
}
