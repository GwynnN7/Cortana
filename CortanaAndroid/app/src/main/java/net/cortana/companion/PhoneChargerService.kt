package net.cortana.companion

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.BatteryManager
import android.os.IBinder
import android.util.Log
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class PhoneChargerService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val store by lazy { PrivateStore(this) }
    private val notices by lazy { getSystemService(NotificationManager::class.java) }
    private val settings = MutableStateFlow(PhoneChargerSettings())
    private val battery = MutableStateFlow<Int?>(null)
    private val stopped = MutableStateFlow(false)
    private var wasPlugged: Boolean? = null
    private var listening = false
    private val batteryReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) = readBattery(intent)
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        settings.value = store.phoneCharger()
        if (!listening) {
            // Android requires a notification while the service runs. A minimum-importance channel keeps it
            // silent and out of the status bar. The old low-importance channel cannot be changed in place.
            notices.deleteNotificationChannel(LEGACY_CHANNEL)
            notices.createNotificationChannel(NotificationChannel(CHANNEL, "Phone charger monitoring", NotificationManager.IMPORTANCE_MIN))
            startForeground(ID, notification("Monitoring battery level"))
        }
        if (!settings.value.active) {
            stopSelf(startId)
            return START_NOT_STICKY
        }
        if (listening) return START_STICKY

        val current = ContextCompat.registerReceiver(this, batteryReceiver,
            IntentFilter(Intent.ACTION_BATTERY_CHANGED), ContextCompat.RECEIVER_NOT_EXPORTED)
        listening = true
        current?.let(::readBattery)
        scope.launch {
            val pairing = withContext(Dispatchers.IO) { runCatching { store.pairing() }.getOrNull() }
            if (pairing == null) {
                stopSelf()
                return@launch
            }
            val kernel = Kernel(pairing, commandTimeout = true)
            combine(settings, battery, stopped) { config, percent, ended -> config to config.desiredAt(percent, ended) }
                .distinctUntilChanged().collectLatest { (config, desired) ->
                    val device = config.deviceId
                    if (device == null || desired == null) {
                        report("Monitoring battery level")
                        return@collectLatest
                    }
                    var retry = 5_000L
                    while (true) {
                        try {
                            val applied = withContext(Dispatchers.IO) {
                                ensureActive()
                                if (store.phoneCharger() != config) return@withContext false
                                val outcome = kernel.apply(ShortcutAction(device, desired))
                                // The switch already happened, so a failed announcement must not retry it
                                if (!outcome.startsWith("Already")) runCatching {
                                    kernel.publish("phone-charger", message(config, desired))
                                }
                                true
                            }
                            if (applied) {
                                report("Monitoring battery level")
                            }
                            break
                        } catch (cancelled: CancellationException) {
                            throw cancelled
                        } catch (failure: Exception) {
                            val detail = (failure as? KernelFailure)?.message ?: "Kernel unreachable"
                            report("$detail · Retrying")
                            delay(retry)
                            retry = (retry * 2).coerceAtMost(60_000L)
                        }
                    }
                }
        }
        return START_STICKY
    }

    private fun readBattery(intent: Intent) {
        if (intent.action != Intent.ACTION_BATTERY_CHANGED) return
        val level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
        val scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 0)
        // A charge limit keeps the phone on cable power, so only unplugging counts as charging having stopped
        val plugged = intent.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0
        if (plugged) stopped.value = false else if (wasPlugged == true) stopped.value = true
        wasPlugged = plugged
        battery.value = if (scale > 0 && level in 0..scale) (100L * level / scale).toInt() else null
    }

    private fun message(config: PhoneChargerSettings, desired: DesiredState): String =
        "${config.deviceName.ifBlank { "Phone charger" }} turned ${desired.name.lowercase()}. " +
            config.reason(desired, battery.value, stopped.value)

    private fun report(message: String) = notices.notify(ID, notification(message))

    private fun notification(message: String): Notification = Notification.Builder(this, CHANNEL)
        .setSmallIcon(R.drawable.ic_cortana)
        .setContentTitle("Phone charger automation")
        .setContentText(message)
        .setContentIntent(StatusService.openInbox(this))
        .setOngoing(true)
        .setOnlyAlertOnce(true)
        .setShowWhen(false)
        .build()

    override fun onDestroy() {
        scope.cancel()
        if (listening) unregisterReceiver(batteryReceiver)
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }

    internal companion object {
        private const val LEGACY_CHANNEL = "phone-charger"
        private const val CHANNEL = "phone-charger-monitor"
        private const val ID = 3

        fun sync(context: Context, enabled: Boolean) {
            val service = Intent(context, PhoneChargerService::class.java)
            if (enabled) context.startForegroundService(service) else context.stopService(service)
        }
    }
}

class PhoneChargerRestartReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action !in listOf(Intent.ACTION_BOOT_COMPLETED, Intent.ACTION_MY_PACKAGE_REPLACED)) return
        if (!PrivateStore(context).phoneCharger().active) return
        try {
            PhoneChargerService.sync(context, enabled = true)
        } catch (failure: IllegalStateException) {
            Log.w("PhoneCharger", "Android deferred charger monitoring until the app is opened", failure)
        }
    }
}
