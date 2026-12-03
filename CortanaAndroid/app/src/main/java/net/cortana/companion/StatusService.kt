package net.cortana.companion

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.net.Uri
import android.graphics.drawable.Icon
import android.os.IBinder
import androidx.compose.ui.graphics.toArgb
import kotlinx.coroutines.*

class StatusService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val manager by lazy { getSystemService(NotificationManager::class.java) }
    private val store by lazy { PrivateStore(this) }
    private var placementObserver: AutoCloseable? = null
    private var worker: Job? = null
    private var inboxRefresh: Job? = null
    private var line = "Connecting…"
    private var quiet: Alert? = null
    private var quietTimeout: Job? = null
    private var inboxVersion: String? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        manager.createNotificationChannel(NotificationChannel("status", "Status", NotificationManager.IMPORTANCE_LOW))
        manager.createNotificationChannel(NotificationChannel("alerts", "Important alerts", NotificationManager.IMPORTANCE_HIGH))
        placementObserver = store.observeAlertPlacement {
            if (worker?.isActive == true && quiet != null) publish()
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
            val kernel = Kernel(config)
            var streamed = false
            // Some older proxies wait for the first SSE heartbeat before flushing headers.
            var activeConnection = true
            var legacyPolling: Job? = null
            var refresh: Job? = null

            fun accept(current: StatusNotification) {
                if (!current.enabled || !manager.areNotificationsEnabled()) {
                    activeConnection = false
                    inboxRefresh?.cancel()
                    for (notice in manager.activeNotifications) {
                        if (notice.id == ALERT_ID) manager.cancel(notice.tag, ALERT_ID)
                    }
                    stopSelf()
                    return
                }
                line = current.line
                if (current.inboxVersion != null && current.inboxVersion != inboxVersion) {
                    inboxVersion = current.inboxVersion
                    refreshInbox(kernel)
                }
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
                    inboxVersion = null
                    startLegacyPolling()
                }, onStatus = { current ->
                    streamed = true
                    legacyPolling?.cancel()
                    refresh?.cancel()
                    accept(current)
                }, onAlert = { alert ->
                    if (activeConnection) {
                        refreshLegacy()
                        if (inboxVersion == null) {
                            if (alert.important) promote(alert) else showQuiet(alert)
                            publish()
                        }
                    }
                }, onDisconnect = {
                    activeConnection = false
                    legacyPolling?.cancel()
                    refresh?.cancel()
                    reconnecting()
                })
            }
            launch { Controls.changed.collect { refreshLegacy() } }
            launch { InboxUpdates.changed.collect { if (inboxVersion != null) refreshInbox(kernel) } }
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

    private fun refreshInbox(kernel: Kernel) {
        inboxRefresh?.cancel()
        inboxRefresh = scope.launch {
            val entries = readInbox(kernel)
            val seen = store.seenAlerts()
            val update = newestQuietUpdate(entries, seen)
            if (update != null) showQuiet(update)
            else if (quiet != null && quiet !in entries) showQuiet(null)

            val important = entries.filter { it.important }
            val keep = important.mapNotNull { it.id }.toSet()
            for (notice in manager.activeNotifications) {
                val tag = notice.tag
                if (notice.id == ALERT_ID && tag != null && tag !in keep) manager.cancel(tag, ALERT_ID)
            }

            val active = manager.activeNotifications.filter { it.id == ALERT_ID }.associateBy { it.tag }
            for (entry in important.asReversed()) {
                val id = entry.id ?: continue
                val version = entry.version ?: continue
                val previous = active[id]
                if (seen[id] != version || (previous != null && previous.notification.extras.getString(EXTRA_VERSION) != version))
                    promote(entry)
            }
            val versions = entries.mapNotNull { entry -> entry.id?.let { id -> entry.version?.let { id to it } } }.toMap()
            store.saveSeenAlerts((versions.entries + seen.entries.filterNot { it.key in versions }).take(300).associate { it.toPair() })
            publish()
            InboxUpdates.changedInService.tryEmit(Unit)
        }
    }

    private fun showQuiet(update: Alert?) {
        quietTimeout?.cancel()
        quiet = update
        quietTimeout = update?.let {
            scope.launch {
                delay(UPDATE_DISPLAY_MILLIS)
                quiet = null
                publish()
            }
        }
    }

    private suspend fun readInbox(kernel: Kernel): List<Alert> {
        var retry = 2000L
        while (true) {
            try {
                return withContext(Dispatchers.IO) { kernel.inbox(androidOnly = true) }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (_: Exception) {
                delay(retry)
                retry = (retry * 2).coerceAtMost(30000L)
            }
        }
    }

    private fun promote(alert: Alert) {
        val title = alert.type?.replace('-', ' ')?.replaceFirstChar(Char::uppercaseChar) ?: alert.source
        val builder = Notification.Builder(this, "alerts")
            .setSmallIcon(R.drawable.ic_cortana)
            .setContentTitle(title)
            .setContentText(alert.message)
            .setStyle(Notification.BigTextStyle().bigText(alert.message))
            .setContentIntent(open(alert, chat = true))
            .setAutoCancel(true)
            .setOnlyAlertOnce(true)
            .setTimeoutAfter(promotedTimeout(alert))
            .setExtras(android.os.Bundle().apply { putString(EXTRA_VERSION, alert.version) })
        if (alert.id != null && alert.version != null) {
            builder.addAction(Notification.Action.Builder(null, "Dismiss", Controls.dismissAlert(this, alert.id, alert.version)).build())
        }
        manager.notify(alert.id ?: "legacy", ALERT_ID, builder.build())
    }

    private fun publish() = manager.notify(ID, notification())

    private fun open(alert: Alert? = null, chat: Boolean = false): PendingIntent {
        val intent = Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP)
        if (chat) intent.action = OPEN_CHAT
        if (alert?.id != null && alert.version != null) {
            intent.data = Uri.parse("cortana-inbox://open/${alert.id}/${alert.version}")
            intent.putExtra(EXTRA_ID, alert.id)
            intent.putExtra(EXTRA_VERSION, alert.version)
        }
        return PendingIntent.getActivity(this, if (chat) 1 else 0, intent,
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
    }

    private fun notification(): Notification {
        val text = store.alertPlacement().notificationText(line, quiet?.message)
        val builder = Notification.Builder(this, "status")
            .setContentText(text.body)
            .setSmallIcon(R.drawable.ic_cortana)
            .setColor(CompanionPalette.Accent.toArgb())
            .setContentIntent(open(quiet, chat = quiet != null))
            .setShowWhen(false)
            .setOnlyAlertOnce(true)
            .setOngoing(true)
        text.title?.let { builder.setContentTitle(it) }
        if (quiet != null) builder.setStyle(Notification.BigTextStyle().bigText(text.body))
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

    internal companion object {
        private const val ID = 1
        const val ALERT_ID = 2
        const val OPEN_CHAT = "net.cortana.companion.OPEN_CHAT"
        const val EXTRA_ID = "inbox-id"
        const val EXTRA_VERSION = "inbox-version"

        fun cancelVersion(manager: NotificationManager, id: String, version: String) {
            if (manager.activeNotifications.any {
                    it.id == ALERT_ID && it.tag == id && it.notification.extras.getString(EXTRA_VERSION) == version
                }) manager.cancel(id, ALERT_ID)
        }
    }
}
