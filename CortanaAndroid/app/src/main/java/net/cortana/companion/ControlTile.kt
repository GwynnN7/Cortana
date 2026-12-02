package net.cortana.companion

import android.graphics.drawable.Icon
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import android.widget.Toast
import kotlinx.coroutines.*

class SleepTile : ControlTile(target = ControlTarget.Sleep)
class LampTile : ControlTile(target = ControlTarget.Lamp)
class DeviceTile : ControlTile(slot = 1)
class SecondDeviceTile : ControlTile(slot = 2)
class ThirdDeviceTile : ControlTile(slot = 3)
class FourthDeviceTile : ControlTile(slot = 4)

abstract class ControlTile internal constructor(
    private val slot: Int? = null,
    private val target: ControlTarget? = null,
) : TileService() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private var job: Job? = null
    private var sending = false
    private var listening = false

    override fun onStartListening() {
        listening = true
        if (!sending) refresh(false)
    }

    override fun onStopListening() {
        listening = false
        if (!sending) job?.cancel()
    }

    override fun onClick() {
        if (!sending) refresh(true)
    }

    private fun refresh(toggle: Boolean) {
        job?.cancel()
        sending = toggle
        job = scope.launch {
            val store = PrivateStore(this@ControlTile)
            try {
                val id = if (slot != null) store.tile(slot) ?: throw KernelFailure("Choose a device in Cortana")
                    else target?.deviceId
                val drawable = if (slot != null) store.tileIcon(slot).drawable else checkNotNull(target).icon
                if (toggle) Controls.toggle(this@ControlTile, id)
                val result = withContext(Dispatchers.IO) {
                    val config = store.pairing() ?: throw KernelFailure("Pair the companion first")
                    Controls.state(Kernel(config).status(), id)
                }
                if (listening) qsTile?.apply {
                    icon = Icon.createWithResource(this@ControlTile, drawable)
                    label = result.first
                    state = if (result.second) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
                    if (Build.VERSION.SDK_INT >= 29) subtitle = if (result.second) "On" else "Off"
                    updateTile()
                }
            } catch (e: Exception) {
                ensureActive()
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
