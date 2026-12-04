package net.cortana.companion

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.PrimaryTabRow
import androidx.compose.material3.Tab
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter

@Composable
internal fun ChatScreen(model: ChatModel, inboxLevel: InboxLevel?, selectInboxLevel: (InboxLevel) -> Unit) {
    val chat = model.current
    model.error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
    BackHandler(enabled = chat != null && !model.working) { model.closeChat() }
    if (chat != null) {
        var draft by rememberSaveable(chat.id) { mutableStateOf("") }
        CompanionCard {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically) {
                Text("Chat", style = MaterialTheme.typography.titleLarge)
                TextButton(onClick = model::closeChat, enabled = !model.working) { Text("Home") }
            }
            if (chat.turns.isEmpty()) Text("New chat", color = CompanionPalette.Muted)
            for (turn in chat.turns) {
                Column(verticalArrangement = Arrangement.spacedBy(3.dp)) {
                    Text(
                        when {
                            turn.fromNotification -> "Notification"
                            turn.mine -> "You"
                            else -> "Cortana"
                        },
                        color = CompanionPalette.Muted, style = MaterialTheme.typography.labelMedium,
                    )
                    Text(turn.text)
                }
            }
            if (model.working) Text("Waiting for Cortana…", color = CompanionPalette.Muted)
            OutlinedTextField(
                value = draft, onValueChange = { draft = it }, modifier = Modifier.fillMaxWidth(),
                label = { Text("Message") }, maxLines = 6, enabled = !model.working,
            )
            Button(onClick = { model.send(draft) { draft = "" } },
                enabled = draft.isNotBlank() && !model.working) { Text("Send") }
        }
        return
    }

    Inbox(model, inboxLevel, selectInboxLevel)
    ChatHistory(model)
}

@Composable
private fun Inbox(model: ChatModel, selected: InboxLevel?, select: (InboxLevel) -> Unit) {
    val groups = model.inbox.groupBy { it.priority }
    val active = selected ?: InboxLevel.entries.firstOrNull { !groups[it].isNullOrEmpty() } ?: InboxLevel.Messages

    CompanionCard {
        Text("Inbox", style = MaterialTheme.typography.titleLarge)
        if (model.openingNotice) Text("Opening chat…", color = CompanionPalette.Muted)
        PrimaryTabRow(selectedTabIndex = active.ordinal, containerColor = Color.Transparent) {
            for (level in InboxLevel.entries) {
                val count = groups[level]?.size ?: 0
                Tab(
                    selected = active == level,
                    onClick = { select(level) },
                    text = {
                        Column(horizontalAlignment = Alignment.CenterHorizontally) {
                            Text(level.label, maxLines = 1)
                            Text(count.toString(), color = inboxColor(level), style = MaterialTheme.typography.labelSmall)
                        }
                    },
                )
            }
        }
        val entries = groups[active].orEmpty()
        if (entries.isEmpty()) Text("No ${active.label.lowercase()} yet", color = CompanionPalette.Muted)
        for (alert in entries) {
            val id = alert.id ?: continue
            val version = alert.version ?: continue
            Surface(shape = MaterialTheme.shapes.medium, color = CompanionPalette.Raised) {
                Row(Modifier.fillMaxWidth().padding(4.dp), verticalAlignment = Alignment.CenterVertically) {
                    Row(
                        Modifier.weight(1f)
                            .clickable(enabled = !model.working, onClickLabel = "Open as chat") { model.openNotice(id, version) }
                            .padding(10.dp),
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                        verticalAlignment = Alignment.Top,
                    ) {
                        Icon(
                            painterResource(if (active == InboxLevel.Info) R.drawable.ic_cortana else R.drawable.ic_control_bolt),
                            null, Modifier.size(20.dp), tint = inboxColor(active),
                        )
                        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            Text(alert.message, style = MaterialTheme.typography.bodyMedium)
                            readableDate(alert.timestamp)?.let {
                                Text(it, color = CompanionPalette.Muted, style = MaterialTheme.typography.labelSmall)
                            }
                        }
                    }
                    TextButton(onClick = { model.dismiss(id, version) }, enabled = !model.working) { Text("Dismiss") }
                }
            }
        }
    }
}

