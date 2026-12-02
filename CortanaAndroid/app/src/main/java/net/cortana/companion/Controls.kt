package net.cortana.companion

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.widget.Toast
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.withContext

internal data class ControlTarget(val label: String, val deviceId: String?, val icon: Int) {
    companion object {
        val Lamp = ControlTarget("Lamp", "lamp", R.drawable.ic_control_lamp)
        val Sleep = ControlTarget("Sleep", null, R.drawable.ic_control_sleep)
    }
}

internal enum class TileIcon(val label: String, val drawable: Int) {
    Bulb("Bulb", R.drawable.ic_control_lamp),
    Plug("Plug", R.drawable.ic_control_plug),
    Fan("Fan", R.drawable.ic_control_fan),
    Power("Power", R.drawable.ic_control_power),
    Home("Home", R.drawable.ic_control_room),
    Bolt("Bolt", R.drawable.ic_control_bolt),
    Device("Device", R.drawable.ic_control_device);

    companion object {
        fun default(slot: Int) = when (slot) {
            1 -> Plug
            2 -> Fan
            3 -> Power
            else -> Home
        }
    }
}

internal object Controls {
    private val switching = Mutex()
    val changed = MutableSharedFlow<Unit>(extraBufferCapacity = 1)
    val dismissed = MutableSharedFlow<Long>(extraBufferCapacity = 1)

    fun state(current: CompanionStatus, deviceId: String?): Pair<String, Boolean> {
        if (deviceId == null) return ControlTarget.Sleep.label to current.sleep
        val device = current.devices.firstOrNull { it.shortcut && it.id == deviceId }
            ?: throw KernelFailure("Device unavailable")
        if (device.state !in listOf("On", "Off")) throw KernelFailure("Device state uncertain")
        return device.name to (device.state == "On")
    }

    /** Read actual state before each write. Rapid overlapping taps are ignored across all surfaces. */
    suspend fun toggle(context: Context, deviceId: String?): String? {
        if (!switching.tryLock()) return null
        try {
            return withContext(Dispatchers.IO) {
                val pairing = PrivateStore(context).pairing() ?: throw KernelFailure("Pair the companion first")
                val kernel = Kernel(pairing, commandTimeout = true)
                val (_, on) = state(kernel.status(), deviceId)
                kernel.apply(ShortcutAction(deviceId, if (on) DesiredState.Off else DesiredState.On))
            }
        } finally {
            switching.unlock()
            changed.tryEmit(Unit)
        }
    }

    fun action(context: Context, target: ControlTarget): PendingIntent =
        pending(context, "toggle:${target.label}")

    fun widgetAction(context: Context, id: Int): PendingIntent = pending(context, "widget:$id")

    fun dismiss(context: Context, eventId: Long): PendingIntent =
        pending(context, "dismiss:$eventId")

    private fun pending(context: Context, action: String) = PendingIntent.getBroadcast(
        context, 0, Intent(context, ControlReceiver::class.java).setAction(action), PendingIntent.FLAG_IMMUTABLE,
    )
}

class ControlReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val action = intent.action ?: return
        if (action.startsWith("dismiss:")) {
            action.substringAfter(':').toLongOrNull()?.let { Controls.dismissed.tryEmit(it) }
            return
        }
        val target = when (action) {
            "toggle:Lamp" -> ControlTarget.Lamp
            "toggle:Sleep" -> ControlTarget.Sleep
            else -> action.takeIf { it.startsWith("widget:") }?.substringAfter(':')
                ?.toIntOrNull()?.let { PrivateStore(context).widget(it) } ?: return
        }

        val token = goAsync()
        CoroutineScope(Dispatchers.Main).launch {
            try {
                val result = Controls.toggle(context, target.deviceId)
                if (result != null && action.startsWith("widget:"))
                    Toast.makeText(context, result, Toast.LENGTH_SHORT).show()
            } catch (failure: Exception) {
                val message = (failure as? KernelFailure)?.message ?: "Action unconfirmed"
                Toast.makeText(context, message, Toast.LENGTH_SHORT).show()
            } finally {
                token.finish()
            }
        }
    }
}
