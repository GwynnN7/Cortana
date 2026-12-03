package net.cortana.companion

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

@Composable
internal fun ChatScreen(model: ChatModel) {
    val chat = model.current
    model.error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
    BackHandler(enabled = chat != null && !model.working) { model.closeChat() }
    if (chat != null) {
        var draft by rememberSaveable(chat.id) { mutableStateOf("") }
        CompanionCard {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically) {
                Text("Chat", style = MaterialTheme.typography.titleLarge)
                TextButton(onClick = model::closeChat, enabled = !model.working) { Text("Inbox") }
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

    CompanionCard {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically) {
            Text("Inbox", style = MaterialTheme.typography.titleLarge)
            Button(onClick = model::newChat, enabled = !model.working) { Text("New chat") }
        }
        if (model.inbox.isEmpty()) Text("No notifications", color = CompanionPalette.Muted)
        for (alert in model.inbox) {
            val id = alert.id ?: continue
            val version = alert.version ?: continue
            Column(verticalArrangement = Arrangement.spacedBy(3.dp)) {
                Column(
                    Modifier.fillMaxWidth().clickable(enabled = !model.working, onClickLabel = "Open chat") { model.openNotice(id, version) },
                    verticalArrangement = Arrangement.spacedBy(3.dp),
                ) {
                    Text(alert.type ?: alert.source, style = MaterialTheme.typography.titleSmall)
                    Text(alert.message)
                }
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    TextButton(onClick = { model.openNotice(id, version) }, enabled = !model.working) { Text("Open chat") }
                    TextButton(onClick = { model.dismiss(id, version) }, enabled = !model.working) { Text("Dismiss") }
                }
            }
        }
    }
    if (model.chats.isNotEmpty()) CompanionCard {
        Text("Chats", style = MaterialTheme.typography.titleLarge)
        for (thread in model.chats) {
            TextButton(onClick = { model.openChat(thread.id) }, enabled = !model.working) { Text(thread.title) }
        }
    }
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
