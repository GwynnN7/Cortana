package net.cortana.companion

import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import android.widget.Toast
import kotlinx.coroutines.*

class SleepTile : ControlTile(null)
class DeviceTile : ControlTile(1)
class SecondDeviceTile : ControlTile(2)

abstract class ControlTile(private val slot: Int?) : TileService() {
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
                val config = store.pairing() ?: error("Pair the companion first")
                val id = slot?.let { store.tile(it) ?: error("Choose a device in Cortana") }
                val kernel = Kernel(config)
                fun reading(current: CompanionStatus): Pair<String, Boolean> {
                    if (id == null) return "Sleep" to current.sleep
                    val device = current.devices.firstOrNull { it.shortcut && it.id == id } ?: error("Device unavailable")
                    require(device.state in listOf("On", "Off")) { "Device state uncertain" }
                    return device.name to (device.state == "On")
                }
                val result = withContext(Dispatchers.IO) {
                    val before = reading(kernel.status())
                    if (toggle) {
                        kernel.apply(ShortcutAction(id, if (before.second) DesiredState.Off else DesiredState.On))
                        reading(kernel.status())
                    } else before
                }
                if (listening) qsTile?.apply {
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
