package net.cortana.companion

import android.Manifest
import android.app.NotificationManager
import android.content.Intent
import android.content.pm.PackageManager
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
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.repeatOnLifecycle
import java.time.OffsetDateTime
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    private val model by viewModels<CompanionModel>()
    private val notices by lazy { getSystemService(NotificationManager::class.java) }
    private var notice by mutableStateOf<String?>(null)
    private val store by lazy { PrivateStore(this) }
    private val permission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) showStatus()
        else notice = "Notifications are disabled. Status and shortcuts are still available."
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        if (handleShortcut(intent, savedInstanceState == null)) return
        setContent {
            MaterialTheme(colorScheme = darkColorScheme(primary = Color(0xFF81E0FF))) {
                Screen()
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleShortcut(intent, true)
    }

    private fun handleShortcut(intent: Intent, dispatch: Boolean): Boolean {
        val uri = intent.data ?: return false
        if (intent.action != Intent.ACTION_VIEW || uri.scheme != "cortana-shortcut" || uri.host != "launch") return false
        if (dispatch) uri.pathSegments.singleOrNull()?.let { token ->
            sendBroadcast(Intent(this, ShortcutReceiver::class.java).putExtra("token", token))
        }
        finish()
        return true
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
            }
        }

        LaunchedEffect(pairing, model.status?.androidAlerts) {
            lifecycle.repeatOnLifecycle(Lifecycle.State.RESUMED) {
                if (model.status?.androidAlerts == true && canNotify()) showStatus()
                else if (pairing == null || model.status?.androidAlerts == false)
                    stopService(Intent(this@MainActivity, StatusService::class.java))
            }
        }

        Scaffold { padding ->
            Column(
                Modifier.fillMaxSize().padding(padding).verticalScroll(rememberScrollState()).padding(20.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                Text("Cortana", style = MaterialTheme.typography.headlineLarge)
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
        Text("Quick Settings", style = MaterialTheme.typography.titleLarge)
        Text("Add Sleep and the device tiles from the edit menu in your notification shade.")
        for (slot in 1..2) {
            var deviceId by remember { mutableStateOf(store.tile(slot)) }
            var expanded by remember { mutableStateOf(false) }
            val devices = current?.devices.orEmpty().filter { it.shortcut }
            androidx.compose.foundation.layout.Box {
                OutlinedButton(onClick = { expanded = true }, enabled = devices.isNotEmpty()) {
                    Text("Device tile $slot · ${devices.find { it.id == deviceId }?.name ?: "Choose device"}")
                }
                androidx.compose.material3.DropdownMenu(expanded, { expanded = false }) {
                    devices.forEach { device ->
                        androidx.compose.material3.DropdownMenuItem(text = { Text(device.name) }, onClick = {
                            store.setTile(slot, device.id)
                            deviceId = device.id
                            expanded = false
                        })
                    }
                }
            }
        }
        Text("Notifications", style = MaterialTheme.typography.titleLarge)
        if (current?.androidAlerts == true) {
            if (canNotify()) Text("Live status and alerts are enabled.")
            else Button(onClick = ::requestStatus) { Text("Allow Android notifications") }
        } else Text("Enable Notifications in Core and Android alerts in Settings.")
        OutlinedButton(onClick = {
            model.forget()
            notices.cancelAll()
            notice = "Connection cleared. Existing shortcuts are inactive."
        }, enabled = !model.working) { Text("Forget connection") }
    }

    private fun canNotify(): Boolean = notices.areNotificationsEnabled() &&
        (Build.VERSION.SDK_INT < 33 || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED)

    private fun requestStatus() {
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            permission.launch(Manifest.permission.POST_NOTIFICATIONS)
        else if (canNotify()) showStatus()
        else notice = "Enable Cortana notifications in Android settings."
    }

    private fun showStatus() {
        if (model.status?.androidAlerts == true)
            startForegroundService(Intent(this, StatusService::class.java))
    }

    private fun dashboard(config: Pairing, page: String = ""): Uri? =
        if (config.base.path.endsWith("/api/")) Uri.parse(config.base.resolve("../$page").toString()) else null

    private fun displayTime(value: String): String = runCatching {
        OffsetDateTime.parse(value).atZoneSameInstant(java.time.ZoneId.systemDefault())
            .format(DateTimeFormatter.ofPattern("dd MMM HH:mm:ss z"))
    }.getOrDefault(value)

    private fun statusLine(current: CompanionStatus) = "${current.mood} · Desktop " +
        (if (current.desktopOnline) "online" else "offline") + " · Sleep " + if (current.sleep) "on" else "off"

}
