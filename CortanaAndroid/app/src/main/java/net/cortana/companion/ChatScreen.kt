package net.cortana.companion

import androidx.activity.compose.BackHandler
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.HorizontalDivider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.draw.alpha
import androidx.compose.runtime.withFrameNanos
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.text.KeyboardOptions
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
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter

@Composable
internal fun ChatScreen(model: ChatModel, inboxLevel: InboxLevel?, selectInboxLevel: (InboxLevel) -> Unit) {
    model.error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
    Inbox(model, inboxLevel, selectInboxLevel)
    ChatHistory(model)
}

/// One open chat: bubbles that scroll, a composer pinned to the bottom, like the web chat
@Composable
internal fun ChatConversation(model: ChatModel, chat: NativeChat) {
    BackHandler(enabled = !model.working) { model.closeChat() }
    var draft by rememberSaveable(chat.id) { mutableStateOf("") }
    val scroll = rememberScrollState()
    LaunchedEffect(chat.id, chat.turns.size, model.working) {
        withFrameNanos { }
        scroll.animateScrollTo(scroll.maxValue)
    }
    LaunchedEffect(scroll.maxValue) {
        if (scroll.maxValue - scroll.value < 250) {
            scroll.scrollTo(scroll.maxValue)
        }
    }

    Column(Modifier.fillMaxSize()) {
        Row(
            Modifier.fillMaxWidth().padding(start = 16.dp, end = 8.dp),
            horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically,
        ) {
            Text("Chat", style = MaterialTheme.typography.titleLarge)
            TextButton(onClick = model::closeChat, enabled = !model.working) { Text("Home") }
        }
        HorizontalDivider(color = CompanionPalette.Border)
        Column(
            Modifier.weight(1f).fillMaxWidth().verticalScroll(scroll).padding(horizontal = 16.dp, vertical = 12.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            if (chat.turns.isEmpty() && !model.working) {
                Box(Modifier.fillMaxWidth().padding(top = 48.dp), contentAlignment = Alignment.Center) {
                    Text("What do you want to talk about?", color = CompanionPalette.Muted)
                }
            }
            for (turn in chat.turns) Bubble(turn)
            if (model.working) {
                if (model.streamingReply.isNotEmpty()) Bubble(NativeTurn(false, model.streamingReply, false))
                else TypingBubble()
            }
        }
        model.error?.let { message ->
            Surface(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 6.dp),
                shape = MaterialTheme.shapes.small,
                color = MaterialTheme.colorScheme.error.copy(alpha = 0.12f),
                border = BorderStroke(1.dp, MaterialTheme.colorScheme.error.copy(alpha = 0.4f)),
            ) {
                Row(
                    Modifier.fillMaxWidth().padding(start = 12.dp, top = 2.dp, bottom = 2.dp, end = 4.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        message,
                        color = MaterialTheme.colorScheme.error,
                        modifier = Modifier.weight(1f),
                        style = MaterialTheme.typography.bodySmall,
                    )
                    TextButton(onClick = model::clearError) { Text("Dismiss") }
                }
            }
        }
        HorizontalDivider(color = CompanionPalette.Border)
        Surface(color = CompanionPalette.Panel) {
            Row(
                Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 8.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.Bottom,
            ) {
                OutlinedTextField(
                    value = draft,
                    onValueChange = { draft = it },
                    modifier = Modifier.weight(1f),
                    placeholder = { Text("Message") },
                    maxLines = 5,
                    shape = RoundedCornerShape(24.dp),
                    keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Sentences),
                )
                Button(
                    onClick = {
                        val message = draft.trim()
                        if (message.isNotEmpty() && !model.working) {
                            draft = ""
                            model.send(message) { restored -> if (draft.isEmpty()) draft = restored }
                        }
                    },
                    enabled = draft.isNotBlank() && !model.working,
                    modifier = Modifier.height(56.dp),
                ) { Text("Send") }
            }
        }
    }
}

@Composable
private fun Bubble(turn: NativeTurn) {
    val mine = turn.mine
    Column(
        Modifier.fillMaxWidth(), horizontalAlignment = if (mine) Alignment.End else Alignment.Start,
        verticalArrangement = Arrangement.spacedBy(2.dp),
    ) {
        if (turn.fromNotification) {
            Text("Notification", color = CompanionPalette.Muted, style = MaterialTheme.typography.labelSmall)
        }
        BoxWithConstraints(Modifier.fillMaxWidth(), contentAlignment = if (mine) Alignment.CenterEnd else Alignment.CenterStart) {
            Surface(
                modifier = Modifier.widthIn(max = maxWidth * 0.88f),
                shape = bubbleShape(mine),
                color = if (mine) CompanionPalette.Accent.copy(alpha = 0.16f) else CompanionPalette.Raised,
                border = BorderStroke(1.dp, if (mine) CompanionPalette.Accent.copy(alpha = 0.3f) else CompanionPalette.Border),
            ) {
                Text(turn.text, Modifier.padding(horizontal = 12.dp, vertical = 8.dp))
            }
        }
    }
}

