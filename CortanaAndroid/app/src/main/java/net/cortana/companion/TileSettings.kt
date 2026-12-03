package net.cortana.companion

import android.appwidget.AppWidgetManager
import android.content.ComponentName
import android.content.Intent
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp

@Composable
internal fun TileSettings(
    store: PrivateStore,
    status: CompanionStatus?,
    addToShade: (TileSlot, ControlTarget) -> Unit,
) {
    var assigned by remember { mutableStateOf(TileSlot.entries.associateWith(store::tile)) }
    var editing by remember { mutableStateOf<TileSlot?>(null) }
    val choices = ControlTarget.choices(status)
    val freeSlot = TileSlot.entries.firstOrNull { assigned[it] == null }

    CompanionCard {
        Text("Quick Settings", style = MaterialTheme.typography.titleLarge)
        if (assigned.values.all { it == null }) Text("No tiles configured", color = CompanionPalette.Muted)
        for ((slot, saved) in assigned) {
            if (saved == null) continue
            val target = choices.firstOrNull(saved::sameAction)?.copy(icon = saved.icon) ?: saved
            Row(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(10.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Icon(painterResource(target.icon), null, Modifier.size(24.dp), tint = MaterialTheme.colorScheme.primary)
                Text(target.label, Modifier.weight(1f), maxLines = 2, overflow = TextOverflow.Ellipsis)
                TextButton(onClick = { editing = slot }) { Text("Edit") }
                if (Build.VERSION.SDK_INT >= 33) {
                    OutlinedButton(onClick = { addToShade(slot, target) }) { Text("Pin") }
                }
            }
            HorizontalDivider(color = CompanionPalette.Border)
        }
        if (freeSlot != null) {
            Button(onClick = { editing = freeSlot }, enabled = choices.isNotEmpty()) { Text("New tile") }
            if (choices.isEmpty()) Text("Waiting for available controls", color = CompanionPalette.Muted)
        } else Text("All ${TileSlot.entries.size} tiles are configured", color = CompanionPalette.Muted)
        if (Build.VERSION.SDK_INT < 33) Text("Pin tiles in Android’s Quick Settings editor.", color = CompanionPalette.Muted)
    }

    editing?.let { slot ->
        val existing = assigned[slot]
        TileEditor(
            existing, choices, close = { editing = null },
            save = { target ->
                store.setTile(slot, target)
                assigned = assigned + (slot to target)
                editing = null
            },
        )
    }
}

@Composable
private fun TileEditor(
    existing: ControlTarget?,
    choices: List<ControlTarget>,
    close: () -> Unit,
    save: (ControlTarget?) -> Unit,
) {
    var target by remember { mutableStateOf(existing?.let { saved -> choices.firstOrNull(saved::sameAction) ?: saved }) }
    var icon by remember { mutableStateOf(existing?.icon) }
    var choosingAction by remember { mutableStateOf(false) }
    var choosingIcon by remember { mutableStateOf(false) }
    var removing by remember { mutableStateOf(false) }

    AlertDialog(
        onDismissRequest = close,
        title = { Text(if (existing == null) "New tile" else "Edit tile") },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                if (removing) {
                    Text("Clear this tile’s action? You can remove a pinned tile in Android’s Quick Settings editor.")
                } else {
                    Box {
                        OutlinedButton(onClick = { choosingAction = true }, enabled = choices.isNotEmpty()) {
                            Text(target?.label ?: "Choose action")
                        }
                        DropdownMenu(expanded = choosingAction, onDismissRequest = { choosingAction = false }) {
                            choices.forEach { choice ->
                                DropdownMenuItem(text = { Text(choice.label) }, onClick = {
                                    target = choice
                                    choosingAction = false
                                })
                            }
                        }
                    }
                    Box {
                        OutlinedButton(onClick = { choosingIcon = true }, enabled = target != null) {
                            Text(TileIcon.entries.firstOrNull { it.drawable == icon }?.label ?: "Default icon")
                        }
                        DropdownMenu(expanded = choosingIcon, onDismissRequest = { choosingIcon = false }) {
                            DropdownMenuItem(text = { Text("Default icon") }, onClick = {
                                icon = null
                                choosingIcon = false
                            })
                            TileIcon.entries.forEach { choice ->
                                DropdownMenuItem(
                                    text = { Text(choice.label) },
                                    leadingIcon = { Icon(painterResource(choice.drawable), null) },
                                    onClick = {
                                        icon = choice.drawable
                                        choosingIcon = false
                                    },
                                )
                            }
                        }
                    }
                    if (existing != null) TextButton(onClick = { removing = true }) { Text("Remove tile") }
                }
            }
        },
        confirmButton = {
            TextButton(
                enabled = removing || target != null,
                onClick = { save(if (removing) null else target?.let { it.copy(icon = icon ?: it.icon) }) },
            ) { Text(if (removing) "Remove" else "Save") }
        },
        dismissButton = { TextButton(onClick = { if (removing) removing = false else close() }) { Text("Cancel") } },
    )
}

@Composable
internal fun WidgetSettings() {
    val context = LocalContext.current
    val manager = AppWidgetManager.getInstance(context)
    val store = remember(context) { PrivateStore(context) }
    val component = remember(context) { ComponentName(context, ControlWidget::class.java) }
    fun widgets() = manager.getAppWidgetIds(component).associateWith(store::widget)
    var configured by remember(context) { mutableStateOf(widgets()) }
    val edit = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { configured = widgets() }

    CompanionCard {
        Text("Widgets", style = MaterialTheme.typography.titleLarge)
        Text("Add Cortana toggle from your launcher’s widget picker.", color = CompanionPalette.Muted)
        for ((id, target) in configured) {
            OutlinedButton(onClick = {
                edit.launch(Intent(context, WidgetSetup::class.java).putExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, id))
            }) { Text(target?.label ?: "Set up widget") }
        }
    }
}
