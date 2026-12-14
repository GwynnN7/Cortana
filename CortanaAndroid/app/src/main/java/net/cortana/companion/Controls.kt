package net.cortana.companion

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.SystemClock
import android.widget.Toast
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

internal data class ControlTarget(val label: String, val deviceId: String?, val icon: Int, val automation: Boolean = false) {
    companion object {
        val Lamp = ControlTarget("Lamp", "lamp", R.drawable.ic_control_lamp)
        val Sleep = ControlTarget("Sleep", null, R.drawable.ic_control_sleep)
        val Automation = ControlTarget("Automation", null, R.drawable.ic_control_bolt, automation = true)

        fun choices(status: CompanionStatus?): List<ControlTarget> = buildList {
            if (status?.sleepAvailable == true) add(Sleep)
            if (status?.automationAvailable == true) add(Automation)
            addAll(deviceChoices(status))
        }

        fun deviceChoices(status: CompanionStatus?): List<ControlTarget> =
            status?.devices.orEmpty().filter { it.shortcut }.map { device ->
                if (device.id == Lamp.deviceId) Lamp.copy(label = device.name)
                else ControlTarget(device.name, device.id, R.drawable.ic_control_device)
            }
    }

    fun sameAction(other: ControlTarget): Boolean = deviceId == other.deviceId && automation == other.automation
}

internal enum class TileIcon(val label: String, val drawable: Int) {
    Bulb("Bulb", R.drawable.ic_control_lamp),
    Plug("Plug", R.drawable.ic_control_plug),
    Fan("Fan", R.drawable.ic_control_fan),
    Power("Power", R.drawable.ic_control_power),
    Home("Home", R.drawable.ic_control_room),
    Bolt("Bolt", R.drawable.ic_control_bolt),
    Moon("Moon", R.drawable.ic_control_sleep),
    Device("Device", R.drawable.ic_control_device),
    Speaker("Speaker", R.drawable.ic_control_speaker),
    Amplifier("Amplifier", R.drawable.ic_control_amplifier),
    Headphones("Headphones", R.drawable.ic_control_headphones),
    Music("Music", R.drawable.ic_control_music),
    Charger("Charger", R.drawable.ic_control_charger),
    Battery("Battery", R.drawable.ic_control_battery),
    Monitor("Monitor", R.drawable.ic_control_monitor),
    Gamepad("Gamepad", R.drawable.ic_control_gamepad),
    Wifi("Wi-Fi", R.drawable.ic_control_wifi),
    Lock("Lock", R.drawable.ic_control_lock),
    Heat("Heating", R.drawable.ic_control_flame),
    Cool("Cooling", R.drawable.ic_control_snowflake);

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
    private const val STATUS_CACHE_MILLIS = 1_500L
    private val switching = Mutex()
    private val statusFetch = Mutex()
    private var cachedStatus: CompanionStatus? = null
    private var cachedStatusAt = 0L
    val changed = MutableSharedFlow<Unit>(extraBufferCapacity = 1)

    /** Coalesces simultaneous Quick Settings tile refreshes into one Kernel snapshot request. */
    suspend fun status(context: Context, fresh: Boolean = false): CompanionStatus {
        if (!fresh) {
            val cached = cachedStatus
            if (cached != null && SystemClock.elapsedRealtime() - cachedStatusAt < STATUS_CACHE_MILLIS) return cached
        }
        return statusFetch.withLock {
            if (!fresh) {
                val cached = cachedStatus
                if (cached != null && SystemClock.elapsedRealtime() - cachedStatusAt < STATUS_CACHE_MILLIS) return cached
            }
            withContext(Dispatchers.IO) {
                val pairing = PrivateStore(context).pairing() ?: throw KernelFailure("Pair the companion first")
                Kernel(pairing).status()
            }.also {
                cachedStatus = it
                cachedStatusAt = SystemClock.elapsedRealtime()
            }
        }
    }

    fun state(current: CompanionStatus, target: ControlTarget): Pair<String, Boolean> {
        if (target.automation) {
            if (!current.automationAvailable) throw KernelFailure("Automation is unavailable")
            return ControlTarget.Automation.label to current.automationEnabled
        }
        val deviceId = target.deviceId
        if (deviceId == null) {
            if (!current.sleepAvailable) throw KernelFailure("Sleep is unavailable")
            return ControlTarget.Sleep.label to current.sleep
        }
        val device = current.devices.firstOrNull { it.shortcut && it.id == deviceId }
            ?: throw KernelFailure("Device unavailable")
        if (device.state !in listOf("On", "Off")) throw KernelFailure("Device state uncertain")
        return device.name to (device.state == "On")
    }

    /** Read actual state before each write. Rapid overlapping taps are ignored across all surfaces. */
    suspend fun toggle(context: Context, target: ControlTarget): String? {
        if (!switching.tryLock()) return null
        try {
            return withContext(Dispatchers.IO) {
                val pairing = PrivateStore(context).pairing() ?: throw KernelFailure("Pair the companion first")
                val kernel = Kernel(pairing, commandTimeout = true)
                val (_, on) = state(kernel.status(), target)
                kernel.apply(ShortcutAction(target.deviceId, if (on) DesiredState.Off else DesiredState.On, target.automation))
            }
        } finally {
            cachedStatus = null
            switching.unlock()
            changed.tryEmit(Unit)
        }
    }

    fun action(context: Context, target: ControlTarget): PendingIntent =
        pending(context, "toggle:${target.label}")

    fun widgetAction(context: Context, id: Int): PendingIntent = pending(context, "widget:$id")

    /** The target is read from the store when tapped, so editing the buttons never leaves a stale one behind. */
    fun notificationAction(context: Context, index: Int): PendingIntent = pending(context, "notify:$index")

    fun dismissAlert(context: Context, id: String, version: String): PendingIntent =
        pending(context, "dismiss-inbox:$id:$version")

    private fun pending(context: Context, action: String) = PendingIntent.getBroadcast(
        context, 0, Intent(context, ControlReceiver::class.java).setAction(action), PendingIntent.FLAG_IMMUTABLE,
    )
}

class ControlReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val action = intent.action ?: return
        if (action.startsWith("dismiss-inbox:")) {
            val reference = action.split(':')
            if (reference.size != 3) return
            val pending = goAsync()
            CoroutineScope(Dispatchers.IO).launch {
                try {
                    PrivateStore(context).pairing()?.let { Kernel(it).dismiss(reference[1], reference[2]) }
                    withContext(Dispatchers.Main) {
                        StatusService.cancelVersion(context.getSystemService(android.app.NotificationManager::class.java), reference[1], reference[2])
                        InboxUpdates.changed.tryEmit(Unit)
                    }
                } catch (_: Exception) {
                    withContext(Dispatchers.Main) { Toast.makeText(context, "Could not dismiss message", Toast.LENGTH_SHORT).show() }
                } finally { pending.finish() }
            }
            return
        }
        val target = when {
            action == "toggle:Lamp" -> ControlTarget.Lamp
            action == "toggle:Sleep" -> ControlTarget.Sleep
            action.startsWith("notify:") -> action.substringAfter(':').toIntOrNull()
                ?.let { PrivateStore(context).notificationActions().getOrNull(it) } ?: return
            else -> action.takeIf { it.startsWith("widget:") }?.substringAfter(':')
                ?.toIntOrNull()?.let { PrivateStore(context).widget(it) } ?: return
        }

        val token = goAsync()
        CoroutineScope(Dispatchers.Main).launch {
            try {
                val result = Controls.toggle(context, target)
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
