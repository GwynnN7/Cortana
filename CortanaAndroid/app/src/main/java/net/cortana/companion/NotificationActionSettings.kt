package net.cortana.companion

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp

/** Buttons under the ongoing status notification. Each one runs the same toggle as a Quick Settings tile. */
@Composable
internal fun NotificationActionSettings(store: PrivateStore, status: CompanionStatus?) {
    var actions by remember { mutableStateOf(store.notificationActions()) }
    var editing by remember { mutableStateOf<Int?>(null) }
    val choices = ControlTarget.choices(status)

    fun save(next: List<ControlTarget>) {
        actions = next
        store.setNotificationActions(next)
    }

    CompanionCard {
        Text("Notification buttons", style = MaterialTheme.typography.titleLarge)
        Text(
            "Up to $MAX_NOTIFICATION_ACTIONS buttons on the ongoing status notification. Expand it to see them.",
            color = CompanionPalette.Muted,
        )
        if (actions.isEmpty()) Text("No buttons", color = CompanionPalette.Muted)
        actions.forEachIndexed { index, saved ->
            val target = choices.firstOrNull(saved::sameAction) ?: saved
            Row(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(10.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Icon(painterResource(saved.icon), null, Modifier.size(24.dp), tint = MaterialTheme.colorScheme.primary)
                Text(target.label, Modifier.weight(1f), maxLines = 2, overflow = TextOverflow.Ellipsis)
                TextButton(onClick = { editing = index }, enabled = choices.isNotEmpty()) { Text("Change") }
                TextButton(onClick = { save(actions.filterIndexed { position, _ -> position != index }) }) { Text("Remove") }
            }
            HorizontalDivider(color = CompanionPalette.Border)
        }
        if (actions.size < MAX_NOTIFICATION_ACTIONS) {
            Button(onClick = { editing = actions.size }, enabled = choices.isNotEmpty()) { Text("Add button") }
            if (choices.isEmpty()) Text("Waiting for available controls", color = CompanionPalette.Muted)
        }
    }

    editing?.let { index ->
        val taken = actions.filterIndexed { position, _ -> position != index }
        AlertDialog(
            onDismissRequest = { editing = null },
            title = { Text("Choose action") },
            text = {
                Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    choices.filter { choice -> taken.none(choice::sameAction) }.forEach { choice ->
                        TextButton(onClick = {
                            save(if (index < actions.size) actions.mapIndexed { position, old -> if (position == index) choice else old }
                                 else actions + choice)
                            editing = null
                        }) { Text(choice.label) }
                    }
                }
            },
            confirmButton = {},
            dismissButton = { TextButton(onClick = { editing = null }) { Text("Cancel") } },
        )
    }
}
