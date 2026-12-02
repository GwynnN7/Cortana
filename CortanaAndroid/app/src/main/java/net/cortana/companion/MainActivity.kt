package net.cortana.companion

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ShortcutInfo
import android.content.pm.ShortcutManager
import android.graphics.drawable.Icon
import android.net.Uri
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.repeatOnLifecycle
import java.time.OffsetDateTime
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class MainActivity : ComponentActivity() {
    private val model by viewModels<CompanionModel>()
    private val notices by lazy { getSystemService(NotificationManager::class.java) }
    private var notice by mutableStateOf<String?>(null)
    private var alertState by mutableStateOf("Connecting to the private alert stream…")
    private val permission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) showStatus()
        else notice = "Notifications are disabled. Status and shortcuts are still available."
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        notices.createNotificationChannels(
            listOf(
                NotificationChannel("status", "Status", NotificationManager.IMPORTANCE_LOW),
                NotificationChannel("alerts", "Alerts", NotificationManager.IMPORTANCE_DEFAULT),
            ),
        )
        if (savedInstanceState == null) handle(intent)
        setContent {
            MaterialTheme(colorScheme = darkColorScheme(primary = Color(0xFF81E0FF))) {
                Screen()
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handle(intent)
    }

    private fun handle(intent: Intent) {
        if (intent.action == REFRESH) {
            if (canNotify()) showStatus()
            return
        }
        val uri = intent.data
        if (intent.action == Intent.ACTION_VIEW && uri?.scheme == "cortana-shortcut" && uri.host == "launch") {
            uri.pathSegments.singleOrNull()?.let(model::shortcut)
        }
    }

    @Composable
    private fun Screen() {
        val pairing = model.pairing
        LaunchedEffect(pairing) {
            if (pairing == null) return@LaunchedEffect
            lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    while (isActive) {
                        model.refresh()
                        delay(15000)
                    }
                }
                launch {
                    while (isActive) {
                        try {
                            withContext(Dispatchers.IO) {
                                val context = currentCoroutineContext()
                                Kernel(pairing).alerts(
                                    keepGoing = { context.isActive },
                                    receive = { alert -> if (context.isActive && canNotify()) showAlert(pairing, alert) },
                                    connected = { runOnUiThread { alertState = "Private alert stream connected." } },
                                )
                            }
                        } catch (canceled: kotlinx.coroutines.CancellationException) {
                            throw canceled
                        } catch (_: Exception) {
                            alertState = "Alert stream unavailable. Reconnecting…"
                        }
                        delay(5000)
                    }
                }
            }
        }

        Scaffold { padding ->
            Column(
                Modifier.fillMaxSize().padding(padding).verticalScroll(rememberScrollState()).padding(20.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                Text("Cortana", style = MaterialTheme.typography.headlineLarge)
                model.actionResult?.let { Text(it, color = MaterialTheme.colorScheme.primary) }
                model.error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
                notice?.let { Text(it) }
                if (pairing == null) Setup() else Status(pairing)
            }
        }
    }

    @Composable
    private fun Setup() {
        var address by remember { mutableStateOf("") }
        var key by remember { mutableStateOf("") }
        Text("Connect once to your private Kernel API.")
        OutlinedTextField(
            address, { address = it }, Modifier.fillMaxWidth(), singleLine = true,
            label = { Text("Private API URL") }, placeholder = { Text("https://your-dashboard/api/") },
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
        )
        OutlinedTextField(
            key, { key = it }, Modifier.fillMaxWidth(), singleLine = true,
            label = { Text("API key") }, visualTransformation = PasswordVisualTransformation(),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
        )
        Button(onClick = { model.pair(address, key) }, enabled = !model.working) {
            Text(if (model.working) "Connecting…" else "Connect")
        }
    }

    @Composable
    private fun Status(pairing: Pairing) {
        val current = model.status
        if (current == null) Text("Waiting for status…")
        else {
            Text("Kernel status", style = MaterialTheme.typography.titleLarge)
            Text("Reported ${displayTime(current.timestamp)}")
            Text(statusLine(current))
        }
        if (model.error != null && current != null) Text("Showing the last successful status.")
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Button(onClick = { model.refresh() }, enabled = !model.working) { Text("Refresh") }
            dashboard(pairing)?.let { target ->
                OutlinedButton(onClick = { startActivity(Intent(Intent.ACTION_VIEW, target)) }) { Text("Dashboard") }
            }
        }
        Text("Launcher shortcuts", style = MaterialTheme.typography.titleLarge)
        if (current != null) {
            ShortcutRow("Sleep", null, if (current.sleep) "On" else "Off")
            current.devices.filter { it.shortcut }.forEach { device -> ShortcutRow(device.name, device.id, device.state) }
        }
        Text("Notifications", style = MaterialTheme.typography.titleLarge)
        Text(if (current?.androidAlerts == false) "Enable Android alerts in the dashboard settings." else alertState)
        Button(onClick = ::requestStatus, enabled = !model.working) { Text("Show status notification") }
        OutlinedButton(onClick = {
            model.forget()
            notices.cancelAll()
            notice = "Connection cleared. Existing shortcuts are inactive."
        }, enabled = !model.working) { Text("Forget connection") }
    }

    @Composable
    private fun ShortcutRow(label: String, id: String?, state: String) {
        Text("$label · $state")
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            OutlinedButton(onClick = { pin(label, id, DesiredState.On) }) { Text("Pin On") }
            OutlinedButton(onClick = { pin(label, id, DesiredState.Off) }) { Text("Pin Off") }
        }
    }

    private fun pin(label: String, id: String?, desired: DesiredState) {
        val shortcuts = getSystemService(ShortcutManager::class.java)
        if (!shortcuts.isRequestPinShortcutSupported) {
            notice = "Your launcher does not support pinned shortcuts."
            return
        }
        try {
            val token = model.register(ShortcutAction(id, desired))
            val action = Intent(Intent.ACTION_VIEW, Uri.parse("cortana-shortcut://launch/$token"), this, MainActivity::class.java)
            val shortcut = ShortcutInfo.Builder(this, "${id?.let { "device:$it" } ?: "sleep"}:${desired.name}")
                .setShortLabel("$label ${desired.name}")
                .setIcon(Icon.createWithResource(this, R.drawable.ic_cortana))
                .setIntent(action)
                .build()
            notice = if (shortcuts.requestPinShortcut(shortcut, null)) "Confirm the shortcut in your launcher."
                else "The launcher declined the shortcut request."
        } catch (_: Exception) {
            notice = "Could not pin this shortcut."
        }
    }

    private fun canNotify(): Boolean = notices.areNotificationsEnabled() &&
        (Build.VERSION.SDK_INT < 33 || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED)

    private fun requestStatus() {
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            permission.launch(Manifest.permission.POST_NOTIFICATIONS)
        else if (canNotify()) showStatus()
        else notice = "Enable Cortana notifications in Android settings."
    }

    private fun showStatus() = model.statusNotification { current ->
        val refresh = PendingIntent.getActivity(
            this, 1, Intent(this, MainActivity::class.java).setAction(REFRESH),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val notification = Notification.Builder(this, "status")
            .setContentTitle("Cortana status")
            .setContentText(current.line)
            .setWhen(epoch(current.timestamp))
            .setShowWhen(true)
            .setSmallIcon(R.drawable.ic_cortana)
            .setOnlyAlertOnce(true)
            .addAction(Notification.Action.Builder(null, "Refresh", refresh).build())
        model.pairing?.let { addDashboard(notification, it) }
        notices.notify(STATUS_ID, notification.build())
    }

    private fun showAlert(config: Pairing, alert: Alert) {
        val notification = Notification.Builder(this, "alerts")
            .setContentTitle("Cortana · ${alert.source}")
            .setContentText(alert.message)
            .setStyle(Notification.BigTextStyle().bigText(alert.message))
            .setSmallIcon(R.drawable.ic_cortana)
            .setWhen(epoch(alert.timestamp))
            .setShowWhen(true)
            .setAutoCancel(true)
        addDashboard(notification, config, "logs")
        notices.notify(ALERT_ID, notification.build())
    }

    private fun addDashboard(builder: Notification.Builder, config: Pairing, page: String = "") {
        dashboard(config, page)?.let { target ->
            builder.setContentIntent(PendingIntent.getActivity(
                this, if (page.isEmpty()) 2 else 3, Intent(Intent.ACTION_VIEW, target),
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
            ))
        }
    }

    private fun dashboard(config: Pairing, page: String = ""): Uri? =
        if (config.base.path.endsWith("/api/")) Uri.parse(config.base.resolve("../$page").toString()) else null

    private fun epoch(value: String): Long = runCatching { OffsetDateTime.parse(value).toInstant().toEpochMilli() }
        .getOrDefault(System.currentTimeMillis())

    private fun displayTime(value: String): String = runCatching {
        OffsetDateTime.parse(value).atZoneSameInstant(java.time.ZoneId.systemDefault())
            .format(DateTimeFormatter.ofPattern("dd MMM HH:mm:ss z"))
    }.getOrDefault(value)

    private fun statusLine(current: CompanionStatus) = "${current.mood} · Desktop " +
        (if (current.desktopOnline) "online" else "offline") + " · Sleep " + if (current.sleep) "on" else "off"

    private companion object {
        const val REFRESH = "net.cortana.companion.REFRESH"
        const val STATUS_ID = 1
        const val ALERT_ID = 2
    }
}
