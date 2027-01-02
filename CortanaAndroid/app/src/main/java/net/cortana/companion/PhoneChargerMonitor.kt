package net.cortana.companion

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.BatteryManager
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/**
 * Monitors battery state inside the shared foreground service and switches the configured charger device.
 * Only registers continuous ACTION_BATTERY_CHANGED broadcasts while battery percentage rules actually need them.
 */
internal class PhoneChargerMonitor(
    private val context: Context,
    private val scope: CoroutineScope,
    private val store: PrivateStore,
    private val network: NetworkGate,
    private val onStatus: (String) -> Unit,
) {
    private val settings = MutableStateFlow(PhoneChargerSettings())
    private val battery = MutableStateFlow<Int?>(null)
    private val stopped = MutableStateFlow(false)

    private var activePairing: Pairing? = null
    private var worker: Job? = null
    private var wasPlugged: Boolean? = null
    private var lastRawLevel = Int.MIN_VALUE
    private var lastRawScale = Int.MIN_VALUE
    private var lastRawPlugged: Boolean? = null
    private var powerListening = false
    private var batteryListening = false
    private var lastReported = DEFAULT_STATUS

    private val powerReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            when (intent.action) {
                Intent.ACTION_POWER_CONNECTED -> {
                    wasPlugged = true
                    lastRawPlugged = true
                    syncBatteryReceiver()
                    stopped.value = false
                }
                Intent.ACTION_POWER_DISCONNECTED -> {
                    val previouslyPlugged = wasPlugged
                    wasPlugged = false
                    lastRawPlugged = false
                    if (previouslyPlugged == true) stopped.value = true
                    syncBatteryReceiver()
                }
            }
        }
    }

    private val batteryReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) = readBattery(intent)
    }

    fun update(config: PhoneChargerSettings, pairing: Pairing?) {
        if (!config.active || pairing == null) {
            stop()
            return
        }
        settings.value = config
        if (worker?.isActive == true && activePairing == pairing) {
            syncBatteryReceiver()
            return
        }
        stop()
        activePairing = pairing
        report(DEFAULT_STATUS)

        val current = context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
        current?.let(::readBattery)

        val powerFilter = IntentFilter().apply {
            addAction(Intent.ACTION_POWER_CONNECTED)
            addAction(Intent.ACTION_POWER_DISCONNECTED)
        }
        ContextCompat.registerReceiver(context, powerReceiver, powerFilter, ContextCompat.RECEIVER_NOT_EXPORTED)
        powerListening = true
        syncBatteryReceiver()

        val kernel = Kernel(pairing, commandTimeout = true)
        worker = scope.launch {
            combine(settings, battery, stopped) { currentConfig, percent, ended ->
                currentConfig to currentConfig.desiredAt(percent, ended)
            }.distinctUntilChanged().collectLatest { (currentConfig, desired) ->
                val device = currentConfig.deviceId
                if (device == null || desired == null) {
                    report(DEFAULT_STATUS)
                    return@collectLatest
                }
                var retry = INITIAL_RETRY_MILLIS
                while (true) {
                    network.awaitOnline()
                    try {
                        val applied = withContext(Dispatchers.IO) {
                            ensureActive()
                            if (store.phoneCharger() != currentConfig) return@withContext false
                            val outcome = kernel.apply(ShortcutAction(device, desired))
                            // The switch already happened, so a failed announcement must not retry it
                            if (!outcome.startsWith("Already")) runCatching {
                                kernel.publish(
                                    type = "phone-charger",
                                    message = message(currentConfig, desired),
                                    level = "Info",
                                    category = "Activity",
                                    source = "Devices",
                                )
                            }
                            true
                        }
                        if (applied) report(DEFAULT_STATUS)
                        break
                    } catch (cancelled: CancellationException) {
                        throw cancelled
                    } catch (failure: Exception) {
                        val detail = (failure as? KernelFailure)?.message ?: "Kernel unreachable"
                        report("$detail · Retrying")
                        val woken = network.waitRetry(retry)
                        retry = NetworkGate.nextBackoff(retry, INITIAL_RETRY_MILLIS, MAX_RETRY_MILLIS, woken)
                    }
                }
            }
        }
    }

    fun stop() {
        worker?.cancel()
        worker = null
        activePairing = null
        if (batteryListening) {
            batteryListening = false
            runCatching { context.unregisterReceiver(batteryReceiver) }
        }
        if (powerListening) {
            powerListening = false
            runCatching { context.unregisterReceiver(powerReceiver) }
        }
        wasPlugged = null
        lastRawLevel = Int.MIN_VALUE
        lastRawScale = Int.MIN_VALUE
        lastRawPlugged = null
        battery.value = null
        stopped.value = false
        lastReported = DEFAULT_STATUS
    }

    private fun syncBatteryReceiver() {
        val needed = settings.value.needsBatteryLevel(wasPlugged)
        if (needed && !batteryListening) {
            val sticky = ContextCompat.registerReceiver(
                context, batteryReceiver, IntentFilter(Intent.ACTION_BATTERY_CHANGED), ContextCompat.RECEIVER_NOT_EXPORTED,
            )
            batteryListening = true
            sticky?.let(::readBattery)
        } else if (!needed && batteryListening) {
            batteryListening = false
            runCatching { context.unregisterReceiver(batteryReceiver) }
        }
    }

    private fun readBattery(intent: Intent) {
        if (intent.action != Intent.ACTION_BATTERY_CHANGED) return
        val level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
        val scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 0)
        // A charge limit keeps the phone on cable power, so only unplugging counts as charging having stopped
        val plugged = intent.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0
        if (level == lastRawLevel && scale == lastRawScale && plugged == lastRawPlugged) return
        lastRawLevel = level
        lastRawScale = scale
        lastRawPlugged = plugged
        if (plugged) stopped.value = false else if (wasPlugged == true) stopped.value = true
        wasPlugged = plugged
        battery.value = if (scale > 0 && level in 0..scale) (100L * level / scale).toInt() else null
        syncBatteryReceiver()
    }

    private fun message(config: PhoneChargerSettings, desired: DesiredState): String =
        "${config.deviceName.ifBlank { "Phone charger" }} turned ${desired.name.lowercase()}. " +
            config.reason(desired, battery.value, stopped.value)

    private fun report(message: String) {
        if (message == lastReported) return
        lastReported = message
        onStatus(message)
    }

    companion object {
        const val DEFAULT_STATUS = "Monitoring battery level"
        private const val INITIAL_RETRY_MILLIS = 5_000L
        private const val MAX_RETRY_MILLIS = 300_000L
    }
}