@Composable
private fun TypingBubble() {
    val transition = rememberInfiniteTransition(label = "typing")
    Surface(
        shape = bubbleShape(false), color = CompanionPalette.Raised,
        border = BorderStroke(1.dp, CompanionPalette.Border),
    ) {
        Row(Modifier.padding(horizontal = 14.dp, vertical = 14.dp), horizontalArrangement = Arrangement.spacedBy(5.dp)) {
            for (index in 0 until 3) {
                val alpha by transition.animateFloat(
                    initialValue = 0.25f, targetValue = 1f, label = "dot$index",
                    animationSpec = infiniteRepeatable(tween(500, delayMillis = index * 160), RepeatMode.Reverse),
                )
                Box(Modifier.size(7.dp).alpha(alpha).background(CompanionPalette.Muted, CircleShape))
            }
        }
    }
}

private fun bubbleShape(mine: Boolean) = RoundedCornerShape(
    topStart = 16.dp, topEnd = 16.dp, bottomStart = if (mine) 16.dp else 4.dp, bottomEnd = if (mine) 4.dp else 16.dp,
)

@Composable
private fun Inbox(model: ChatModel, selected: InboxLevel?, select: (InboxLevel) -> Unit) {
    val groups = model.inbox.groupBy { it.priority }
    val active = selected ?: InboxLevel.entries.firstOrNull { !groups[it].isNullOrEmpty() } ?: InboxLevel.Critical
    val hasUnread = model.inbox.any { it.unread }

    CompanionCard {
        Row(
            Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text("Inbox", style = MaterialTheme.typography.titleLarge)
            Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                if (hasUnread) {
                    TextButton(onClick = model::markAllRead, enabled = !model.working) { Text("Mark read") }
                }
                if (model.inbox.isNotEmpty()) {
                    TextButton(onClick = model::clearInbox, enabled = !model.working) { Text("Clear") }
                }
            }
        }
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
            val tint = alertTint(alert)
            val sourceLabel = when (alert.source) {
                "Sensors" -> "Hardware"
                "Ai" -> "AI"
                "Jobs" -> "Job"
                else -> alert.source
            }
            val meta = listOfNotNull(
                sourceLabel,
                if (alert.resolved) "Resolved" else null,
                readableDate(alert.timestamp),
            ).joinToString(" · ")
            Surface(
                shape = MaterialTheme.shapes.medium,
                color = CompanionPalette.Raised,
                modifier = if (alert.resolved) Modifier.alpha(0.65f) else Modifier,
            ) {
                Row(Modifier.fillMaxWidth().padding(4.dp), verticalAlignment = Alignment.CenterVertically) {
                    Row(
                        Modifier.weight(1f)
                            .clickable(enabled = !model.working, onClickLabel = "Open as chat") { model.openNotice(id, version) }
                            .padding(10.dp),
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                        verticalAlignment = Alignment.Top,
                    ) {
                        Icon(
                            painterResource(if (alert.effectiveCategory == "Message" || active == InboxLevel.Info) R.drawable.ic_cortana else R.drawable.ic_control_bolt),
                            null, Modifier.size(20.dp), tint = tint,
                        )
                        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            Text(alert.message, style = MaterialTheme.typography.bodyMedium)
                            alert.reason?.takeIf(String::isNotBlank)?.let {
                                Text(it, color = CompanionPalette.Muted, style = MaterialTheme.typography.bodySmall)
                            }
                            if (meta.isNotEmpty()) {
                                Text(meta, color = CompanionPalette.Muted, style = MaterialTheme.typography.labelSmall)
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
    InboxLevel.Critical -> MaterialTheme.colorScheme.error
    InboxLevel.Warning -> Color(0xFFFFC078)
    InboxLevel.Info -> MaterialTheme.colorScheme.primary
}

@Composable
private fun alertTint(alert: Alert): Color = when {
    alert.priority == InboxLevel.Critical && alert.effectiveCategory in listOf("Alert", "System") -> MaterialTheme.colorScheme.error
    alert.effectiveCategory == "Job" -> Color(0xFFB4A9FF)
    alert.effectiveCategory == "Message" -> CompanionPalette.Accent
    alert.priority == InboxLevel.Warning -> Color(0xFFFFC078)
    alert.priority == InboxLevel.Critical -> MaterialTheme.colorScheme.error
    else -> MaterialTheme.colorScheme.primary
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
    CompanionCard {
        Text("Notification channels", style = MaterialTheme.typography.titleLarge)
        for (route in model.routes) {
            Row(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Column(Modifier.weight(1f)) {
                    Text(route.label)
                    Text(
                        "${route.minLevel}+ · ${route.categories.joinToString(", ")}",
                        color = CompanionPalette.Muted,
                        style = MaterialTheme.typography.labelSmall,
                    )
                }
                Switch(
                    checked = route.enabled,
                    enabled = !model.working,
                    onCheckedChange = { model.saveRoute(route.copy(enabled = it), onChanged) },
                )
            }
            if (route.channel.equals("Android", ignoreCase = true) && route.enabled) {
                Row(
                    Modifier.fillMaxWidth().padding(start = 12.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text("Quiet when at desk", color = CompanionPalette.Muted, style = MaterialTheme.typography.bodySmall)
                    Switch(
                        checked = route.quietWhenAtDesk,
                        enabled = !model.working,
                        onCheckedChange = { model.saveRoute(route.copy(quietWhenAtDesk = it), onChanged) },
                    )
                }
            }
        }
        model.error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
    }
}