@Composable
private fun inboxColor(level: InboxLevel): Color = when (level) {
    InboxLevel.Messages -> MaterialTheme.colorScheme.error
    InboxLevel.Warning -> Color(0xFFFFC078)
    InboxLevel.Info -> MaterialTheme.colorScheme.primary
}

@Composable
private fun ChatHistory(model: ChatModel) {
    var deleting by remember { mutableStateOf<ChatSummary?>(null) }

    CompanionCard {
        Text("Chat history", style = MaterialTheme.typography.titleLarge)
        if (model.chats.isEmpty()) Text("No saved chats", color = CompanionPalette.Muted)
        for (thread in model.chats) {
            Surface(shape = MaterialTheme.shapes.medium, color = CompanionPalette.Raised) {
                Row(Modifier.fillMaxWidth().padding(4.dp), verticalAlignment = Alignment.CenterVertically) {
                    Row(
                        Modifier.weight(1f)
                            .clickable(enabled = !model.working, onClickLabel = "Open chat") { model.openChat(thread.id) }
                            .padding(10.dp),
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Icon(painterResource(R.drawable.ic_nav_chat), null, Modifier.size(22.dp), tint = MaterialTheme.colorScheme.primary)
                        Column(verticalArrangement = Arrangement.spacedBy(3.dp)) {
                            Text(thread.title, style = MaterialTheme.typography.titleSmall, maxLines = 2, overflow = TextOverflow.Ellipsis)
                            readableDate(thread.updatedAt)?.let {
                                Text(it, color = CompanionPalette.Muted, style = MaterialTheme.typography.labelSmall)
                            }
                        }
                    }
                    TextButton(onClick = { deleting = thread }, enabled = !model.working) { Text("Delete") }
                }
            }
        }
    }
    deleting?.let { thread ->
        AlertDialog(
            onDismissRequest = { deleting = null },
            title = { Text("Delete this chat?") },
            text = { Text(thread.title) },
            confirmButton = {
                TextButton(onClick = {
                    deleting = null
                    model.deleteChat(thread.id)
                }, enabled = !model.working) {
                    Text("Delete", color = MaterialTheme.colorScheme.error)
                }
            },
            dismissButton = { TextButton(onClick = { deleting = null }) { Text("Cancel") } },
        )
    }
}

private fun readableDate(value: String?): String? = value?.let {
    runCatching {
        OffsetDateTime.parse(it).atZoneSameInstant(ZoneId.systemDefault())
            .format(DateTimeFormatter.ofPattern("d MMM · HH:mm"))
    }.getOrNull()
}

@Composable
internal fun NotificationRouting(model: ChatModel, onChanged: () -> Unit) {
    var showSources by rememberSaveable { mutableStateOf(false) }
    CompanionCard {
        Text("Notifications", style = MaterialTheme.typography.titleLarge)
        for ((key, label) in listOf(
            "NotifyAndroid" to "Android", "NotifyWeb" to "Browser", "NotifyTelegram" to "Telegram",
            "NotifyDiscord" to "Discord",
        )) {
            RoutingSwitch(key, label, model, onChanged)
        }
        TextButton(onClick = { showSources = !showSources }) { Text(if (showSources) "Hide sources" else "Sources") }
        if (showSources) {
            for (key in model.routes.keys.filter { it.startsWith("NotifyFrom") }.sorted()) {
                val label = when (val source = key.removePrefix("NotifyFrom")) {
                    "Ai" -> "AI"
                    "Jobs" -> "Job updates"
                    else -> source
                }
                RoutingSwitch(key, label, model, onChanged)
            }
        }
        model.error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
    }
}

@Composable
private fun RoutingSwitch(key: String, label: String, model: ChatModel, onChanged: () -> Unit) {
    val enabled = model.routes[key] ?: return
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically) {
        Text(label)
        Switch(checked = enabled, enabled = !model.working, onCheckedChange = { model.setRoute(key, it, onChanged) })
    }
}
