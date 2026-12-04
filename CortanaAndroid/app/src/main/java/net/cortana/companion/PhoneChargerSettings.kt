package net.cortana.companion

internal data class PhoneChargerSettings(
    val enabled: Boolean = false,
    val deviceId: String? = null,
    val deviceName: String = "",
    val onBelow: Int? = 20,
    val offAt: Int? = 80,
) {
    val validRules: Boolean get() = (onBelow != null || offAt != null) &&
        (onBelow == null || onBelow in 1..100) && (offAt == null || offAt in 0..100) &&
        (onBelow == null || offAt == null || onBelow <= offAt)

    val configured: Boolean get() = !deviceId.isNullOrBlank() && validRules
    val active: Boolean get() = enabled && configured

    fun desiredAt(percent: Int?): DesiredState? = when {
        !active || percent == null || percent !in 0..100 -> null
        onBelow != null && percent < onBelow -> DesiredState.On
        offAt != null && percent >= offAt -> DesiredState.Off
        else -> null
    }
}
