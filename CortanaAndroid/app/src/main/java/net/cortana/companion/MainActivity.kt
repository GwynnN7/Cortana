package net.cortana.companion

import android.Manifest
import android.app.NotificationManager
import android.app.StatusBarManager
import android.content.ActivityNotFoundException
import android.content.ComponentName
import android.graphics.drawable.Icon
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Switch
import androidx.compose.material3.Surface
import androidx.compose.material3.TextButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Icon as ComposeIcon
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.repeatOnLifecycle
import java.net.URI
import java.time.OffsetDateTime
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    private val model by viewModels<CompanionModel>()
    private val chatModel by viewModels<ChatModel>()
    private var requestedChat by mutableStateOf(false)
    private var requestedNotice by mutableStateOf<Pair<String, String>?>(null)
    private val notices by lazy { getSystemService(NotificationManager::class.java) }
    private var notice by mutableStateOf<String?>(null)
    private val store by lazy { PrivateStore(this) }
    private var dashboardOverride by mutableStateOf<String?>(null)

    private enum class Section(val title: String, val icon: Int) {
        Overview("Home", R.drawable.ic_nav_overview),
        Chat("Chat", R.drawable.ic_nav_chat),
        Controls("Controls", R.drawable.ic_control_lamp),
        Settings("Settings", R.drawable.ic_nav_settings),
    }
    private val permission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) showStatus()
        else notice = "Notifications are disabled. Status and shortcuts are still available."
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val darkSystemBar = SystemBarStyle.dark(android.graphics.Color.TRANSPARENT)
        enableEdgeToEdge(statusBarStyle = darkSystemBar, navigationBarStyle = darkSystemBar)
        if (handleShortcut(intent, savedInstanceState == null)) return
        if (savedInstanceState == null) handleChatIntent(intent)
        dashboardOverride = store.dashboard()
        setContent { CompanionTheme { Screen() } }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        if (!handleShortcut(intent, true)) handleChatIntent(intent)
    }

    private fun handleChatIntent(intent: Intent) {
        if (intent.action != StatusService.OPEN_CHAT) return
        requestedChat = true
        val id = intent.getStringExtra(StatusService.EXTRA_ID)
        val version = intent.getStringExtra(StatusService.EXTRA_VERSION)
        requestedNotice = if (id?.length == 32 && version?.length == 32) id to version else null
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

        var section by rememberSaveable { mutableStateOf(Section.Overview) }
        LaunchedEffect(pairing, requestedChat, requestedNotice, chatModel.working) {
            chatModel.connect(pairing)
            if (pairing != null && requestedChat && !chatModel.working) {
                section = Section.Chat
                requestedNotice?.let { (id, version) -> chatModel.openNotice(id, version) }
                requestedNotice = null
                requestedChat = false
            }
        }
        LaunchedEffect(pairing, section) {
            if (pairing == null) return@LaunchedEffect
            if (section == Section.Settings) chatModel.loadRoutes()
            if (section == Section.Chat) lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    while (isActive) {
                        chatModel.refresh()
                        delay(10000)
                    }
                }
                launch { InboxUpdates.changedInService.collect { chatModel.refresh() } }
            }
        }

        Scaffold(
            topBar = { Header() },
            bottomBar = {
                if (pairing != null) NavigationBar {
                    for (tab in Section.entries) NavigationBarItem(
                        selected = section == tab,
                        onClick = { section = tab },
                        icon = { ComposeIcon(painterResource(tab.icon), null) },
                        label = { Text(tab.title) },
                    )
                }
            },
        ) { padding ->
            val overviewScroll = rememberScrollState()
            val chatScroll = rememberScrollState()
            LaunchedEffect(chatModel.current?.id, chatModel.current?.turns?.size) {
                androidx.compose.runtime.withFrameNanos { }
                if (chatModel.current != null) chatScroll.scrollTo(chatScroll.maxValue)
                else chatScroll.scrollTo(0)
            }
            val controlsScroll = rememberScrollState()
            val settingsScroll = rememberScrollState()
            val scroll = when (section) {
                Section.Overview -> overviewScroll
                Section.Chat -> chatScroll
                Section.Controls -> controlsScroll
                Section.Settings -> settingsScroll
            }
            Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.TopCenter) {
                Column(
                    Modifier.widthIn(max = 620.dp).fillMaxSize().verticalScroll(scroll).padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(16.dp),
                ) {
                    notice?.let { message ->
                        CompanionCard {
                            Text(message)
                            TextButton(onClick = { notice = null }) { Text("Dismiss") }
                        }
                    }
                    model.error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
                    if (pairing == null) Setup()
                    else when (section) {
                        Section.Overview -> Overview(pairing)
                        Section.Chat -> ChatScreen(chatModel)
                        Section.Controls -> TileSettings()
                        Section.Settings -> Settings(pairing, onForget = { section = Section.Overview })
                    }
                }
            }
        }
    }

    @Composable
    private fun Header() {
        Surface(color = CompanionPalette.Panel) {
            Column(Modifier.fillMaxWidth().statusBarsPadding()) {
                Row(
                    modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 10.dp),
                    horizontalArrangement = Arrangement.spacedBy(12.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Image(
                        painterResource(R.drawable.cortana_portrait), null,
                        Modifier.size(36.dp).clip(RoundedCornerShape(8.dp)),
                    )
                    Text("Cortana", style = MaterialTheme.typography.titleLarge)
                }
                HorizontalDivider(color = CompanionPalette.Border)
            }
        }
    }

    @Composable
    private fun Setup() {
        var address by rememberSaveable { mutableStateOf("") }
        var key by remember { mutableStateOf("") }
        CompanionCard {
            Text("Connect to your home", style = MaterialTheme.typography.headlineSmall)
            Text("Use the private Kernel API address and key.", color = CompanionPalette.Muted)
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
            Button(
                onClick = { model.pair(address, key) }, modifier = Modifier.fillMaxWidth(),
                enabled = address.isNotBlank() && key.isNotBlank() && !model.working,
            ) { Text(if (model.working) "Connecting…" else "Connect") }
        }
    }

    @Composable
    private fun Overview(pairing: Pairing) {
        CompanionCard {
            Row(
                Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Text("Live status", style = MaterialTheme.typography.titleLarge)
                TextButton(onClick = model::refresh, enabled = !model.working) { Text("Refresh") }
            }
            val current = model.status
            if (current == null) Text("Waiting for Kernel status…", color = CompanionPalette.Muted)
            else {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    StatusTile("Kernel", if (model.error == null) "Online" else "Stale", Modifier.weight(1f))
                    StatusTile("Activity", current.activity, Modifier.weight(1f))
                    StatusTile(
                        "Sleep",
                        if (!current.sleepAvailable) "Unavailable" else if (current.sleep) "On" else "Off",
                        Modifier.weight(1f),
                    )
                }
                Text(
                    "Updated ${displayTime(current.timestamp)}",
                    color = CompanionPalette.Muted, style = MaterialTheme.typography.bodySmall,
                )
            }
        }
        val current = model.status
        if (current != null) CompanionCard {
            Text("Devices", style = MaterialTheme.typography.titleLarge)
            if (current.devices.isEmpty()) Text("No devices", color = CompanionPalette.Muted)
            for (device in current.devices) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically) {
                    Text(device.name, Modifier.weight(1f))
                    if (device.shortcut && device.state in listOf("On", "Off")) {
                        Switch(checked = device.state == "On", enabled = !model.working,
                            onCheckedChange = { model.toggle(device.id) })
                    } else Text(device.state, color = CompanionPalette.Muted)
                }
            }
            if (current.sleepAvailable) {
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically) {
                    Text("Sleep")
                    Switch(checked = current.sleep, enabled = !model.working, onCheckedChange = { model.toggle(null) })
                }
            }
        }
        dashboardUrl(pairing.base, dashboardOverride)?.let { target ->
            TextButton(onClick = { openDashboard(target) }) { Text("Open web dashboard") }
        }
    }

    @Composable
    private fun StatusTile(label: String, value: String, modifier: Modifier) {
        Surface(modifier, shape = MaterialTheme.shapes.small, color = CompanionPalette.Raised) {
            Column(Modifier.padding(10.dp)) {
                Text(label, color = CompanionPalette.Muted, style = MaterialTheme.typography.labelMedium)
                Text(value, style = MaterialTheme.typography.titleSmall)
            }
        }
    }

    @Composable
    private fun TileSettings() {
        CompanionCard {
            Text("Quick Settings", style = MaterialTheme.typography.titleLarge)
            Text("Add toggles to your notification shade.", color = CompanionPalette.Muted)
            if (Build.VERSION.SDK_INT < 33) Text("Add tiles from the Quick Settings edit menu.")
            else Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedButton(onClick = { addTile(LampTile::class.java, "Lamp", ControlTarget.Lamp.icon) }) {
                    Text("Add Lamp")
                }
                OutlinedButton(onClick = { addTile(SleepTile::class.java, "Sleep", ControlTarget.Sleep.icon) }) {
                    Text("Add Sleep")
                }
            }
        }
        CompanionCard {
            Text("Device tiles", style = MaterialTheme.typography.titleLarge)
            val slots = listOf(DeviceTile::class.java, SecondDeviceTile::class.java, ThirdDeviceTile::class.java, FourthDeviceTile::class.java)
            val devices = model.status?.devices.orEmpty().filter { it.shortcut }
            for ((index, service) in slots.withIndex()) DeviceTileSettings(index + 1, service, devices)
        }
        CompanionCard {
            Text("Widgets", style = MaterialTheme.typography.titleLarge)
            Text("Choose Cortana toggle in the Android widget picker to add a device or Sleep.", color = CompanionPalette.Muted)
        }
    }

    @Composable
    private fun Settings(pairing: Pairing, onForget: () -> Unit) {
        NotificationRouting(chatModel, model::refresh)
        var editLink by rememberSaveable { mutableStateOf(false) }
        var confirmForget by rememberSaveable { mutableStateOf(false) }
        var alertPlacement by remember { mutableStateOf(store.alertPlacement()) }
        CompanionCard {
            Text("Android status", style = MaterialTheme.typography.titleLarge)
            when (model.status?.androidAlerts) {
                true -> if (canNotify()) Text("Live status and alerts are enabled.", color = CompanionPalette.Muted)
                    else OutlinedButton(onClick = ::requestStatus) { Text("Allow notifications") }
                false -> Text("Android delivery is off. Enable Android here and Notifications in Core.", color = CompanionPalette.Muted)
                null -> Text("Waiting for Kernel status…", color = CompanionPalette.Muted)
            }
            HorizontalDivider(color = CompanionPalette.Border)
            Text("Quiet update position", style = MaterialTheme.typography.titleMedium)
            Row(Modifier.fillMaxWidth().selectableGroup()) {
                for (choice in AlertPlacement.entries) {
                    val selected = choice == alertPlacement
                    Row(
                        modifier = Modifier.weight(1f).heightIn(min = 48.dp)
                            .selectable(selected, role = Role.RadioButton) {
                                store.setAlertPlacement(choice)
                                alertPlacement = choice
                            },
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        RadioButton(selected = selected, onClick = null)
                        Text(choice.label)
                    }
                }
            }
        }
        CompanionCard {
            Text("Connection", style = MaterialTheme.typography.titleLarge)
            Text(pairing.base.toString(), color = CompanionPalette.Muted, maxLines = 2, overflow = TextOverflow.Ellipsis)
            OutlinedButton(onClick = { editLink = true }) { Text("Edit dashboard URL") }
            TextButton(onClick = { confirmForget = true }, enabled = !model.working) {
                Text("Forget connection", color = MaterialTheme.colorScheme.error)
            }
        }
        if (editLink) DashboardUrlDialog(pairing, onClose = { editLink = false })
        if (confirmForget) AlertDialog(
            onDismissRequest = { confirmForget = false },
            title = { Text("Forget this connection?") },
            text = { Text("Pair again to use notifications, tiles, and widgets.") },
            confirmButton = {
                TextButton(onClick = {
                    model.forget()
                    if (model.pairing == null) {
                        dashboardOverride = null
                        notices.cancelAll()
                        onForget()
                    }
                    confirmForget = false
                }, enabled = !model.working) { Text("Forget") }
            },
            dismissButton = { TextButton(onClick = { confirmForget = false }) { Text("Cancel") } },
        )
    }

    @Composable
    private fun DashboardUrlDialog(pairing: Pairing, onClose: () -> Unit) {
        var address by rememberSaveable { mutableStateOf(dashboardOverride.orEmpty()) }
        var invalid by rememberSaveable { mutableStateOf(false) }
        AlertDialog(
            onDismissRequest = onClose,
            title = { Text("Dashboard URL") },
            text = {
                OutlinedTextField(
                    address, {
                        address = it
                        invalid = false
                    }, Modifier.fillMaxWidth(), singleLine = true,
                    label = { Text("Web dashboard") },
                    placeholder = { Text(dashboardUrl(pairing.base, null)?.toString() ?: "https://your-dashboard/") },
                    supportingText = { Text(if (invalid) "Enter a valid HTTP or HTTPS URL." else "Leave blank to use the paired address when available.") },
                    isError = invalid,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
                )
            },
            confirmButton = {
                TextButton(onClick = {
                    val value = address.trim().ifEmpty { null }
                    if (runCatching { dashboardUrl(pairing.base, value) }.isFailure) invalid = true
                    else {
                        store.setDashboard(value)
                        dashboardOverride = value
                        onClose()
                    }
                }) { Text("Save") }
            },
            dismissButton = { TextButton(onClick = onClose) { Text("Cancel") } },
        )
    }

    private fun openDashboard(target: URI) {
        try {
            startActivity(DashboardTab.intent(target))
        } catch (_: ActivityNotFoundException) {
            notice = "Install a browser to open the dashboard."
        }
    }

    @Composable
    private fun DeviceTileSettings(slot: Int, service: Class<out ControlTile>, devices: List<CompanionDevice>) {
        var deviceId by remember { mutableStateOf(store.tile(slot)) }
        var icon by remember { mutableStateOf(store.tileIcon(slot)) }
        var choosingDevice by remember { mutableStateOf(false) }
        var choosingIcon by remember { mutableStateOf(false) }
        val device = devices.find { it.id == deviceId }

        Box {
            OutlinedButton(onClick = { choosingDevice = true }, enabled = devices.isNotEmpty()) {
                Text("$slot · ${device?.name ?: "Choose device"}")
            }
            DropdownMenu(expanded = choosingDevice, onDismissRequest = { choosingDevice = false }) {
                devices.forEach { choice ->
                    DropdownMenuItem(text = { Text(choice.name) }, onClick = {
                        store.setTile(slot, choice.id)
                        deviceId = choice.id
                        choosingDevice = false
                    })
                }
            }
        }
        if (device != null) Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Box {
                OutlinedButton(onClick = { choosingIcon = true }) {
                    ComposeIcon(painterResource(icon.drawable), null, Modifier.padding(end = 8.dp))
                    Text("Icon · ${icon.label}")
                }
                DropdownMenu(expanded = choosingIcon, onDismissRequest = { choosingIcon = false }) {
                    TileIcon.entries.forEach { choice ->
                        DropdownMenuItem(
                            text = { Text(choice.label) },
                            leadingIcon = { ComposeIcon(painterResource(choice.drawable), null) },
                            onClick = {
                                store.setTileIcon(slot, choice)
                                icon = choice
                                choosingIcon = false
                            },
                        )
                    }
                }
            }
            if (Build.VERSION.SDK_INT >= 33)
                OutlinedButton(onClick = { addTile(service, device.name, icon.drawable) }) { Text("Add tile") }
        }
    }

    private fun addTile(service: Class<out ControlTile>, label: String, icon: Int) {
        if (Build.VERSION.SDK_INT < 33) return
        getSystemService(StatusBarManager::class.java).requestAddTileService(
            ComponentName(this, service), label, Icon.createWithResource(this, icon), mainExecutor,
        ) { result ->
            notice = when (result) {
                StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ADDED -> "$label added to Quick Settings."
                StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ALREADY_ADDED -> "$label is already in Quick Settings."
                StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_NOT_ADDED -> null
                else -> "Add $label from the Quick Settings edit menu."
            }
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

    private fun showStatus() {
        if (model.status?.androidAlerts == true)
            startForegroundService(Intent(this, StatusService::class.java))
    }

    private fun displayTime(value: String): String = runCatching {
        OffsetDateTime.parse(value).atZoneSameInstant(java.time.ZoneId.systemDefault())
            .format(DateTimeFormatter.ofPattern("dd MMM HH:mm:ss z"))
    }.getOrDefault(value)
}
