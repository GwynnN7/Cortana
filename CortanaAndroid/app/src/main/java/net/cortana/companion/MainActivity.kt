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
import androidx.compose.foundation.layout.consumeWindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.imePadding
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
import androidx.compose.material3.Surface
import androidx.compose.material3.TextButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Icon as ComposeIcon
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
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {
    private val model by viewModels<CompanionModel>()
    private val chatModel by viewModels<ChatModel>()
    private var inboxIntent by mutableStateOf<Intent?>(null)
    private val notices by lazy { getSystemService(NotificationManager::class.java) }
    private var notice by mutableStateOf<String?>(null)
    private val store by lazy { PrivateStore(this) }
    private var dashboardOverride by mutableStateOf<String?>(null)

    private enum class Section(val title: String, val icon: Int) {
        Home("Home", R.drawable.ic_nav_chat),
        Dashboard("Dashboard", R.drawable.ic_nav_overview),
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
        if (savedInstanceState == null) handleInboxIntent(intent)
        dashboardOverride = store.dashboard()
        setContent { CompanionTheme { Screen() } }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        if (!handleShortcut(intent, true)) handleInboxIntent(intent)
    }

    override fun onResume() {
        super.onResume()
        if (model.pairing != null) StatusService.sync(this, nudge = true)
    }

    private fun handleInboxIntent(intent: Intent) {
        if (intent.action == StatusService.OPEN_INBOX) inboxIntent = intent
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
        var section by rememberSaveable { mutableStateOf(Section.Home) }
        var inboxLevel by rememberSaveable { mutableStateOf<InboxLevel?>(null) }
        val homeScroll = rememberScrollState()

        LaunchedEffect(pairing, section) {
            if (pairing == null) return@LaunchedEffect
            lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    while (isActive) {
                        model.refresh()
                        delay(when {
                            section == Section.Settings -> 30_000L
                            model.status == null -> 15_000L
                            else -> 60_000L
                        })
                    }
                }
            }
        }

        LaunchedEffect(pairing, model.status?.androidAlerts) {
            lifecycle.repeatOnLifecycle(Lifecycle.State.RESUMED) {
                val alerts = model.status?.androidAlerts
                if (alerts != null) store.setStatusAlertsEnabled(alerts)
                if (pairing == null || alerts != null) StatusService.sync(this@MainActivity)
            }
        }

        LaunchedEffect(pairing, inboxIntent) {
            chatModel.connect(pairing)
            val request = inboxIntent
            if (pairing != null && request != null) {
                section = Section.Home
                inboxLevel = request.getStringExtra(StatusService.EXTRA_LEVEL)?.let(InboxLevel::read)
                chatModel.showInbox()
                homeScroll.scrollTo(0)
                inboxIntent = null
            }
        }
        LaunchedEffect(pairing, section) {
            if (pairing == null) return@LaunchedEffect
            if (section == Section.Settings) chatModel.loadRoutes()
            if (section == Section.Home) lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    while (isActive) {
                        chatModel.refresh()
                        delay(if (InboxUpdates.streaming.value && chatModel.current == null) 60_000L else 15_000L)
                    }
                }
                launch { InboxUpdates.changedInService.collect { chatModel.refresh() } }
            }
        }

        Scaffold(
            topBar = { Header() },
            bottomBar = {
                // An open chat takes the whole screen, so the composer can sit at the bottom
                if (pairing != null && !(section == Section.Home && chatModel.current != null)) Surface(color = CompanionPalette.Panel) {
                    Column(horizontalAlignment = Alignment.CenterHorizontally) {
                        if (section == Section.Home && chatModel.current == null) {
                            Button(
                                onClick = chatModel::newChat,
                                enabled = !chatModel.working,
                                modifier = Modifier.widthIn(max = 620.dp).fillMaxWidth()
                                    .padding(horizontal = 16.dp, vertical = 6.dp),
                            ) { Text("New chat") }
                        }
                        NavigationBar {
                            for (tab in Section.entries) NavigationBarItem(
                                selected = section == tab,
                                onClick = {
                                    if (tab == Section.Dashboard) {
                                        val target = dashboardUrl(pairing.base, dashboardOverride)
                                        if (target != null) openDashboard(target)
                                        else notice = "Set the dashboard URL in Settings."
                                    } else if (tab == Section.Home && section == Section.Home) {
                                        chatModel.closeChat()
                                    } else section = tab
                                },
                                icon = { ComposeIcon(painterResource(tab.icon), null) },
                                label = { Text(tab.title) },
                            )
                        }
                    }
                }
            },
        ) { padding ->
            val chat = chatModel.current
            if (pairing != null && section == Section.Home && chat != null) {
                Box(
                    Modifier.fillMaxSize().padding(padding).consumeWindowInsets(padding).imePadding(),
                    contentAlignment = Alignment.TopCenter,
                ) {
                    Box(Modifier.widthIn(max = 620.dp).fillMaxSize()) { ChatConversation(chatModel, chat) }
                }
                return@Scaffold
            }
            val settingsScroll = rememberScrollState()
            val scroll = if (section == Section.Settings) settingsScroll else homeScroll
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
                    else if (section == Section.Settings) Settings(pairing, onForget = { section = Section.Home })
                    else ChatScreen(chatModel, inboxLevel) { inboxLevel = it }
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
    private fun Settings(pairing: Pairing, onForget: () -> Unit) {
        TileSettings(store, model.status, ::addTile)
        NotificationActionSettings(store, model.status)
        PhoneChargerSection(store, model.status) { settings ->
            store.setPhoneCharger(settings)
            StatusService.sync(this)
        }
        NotificationRouting(chatModel, model::refresh)
        var editLink by rememberSaveable { mutableStateOf(false) }
        var confirmForget by rememberSaveable { mutableStateOf(false) }
        var alertPlacement by remember { mutableStateOf(store.alertPlacement()) }
        CompanionCard {
            Text("Android status", style = MaterialTheme.typography.titleLarge)
            when (model.status?.androidAlerts) {
                true -> if (canNotify()) Text("Live status and messages are enabled.", color = CompanionPalette.Muted)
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
            text = { Text("Pair again to use notifications, tiles, widgets, and phone charger automation.") },
            confirmButton = {
                TextButton(onClick = {
                    model.forget()
                    if (model.pairing == null) {
                        StatusService.sync(this)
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
        val installed = DashboardTab.installedWebApp(this, target)
        if (installed != null) {
            try {
                startActivity(installed)
                return
            } catch (_: ActivityNotFoundException) {
                // The installed app may have been removed since resolving the URL.
            } catch (_: SecurityException) {
                // Android can restrict launching an installed app.
            }
        }
        try {
            startActivity(DashboardTab.intent(target))
        } catch (_: ActivityNotFoundException) {
            notice = "Install a browser to open the dashboard."
        }
    }

    private fun addTile(slot: TileSlot, target: ControlTarget) {
        val label = target.label
        if (Build.VERSION.SDK_INT < 33) return
        getSystemService(StatusBarManager::class.java).requestAddTileService(
            ComponentName(this, slot.service), label, Icon.createWithResource(this, target.icon), mainExecutor,
        ) { result ->
            notice = when (result) {
                StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ADDED -> "$label added to Quick Settings."
                StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ALREADY_ADDED -> "$label is already in Quick Settings."
                StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_NOT_ADDED -> null
                else -> "Add $label from the Quick Settings edit menu."
            }
        }
    }

    private fun canNotify(): Boolean = StatusService.canNotify(this)

    private fun requestStatus() {
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
            permission.launch(Manifest.permission.POST_NOTIFICATIONS)
        else if (canNotify()) showStatus()
        else notice = "Enable Cortana notifications in Android settings."
    }

    private fun showStatus() {
        if (model.status?.androidAlerts == true) {
            store.setStatusAlertsEnabled(true)
            StatusService.sync(this)
        }
    }

}
