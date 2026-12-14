package net.cortana.companion

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.graphics.drawable.Icon
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import android.util.Log
import androidx.compose.ui.graphics.toArgb
import androidx.core.content.ContextCompat
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.*

/**
 * Single background foreground service for both live Kernel status/alerts and phone charger automation.
 * When both are active, they share one process loop, one network monitor, and one ongoing notification.
 */
class StatusService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val manager by lazy { getSystemService(NotificationManager::class.java) }
    private val power by lazy { getSystemService(PowerManager::class.java) }
    private val store by lazy { PrivateStore(this) }
    private val networkGate = NetworkGate(initiallyOnline = true)
    private val activeSseAbort = AtomicReference<(() -> Unit)?>(null)

    private var networkMonitor: AndroidNetworkMonitor? = null
    private var chargerMonitor: PhoneChargerMonitor? = null
    private var placementObserver: AutoCloseable? = null
    private var actionsObserver: AutoCloseable? = null
    private var reconcileJob: Job? = null
    private var statusWorker: Job? = null
    private var statusPairing: Pairing? = null
    private var inboxRefresh: Job? = null
    private var quietTimeout: Job? = null

    private var foreground = false
    private var wantStatus = false
    private var wantCharger = false
    private var screenInteractive = true
    private var screenListening = false

    private var alertPlacement = AlertPlacement.Body
    private var notificationActions: List<ControlTarget> = emptyList()
    private var line = "Connecting…"
    private var chargerLine = PhoneChargerMonitor.DEFAULT_STATUS
    private var quiet: Alert? = null
    private var inboxVersion: String? = null
    private var lastPublished: RenderedNotice? = null
    private var pendingPublish = false

    private val screenReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            when (intent.action) {
                Intent.ACTION_SCREEN_OFF -> screenInteractive = false
                Intent.ACTION_SCREEN_ON -> {
                    screenInteractive = true
                    if (pendingPublish) publish()
                }
            }
        }
    }

    private data class RenderedNotice(
        val channel: String,
        val title: String?,
        val body: String,
        val bigText: Boolean,
        val actions: List<ControlTarget>,
    )

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        manager.createNotificationChannel(NotificationChannel(STATUS_CHANNEL, "Status", NotificationManager.IMPORTANCE_LOW))
        manager.createNotificationChannel(NotificationChannel(ALERTS_CHANNEL, "Messages", NotificationManager.IMPORTANCE_HIGH))
        // Keep the charger-only fallback channel silent and out of the status bar.
        manager.deleteNotificationChannel(LEGACY_CHARGER_CHANNEL)
        manager.createNotificationChannel(
            NotificationChannel(CHARGER_CHANNEL, "Phone charger monitoring", NotificationManager.IMPORTANCE_MIN),
        )
        manager.cancel(LEGACY_CHARGER_NOTIFICATION_ID)

        alertPlacement = store.alertPlacement()
        notificationActions = store.notificationActions()
        screenInteractive = runCatching { power.isInteractive }.getOrDefault(true)

        placementObserver = store.observeAlertPlacement {
            alertPlacement = store.alertPlacement()
            if (wantStatus && quiet != null) publish()
        }
        actionsObserver = store.observeNotificationActions {
            notificationActions = store.notificationActions()
            if (wantStatus) publish()
        }
        networkMonitor = AndroidNetworkMonitor(this, networkGate) {
            // Abort a stale SSE socket immediately when the underlying network drops or switches.
            activeSseAbort.getAndSet(null)?.invoke()
        }
        chargerMonitor = PhoneChargerMonitor(this, scope, store, networkGate) { status ->
            chargerLine = status
            if (!wantStatus && wantCharger) publish(allowWhileScreenOff = true)
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val hasPairing = store.hasPairing()
        val chargerConfig = store.phoneCharger()
        wantStatus = hasPairing && store.statusAlertsEnabled() && canNotify(this)
        wantCharger = hasPairing && chargerConfig.active

        if (!foreground) {
            val initial = buildRenderedNotice() ?: RenderedNotice(
                CHARGER_CHANNEL, "Phone charger automation", PhoneChargerMonitor.DEFAULT_STATUS, false, emptyList(),
            )
            startForeground(ID, buildNotification(initial))
            foreground = true
            lastPublished = initial
            pendingPublish = false
        }

        if (!wantStatus && !wantCharger) {
            stopStatusMonitoring()
            chargerMonitor?.stop()
            stopSelf(startId)
            return START_NOT_STICKY
        }

        if (intent?.action == ACTION_NUDGE) networkGate.nudge()

        reconcileJob?.cancel()
        reconcileJob = scope.launch {
            val pairing = withContext(Dispatchers.IO) { runCatching { store.pairing() }.getOrNull() }
            if (pairing == null) {
                stopStatusMonitoring()
                chargerMonitor?.stop()
                stopSelf()
                return@launch
            }
            if (wantStatus) startStatusMonitoring(pairing) else stopStatusMonitoring()
            if (wantCharger) chargerMonitor?.update(chargerConfig, pairing) else chargerMonitor?.stop()
            publish(allowWhileScreenOff = true)
        }
        return START_STICKY
    }

    private fun startStatusMonitoring(config: Pairing) {
        registerScreenReceiver()
        if (statusWorker?.isActive == true && statusPairing == config) return
        stopStatusWorkerOnly()
        statusPairing = config
        line = "Connecting…"
        val kernel = Kernel(config)
        statusWorker = scope.launch {
            var streamed = false
            var activeConnection = false
            var legacyPolling: Job? = null
            var refresh: Job? = null

            fun accept(current: StatusNotification) {
                if (!current.enabled || !manager.areNotificationsEnabled()) {
                    activeConnection = false
                    store.setStatusAlertsEnabled(false)
                    wantStatus = false
                    stopStatusMonitoring()
                    if (wantCharger) publish(allowWhileScreenOff = true) else stopSelf()
                    return
                }
                val lineChanged = line != current.line
                line = current.line
                if (current.inboxVersion == null) {
                    inboxVersion = null
                } else if (current.inboxVersion != inboxVersion) {
                    inboxVersion = current.inboxVersion
                    refreshInbox(kernel)
                }
                if (lineChanged || lastPublished?.channel != STATUS_CHANNEL) publish()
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
                    delay(LEGACY_INITIAL_DELAY_MILLIS)
                    while (isActive) {
                        refreshLegacy()
                        delay(LEGACY_POLL_INTERVAL_MILLIS)
                    }
                }
            }

            launch(Dispatchers.IO) {
                listen(
                    kernel = kernel,
                    onConnect = {
                        activeConnection = true
                        streamed = false
                        startLegacyPolling()
                    },
                    onStatus = { current ->
                        streamed = true
                        InboxUpdates.streaming.value = true
                        legacyPolling?.cancel()
                        refresh?.cancel()
                        accept(current)
                    },
                    onAlert = { alert ->
                        if (activeConnection) {
                            refreshLegacy()
                            if (inboxVersion == null) {
                                if (alert.important) promote(alert) else showQuiet(alert)
                                publish()
                            }
                        }
                    },
                    onDisconnect = {
                        activeConnection = false
                        InboxUpdates.streaming.value = false
                        legacyPolling?.cancel()
                        refresh?.cancel()
                        inboxRefresh?.cancel()
                        reconnecting()
                    },
                )
            }
            launch {
                Controls.changed.collect {
                    if (!activeConnection) networkGate.nudge()
                    refreshLegacy()
                }
            }
            launch { InboxUpdates.changed.collect { if (inboxVersion != null) refreshInbox(kernel) } }
        }
    }

    private fun stopStatusWorkerOnly() {
        activeSseAbort.getAndSet(null)?.invoke()
        statusWorker?.cancel()
        statusWorker = null
        statusPairing = null
        inboxRefresh?.cancel()
        inboxRefresh = null
        quietTimeout?.cancel()
        quietTimeout = null
        quiet = null
        InboxUpdates.streaming.value = false
    }

    private fun stopStatusMonitoring() {
        stopStatusWorkerOnly()
        unregisterScreenReceiver()
        for (notice in manager.activeNotifications) {
            if (notice.id == ALERT_ID) manager.cancel(notice.tag, ALERT_ID)
        }
    }

    private fun registerScreenReceiver() {
        if (screenListening) return
        screenInteractive = runCatching { power.isInteractive }.getOrDefault(true)
        val filter = IntentFilter().apply {
            addAction(Intent.ACTION_SCREEN_ON)
            addAction(Intent.ACTION_SCREEN_OFF)
        }
        ContextCompat.registerReceiver(this, screenReceiver, filter, ContextCompat.RECEIVER_NOT_EXPORTED)
        screenListening = true
    }

    private fun unregisterScreenReceiver() {
        if (!screenListening) return
        screenListening = false
        runCatching { unregisterReceiver(screenReceiver) }
    }

    private fun reconnecting() {
        val offline = if (networkGate.isOnline) "Kernel unavailable · reconnecting" else "Offline · waiting for network"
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
        var retry = INITIAL_RETRY_MILLIS
        while (context.isActive) {
            if (!networkGate.isOnline) {
                scope.launch { onDisconnect() }
                networkGate.awaitOnline()
                retry = INITIAL_RETRY_MILLIS
            }
            try {
                kernel.alerts(
                    keepGoing = { context.isActive },
                    receive = { alert ->
                        retry = INITIAL_RETRY_MILLIS
                        if (context.isActive) scope.launch { onAlert(alert) }
                    },
                    receiveStatus = { status ->
                        retry = INITIAL_RETRY_MILLIS
                        if (context.isActive) scope.launch { onStatus(status) }
                    },
                    connected = { if (context.isActive) scope.launch { onConnect() } },
                    onAbortHandle = { handle -> activeSseAbort.set(handle) },
                )
            } catch (_: Exception) {
                context.ensureActive()
            } finally {
                activeSseAbort.set(null)
            }
            if (context.isActive) scope.launch { onDisconnect() }
            val woken = networkGate.waitRetry(retry)
            retry = NetworkGate.nextBackoff(retry, INITIAL_RETRY_MILLIS, MAX_RETRY_MILLIS, woken)
        }
    }

    private fun refreshInbox(kernel: Kernel) {
        inboxRefresh?.cancel()
        inboxRefresh = scope.launch {
            val entries = readInbox(kernel)
            val seen = withContext(Dispatchers.IO) { store.seenAlerts() }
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
            val updatedSeen = (versions.entries + seen.entries.filterNot { it.key in versions }).take(300).associate { it.toPair() }
            if (updatedSeen != seen) {
                withContext(Dispatchers.IO) { store.saveSeenAlerts(updatedSeen) }
            }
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
        var retry = INITIAL_RETRY_MILLIS
        while (true) {
            networkGate.awaitOnline()
            try {
                return withContext(Dispatchers.IO) { kernel.inbox(androidOnly = true) }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (_: Exception) {
                val woken = networkGate.waitRetry(retry)
                retry = NetworkGate.nextBackoff(retry, INITIAL_RETRY_MILLIS, MAX_RETRY_MILLIS, woken)
            }
        }
    }

    private fun promote(alert: Alert) {
        val title = if (alert.source.equals("Sensors", ignoreCase = true)) "Hardware"
            else alert.type?.replace('-', ' ')?.replaceFirstChar(Char::uppercaseChar) ?: alert.source
        val builder = Notification.Builder(this, ALERTS_CHANNEL)
            .setSmallIcon(R.drawable.ic_cortana)
            .setContentTitle(title)
            .setContentText(alert.message)
            .setStyle(Notification.BigTextStyle().bigText(alert.message))
            .setContentIntent(openInbox(this, alert.priority))
            .setAutoCancel(true)
            .setOnlyAlertOnce(true)
            .setTimeoutAfter(promotedTimeout(alert))
            .setExtras(android.os.Bundle().apply { putString(EXTRA_VERSION, alert.version) })
        if (alert.id != null && alert.version != null) {
            builder.addAction(Notification.Action.Builder(null, "Dismiss", Controls.dismissAlert(this, alert.id, alert.version)).build())
        }
        manager.notify(alert.id ?: "legacy", ALERT_ID, builder.build())
    }

    private fun buildRenderedNotice(): RenderedNotice? = when {
        wantStatus -> {
            val text = alertPlacement.notificationText(line, quiet?.message)
            RenderedNotice(STATUS_CHANNEL, text.title, text.body, quiet != null, notificationActions)
        }
        wantCharger -> RenderedNotice(CHARGER_CHANNEL, "Phone charger automation", chargerLine, false, emptyList())
        else -> null
    }

    private fun publish(allowWhileScreenOff: Boolean = false) {
        val target = buildRenderedNotice() ?: return
        if (target == lastPublished) {
            pendingPublish = false
            return
        }
        // Defer invisible status-line redraws while the screen is off; ACTION_SCREEN_ON flushes them immediately.
        if (wantStatus && !screenInteractive && !allowWhileScreenOff && lastPublished?.channel == STATUS_CHANNEL) {
            pendingPublish = true
            return
        }
        val built = buildNotification(target)
        if (!foreground || lastPublished?.channel != target.channel) {
            startForeground(ID, built)
            foreground = true
        } else {
            manager.notify(ID, built)
        }
        lastPublished = target
        pendingPublish = false
    }

    private fun buildNotification(target: RenderedNotice): Notification {
        val builder = Notification.Builder(this, target.channel)
            .setContentText(target.body)
            .setSmallIcon(R.drawable.ic_cortana)
            .setContentIntent(openInbox(this, if (target.channel == STATUS_CHANNEL) quiet?.priority else null))
            .setShowWhen(false)
            .setOnlyAlertOnce(true)
            .setOngoing(true)
        if (target.channel == STATUS_CHANNEL) builder.setColor(CompanionPalette.Accent.toArgb())
        target.title?.let { builder.setContentTitle(it) }
        if (target.bigText) builder.setStyle(Notification.BigTextStyle().bigText(target.body))
        target.actions.forEachIndexed { index, action ->
            builder.addAction(
                Notification.Action.Builder(
                    Icon.createWithResource(this, action.icon), action.label, Controls.notificationAction(this, index),
                ).build(),
            )
        }
        return builder.build()
    }

    override fun onDestroy() {
        reconcileJob?.cancel()
        stopStatusWorkerOnly()
        unregisterScreenReceiver()
        chargerMonitor?.stop()
        networkMonitor?.close()
        placementObserver?.close()
        actionsObserver?.close()
        scope.cancel()
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }

    internal companion object {
        private const val ID = 1
        const val ALERT_ID = 2
        private const val LEGACY_CHARGER_NOTIFICATION_ID = 3
        private const val STATUS_CHANNEL = "status"
        private const val ALERTS_CHANNEL = "alerts"
        private const val CHARGER_CHANNEL = "phone-charger-monitor"
        private const val LEGACY_CHARGER_CHANNEL = "phone-charger"
        private const val ACTION_NUDGE = "net.cortana.companion.NUDGE"
        private const val INITIAL_RETRY_MILLIS = 2_000L
        private const val MAX_RETRY_MILLIS = 300_000L
        private const val LEGACY_INITIAL_DELAY_MILLIS = 5_000L
        private const val LEGACY_POLL_INTERVAL_MILLIS = 15_000L

        // Retain the action value so notifications posted before the upgrade also open the inbox.
        const val OPEN_INBOX = "net.cortana.companion.OPEN_CHAT"
        const val EXTRA_LEVEL = "inbox-level"
        const val EXTRA_VERSION = "inbox-version"

        fun canNotify(context: Context): Boolean =
            context.getSystemService(NotificationManager::class.java).areNotificationsEnabled() &&
                (Build.VERSION.SDK_INT < 33 ||
                    context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED)

        fun shouldRun(context: Context): Boolean {
            val store = PrivateStore(context)
            if (!store.hasPairing()) return false
            return store.phoneCharger().active || (store.statusAlertsEnabled() && canNotify(context))
        }

        fun sync(context: Context, nudge: Boolean = false) {
            val intent = Intent(context, StatusService::class.java).apply {
                if (nudge) action = ACTION_NUDGE
            }
            if (shouldRun(context)) context.startForegroundService(intent)
            else context.stopService(intent)
        }

        fun openInbox(context: Context, level: InboxLevel? = null): PendingIntent {
            val intent = Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP)
                .setAction(OPEN_INBOX).putExtra(EXTRA_LEVEL, level?.name)
            return PendingIntent.getActivity(
                context, level?.let { it.ordinal + 2 } ?: 0, intent,
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
            )
        }

        fun cancelVersion(manager: NotificationManager, id: String, version: String) {
            if (manager.activeNotifications.any {
                    it.id == ALERT_ID && it.tag == id && it.notification.extras.getString(EXTRA_VERSION) == version
                }
            ) manager.cancel(id, ALERT_ID)
        }
    }
}

class PhoneChargerRestartReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action !in listOf(Intent.ACTION_BOOT_COMPLETED, Intent.ACTION_MY_PACKAGE_REPLACED)) return
        if (!StatusService.shouldRun(context)) return
        try {
            StatusService.sync(context)
        } catch (failure: IllegalStateException) {
            Log.w("StatusService", "Android deferred background service until the app is opened", failure)
        }
    }
}
