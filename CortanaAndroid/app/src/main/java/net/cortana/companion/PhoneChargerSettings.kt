package net.cortana.companion

internal data class PhoneChargerSettings(
    val enabled: Boolean = false,
    val deviceId: String? = null,
    val deviceName: String = "",
    val onBelow: Int? = 20,
    val offAt: Int? = 80,
    val offWhenStopped: Boolean = false,
) {
    val validRules: Boolean get() = (onBelow != null || offAt != null || offWhenStopped) &&
        (onBelow == null || onBelow in 1..100) && (offAt == null || offAt in 0..100) &&
        (onBelow == null || offAt == null || onBelow <= offAt)

    val configured: Boolean get() = !deviceId.isNullOrBlank() && validRules
    val active: Boolean get() = enabled && configured

    /** Whether continuous battery-percentage broadcasts are needed right now. */
    fun needsBatteryLevel(plugged: Boolean?): Boolean =
        active && (onBelow != null || (offAt != null && plugged != false))

    // The phone was unplugged and has not been plugged in again
    /// A battery below the turn-on level still wins, so the charger is not cut off from a phone that needs it.
    fun desiredAt(percent: Int?, stopped: Boolean = false): DesiredState? {
        if (!active) return null
        val level = percent?.takeIf { it in 0..100 }
        return when {
            level != null && onBelow != null && level < onBelow -> DesiredState.On
            level != null && offAt != null && level >= offAt -> DesiredState.Off
            stopped && offWhenStopped -> DesiredState.Off
            else -> null
        }
    }

    /** Why the charger was switched, for the notification */
    fun reason(desired: DesiredState, percent: Int?, stopped: Boolean): String {
        val level = percent?.takeIf { it in 0..100 }
        return when {
            desired == DesiredState.On -> if (level != null) "Battery is at $level%, below $onBelow%" else "Battery is below $onBelow%"
            level != null && offAt != null && level >= offAt -> "Battery reached $level%"
            stopped && offWhenStopped -> "The phone was unplugged"
            else -> "A charger rule applied"
        }
    }
}
