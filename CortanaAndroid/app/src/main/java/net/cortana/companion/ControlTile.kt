package net.cortana.companion

import android.graphics.drawable.Icon
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import android.widget.Toast
import kotlinx.coroutines.*

internal enum class TileSlot(val key: Int, val service: Class<out ControlTile>, val initial: ControlTarget? = null) {
    Lamp(5, LampTile::class.java, ControlTarget.Lamp),
    Sleep(6, SleepTile::class.java, ControlTarget.Sleep),
    First(1, DeviceTile::class.java),
    Second(2, SecondDeviceTile::class.java),
    Third(3, ThirdDeviceTile::class.java),
    Fourth(4, FourthDeviceTile::class.java),
}

class SleepTile : ControlTile(TileSlot.Sleep)
class LampTile : ControlTile(TileSlot.Lamp)
class DeviceTile : ControlTile(TileSlot.First)
class SecondDeviceTile : ControlTile(TileSlot.Second)
class ThirdDeviceTile : ControlTile(TileSlot.Third)
class FourthDeviceTile : ControlTile(TileSlot.Fourth)

abstract class ControlTile internal constructor(private val slot: TileSlot) : TileService() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private var job: Job? = null
    private var sending = false
    private var listening = false
    private var displayed: ControlTarget? = null

    override fun onStartListening() {
        listening = true
        if (!sending) refresh(false)
    }

    override fun onStopListening() {
        listening = false
        displayed = null
        if (!sending) job?.cancel()
    }

    override fun onClick() {
        val target = displayed ?: return
        if (!sending && PrivateStore(this).tile(slot) == target) refresh(true)
    }

    private fun refresh(toggle: Boolean) {
        job?.cancel()
        sending = toggle
        job = scope.launch {
            val store = PrivateStore(this@ControlTile)
            val target = store.tile(slot)
            if (!toggle && listening) qsTile?.apply {
                label = target?.label ?: "Cortana"
                icon = Icon.createWithResource(this@ControlTile, target?.icon ?: R.drawable.ic_control_device)
                state = Tile.STATE_UNAVAILABLE
                if (Build.VERSION.SDK_INT >= 29) subtitle = if (target == null) "Choose an action in Cortana" else "Loading"
                updateTile()
            }
            try {
                if (target == null) throw KernelFailure("Choose an action in Cortana")
                if (toggle && target != displayed) return@launch
                if (toggle) Controls.toggle(this@ControlTile, target)
                val result = withContext(Dispatchers.IO) {
                    val config = store.pairing() ?: throw KernelFailure("Pair the companion first")
                    Controls.state(Kernel(config).status(), target)
                }
                if (listening) qsTile?.apply {
                    icon = Icon.createWithResource(this@ControlTile, target.icon)
                    label = result.first
                    state = if (result.second) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
                    if (Build.VERSION.SDK_INT >= 29) subtitle = if (result.second) "On" else "Off"
                    updateTile()
                    displayed = target
                }
            } catch (e: Exception) {
                ensureActive()
                displayed = null
                val reason = e.message ?: "Kernel unavailable"
                if (listening) qsTile?.apply {
                    state = Tile.STATE_UNAVAILABLE
                    if (Build.VERSION.SDK_INT >= 29) subtitle = reason
                    updateTile()
                }
                if (toggle) Toast.makeText(this@ControlTile, reason, Toast.LENGTH_SHORT).show()
            } finally {
                if (toggle) sending = false
            }
        }
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }
}
