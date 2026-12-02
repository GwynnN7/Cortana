package net.cortana.companion

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.graphics.drawable.Icon
import android.os.IBinder
import android.os.SystemClock
import androidx.compose.ui.graphics.toArgb
import kotlinx.coroutines.*

class StatusService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val manager by lazy { getSystemService(NotificationManager::class.java) }
    private val store by lazy { PrivateStore(this) }
    private val appName by lazy { applicationInfo.loadLabel(packageManager).toString() }
    private var placementObserver: AutoCloseable? = null
    private var worker: Job? = null
    private var countdown: Job? = null
    private var pairing: Pairing? = null
    private var line = "Connecting…"
    private var event: Event? = null
    private var nextEventId = 0L

    private data class Event(val title: String, val expiresAt: Long, val id: Long)

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        manager.createNotificationChannel(NotificationChannel("status", "Status", NotificationManager.IMPORTANCE_LOW))
        manager.cancel(2) // Remove an alert left by an older companion.
        placementObserver = store.observeAlertPlacement {
            if (worker?.isActive == true) publish()
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (worker?.isActive == true) return START_STICKY
        startForeground(ID, notification())
        worker = scope.launch {
            val config = withContext(Dispatchers.IO) {
                runCatching { store.pairing() }.getOrNull()
            }
            if (config == null) {
                stopSelf()
                return@launch
            }
            pairing = config
            val kernel = Kernel(config)
            var streamed = false
            // Some older proxies wait for the first SSE heartbeat before flushing headers.
            var activeConnection = true
            var legacyPolling: Job? = null
            var refresh: Job? = null

            fun accept(current: StatusNotification) {
                if (!current.enabled || !manager.areNotificationsEnabled()) {
                    activeConnection = false
                    stopSelf()
                    return
                }
                line = current.line
                publish()
            }

            // Kernels built before status streaming still support the same alert stream and GET.
            fun refreshLegacy() {
                if (!activeConnection || streamed || refresh?.isActive == true) return
                refresh = launch {
                    try {
                        val current = withContext(Dispatchers.IO) { kernel.statusNotification() }
                        if (activeConnection && !streamed) accept(current)
                    } catch (_: Exception) {
                        ensureActive()
                        if (activeConnection && !streamed) reconnecting()
                    }
                }
            }

            fun startLegacyPolling() {
                if (legacyPolling?.isActive == true) return
                legacyPolling = launch {
                    delay(2000)
                    while (isActive) {
                        refreshLegacy()
                        delay(15000)
                    }
                }
            }

            startLegacyPolling()
            launch(Dispatchers.IO) {
                listen(kernel, onConnect = {
                    activeConnection = true
                    streamed = false
                    startLegacyPolling()
                }, onStatus = { current ->
                    streamed = true
                    legacyPolling?.cancel()
                    refresh?.cancel()
                    accept(current)
                }, onAlert = { alert ->
                    if (activeConnection) {
                        refreshLegacy()
                        show(alert)
                    }
                }, onDisconnect = {
                    activeConnection = false
                    legacyPolling?.cancel()
                    refresh?.cancel()
                    reconnecting()
                })
            }
            launch { Controls.changed.collect { refreshLegacy() } }
            launch { Controls.dismissed.collect { id -> if (event?.id == id) reset() } }
        }
        return START_STICKY
    }

    private fun reconnecting() {
        val offline = "Kernel unavailable · reconnecting"
        if (line == offline) return
        line = offline
        publish()
    }

    private suspend fun listen(
        kernel: Kernel,
        onConnect: () -> Unit,
        onStatus: (StatusNotification) -> Unit,
        onAlert: (Alert) -> Unit,
        onDisconnect: () -> Unit,
    ) {
        val context = currentCoroutineContext()
        var retry = 2000L
        while (context.isActive) {
            try {
                kernel.alerts({ context.isActive },
                    receive = { alert ->
                        retry = 2000L
                        if (context.isActive) scope.launch { onAlert(alert) }
                    },
                    receiveStatus = { status ->
                        retry = 2000L
                        if (context.isActive) scope.launch { onStatus(status) }
                    },
                    connected = { if (context.isActive) scope.launch { onConnect() } },
                )
            } catch (_: Exception) {
                context.ensureActive()
            }
            if (context.isActive) scope.launch { onDisconnect() }
            delay(retry)
            retry = (retry * 2).coerceAtMost(30000L)
        }
    }

    private fun show(alert: Alert) {
        val title = alert.message.lineSequence().joinToString(" ").trim()
        if (title.isEmpty()) return
        countdown?.cancel()
        event = Event(title, SystemClock.elapsedRealtime() + EVENT_MILLIS, ++nextEventId)
        countdown = scope.launch {
            while (secondsLeft() > 0) {
                publish()
                delay(1000)
            }
            event = null
            publish()
        }
    }

    private fun secondsLeft(): Long =
        (((event?.expiresAt ?: 0L) - SystemClock.elapsedRealtime() + 999L) / 1000L).coerceAtLeast(0)

    private fun reset() {
        countdown?.cancel()
        event = null
        publish()
    }

    private fun publish() = manager.notify(ID, notification())

    private fun open(page: String): PendingIntent {
        val target = pairing?.let { dashboardUrl(it.base, store.dashboard(), page) }
        val intent = target?.let(DashboardTab::intent) ?: Intent(this, MainActivity::class.java)
        return PendingIntent.getActivity(this, if (page.isEmpty()) 0 else 1, intent,
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
    }

    private fun notification(): Notification {
        val current = event
        val alert = current?.let { "${secondsLeft()}s · ${it.title}" }
        val text = store.alertPlacement().notificationText(appName, line, alert)
        val builder = Notification.Builder(this, "status")
            .setContentTitle(text.title)
            .setContentText(text.body)
            .setSmallIcon(R.drawable.ic_cortana)
            .setColor(CompanionPalette.Accent.toArgb())
            .setContentIntent(open(if (current == null) "" else "logs"))
            .setShowWhen(false)
            .setOnlyAlertOnce(true)
            .setOngoing(current == null)
        if (current != null) builder.setDeleteIntent(Controls.dismiss(this, current.id))
        for (target in listOf(ControlTarget.Lamp, ControlTarget.Sleep)) {
            builder.addAction(Notification.Action.Builder(
                Icon.createWithResource(this, target.icon), target.label, Controls.action(this, target),
            ).build())
        }
        return builder.build()
    }

    override fun onDestroy() {
        placementObserver?.close()
        scope.cancel()
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }

    private companion object {
        const val ID = 1
        const val EVENT_MILLIS = 10000L
    }
}
