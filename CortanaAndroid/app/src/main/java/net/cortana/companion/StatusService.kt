package net.cortana.companion

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.net.Uri
import android.os.IBinder
import java.time.OffsetDateTime
import kotlinx.coroutines.*

class StatusService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val manager by lazy { getSystemService(NotificationManager::class.java) }
    private var worker: Job? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        manager.createNotificationChannels(listOf(
            NotificationChannel("status", "Status", NotificationManager.IMPORTANCE_LOW),
            NotificationChannel("alerts", "Alerts", NotificationManager.IMPORTANCE_DEFAULT),
        ))
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (worker?.isActive == true) return START_STICKY
        startForeground(1, status("Connecting…"))
        worker = scope.launch {
            val pairing = runCatching { PrivateStore(this@StatusService).pairing() }.getOrNull()
            if (pairing == null) {
                stopSelf()
                return@launch
            }
            val kernel = Kernel(pairing)
            var listener: Job? = null
            while (isActive) {
                try {
                    val current = kernel.statusNotification()
                    ensureActive()
                    if (!current.enabled || !manager.areNotificationsEnabled()) {
                        listener?.cancel()
                        manager.cancel(2)
                        stopSelf()
                        break
                    }
                    manager.notify(1, status(current.line, millis(current.timestamp), pairing))
                    if (listener == null) listener = launch { listen(kernel, pairing) }
                } catch (e: Exception) {
                    ensureActive()
                    manager.notify(1, status("Kernel unavailable · reconnecting"))
                }
                delay(15000)
            }
        }
        return START_STICKY
    }

    private suspend fun listen(kernel: Kernel, pairing: Pairing) {
        val context = currentCoroutineContext()
        while (context.isActive) {
            try {
                kernel.alerts({ context.isActive }, { entry ->
                    context.ensureActive()
                    val alert = Notification.Builder(this, "alerts")
                        .setContentTitle("Cortana · ${entry.source}")
                        .setContentText(entry.message)
                        .setContentIntent(open(pairing, "logs"))
                        .setWhen(millis(entry.timestamp)).setShowWhen(true)
                        .setStyle(Notification.BigTextStyle().bigText(entry.message))
                        .setAutoCancel(true).setSmallIcon(R.drawable.ic_cortana)
                    manager.notify(2, alert.build())
                })
            } catch (_: Exception) {
                context.ensureActive()
            }
            delay(5000)
        }
    }

    private fun millis(time: String) = runCatching { OffsetDateTime.parse(time).toInstant().toEpochMilli() }
        .getOrDefault(System.currentTimeMillis())

    private fun open(pairing: Pairing?, page: String = ""): PendingIntent {
        val intent = if (pairing != null && pairing.base.path.endsWith("/api/"))
            Intent(Intent.ACTION_VIEW, Uri.parse(pairing.base.resolve("../$page").toString()))
        else Intent(this, MainActivity::class.java)
        return PendingIntent.getActivity(this, if (page.isEmpty()) 0 else 1, intent,
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
    }

    private fun status(line: String, timestamp: Long = System.currentTimeMillis(), pairing: Pairing? = null) =
        Notification.Builder(this, "status").setContentTitle("Cortana").setContentText(line)
            .setStyle(Notification.BigTextStyle().bigText(line)).setSmallIcon(R.drawable.ic_cortana)
            .setContentIntent(open(pairing)).setWhen(timestamp).setShowWhen(true)
            .setOnlyAlertOnce(true).setOngoing(true).build()

    override fun onDestroy() {
        scope.cancel()
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }
}
