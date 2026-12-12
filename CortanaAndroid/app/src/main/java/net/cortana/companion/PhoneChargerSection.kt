package net.cortana.companion

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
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
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp

@Composable
internal fun PhoneChargerSection(
    store: PrivateStore,
    status: CompanionStatus?,
    save: (PhoneChargerSettings) -> Unit,
) {
    var config by remember { mutableStateOf(store.phoneCharger()) }
    var editing by rememberSaveable { mutableStateOf(false) }
    val choices = ControlTarget.deviceChoices(status)
    val selected = choices.firstOrNull { it.deviceId == config.deviceId }
    val unavailable = when {
        status == null -> "Waiting for Kernel status…"
        choices.isEmpty() -> "No switchable devices available."
        else -> null
    }

    CompanionCard {
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            Text("Phone charger", Modifier.weight(1f), style = MaterialTheme.typography.titleLarge)
            Switch(
                checked = config.enabled,
                onCheckedChange = { enabled ->
                    config = config.copy(enabled = enabled)
                    save(config)
                },
                enabled = config.enabled || (config.configured && selected != null && unavailable == null),
                modifier = Modifier.semantics { contentDescription = "Phone charger automation" },
            )
        }
        if (config.configured) {
            Text(selected?.label ?: config.deviceName)
            config.onBelow?.let { Text("Turn on below $it%", color = CompanionPalette.Muted) }
            config.offAt?.let { Text("Turn off at $it% or higher", color = CompanionPalette.Muted) }
            if (config.offWhenStopped) Text("Turn off when unplugged", color = CompanionPalette.Muted)
            if (unavailable == null && selected == null) Text("The selected device is unavailable.", color = CompanionPalette.Muted)
        } else if (unavailable == null) {
            Text("Choose a charger device and set battery thresholds.", color = CompanionPalette.Muted)
        }
        unavailable?.let { Text(it, color = CompanionPalette.Muted) }
        OutlinedButton(onClick = { editing = true }, enabled = unavailable == null) { Text("Configure charger") }
    }

    if (editing) ChargerEditor(config, choices, unavailable, close = { editing = false }) { updated ->
        config = updated
        save(updated)
        editing = false
    }
}

@Composable
private fun ChargerEditor(
    config: PhoneChargerSettings,
    choices: List<ControlTarget>,
    unavailable: String?,
    close: () -> Unit,
    save: (PhoneChargerSettings) -> Unit,
) {
    var deviceId by rememberSaveable { mutableStateOf(config.deviceId) }
    var choosing by remember { mutableStateOf(false) }
    var turnOn by rememberSaveable { mutableStateOf(config.onBelow != null) }
    var turnOff by rememberSaveable { mutableStateOf(config.offAt != null) }
    var whenStopped by rememberSaveable { mutableStateOf(config.offWhenStopped) }
    var below by rememberSaveable { mutableStateOf((config.onBelow ?: 20).toString()) }
    var cutoff by rememberSaveable { mutableStateOf((config.offAt ?: 80).toString()) }
    val device = choices.firstOrNull { it.deviceId == deviceId }
    val onBelow = below.toIntOrNull()?.takeIf { turnOn && it in 1..100 }
    val offAt = cutoff.toIntOrNull()?.takeIf { turnOff && it in 0..100 }
    val updated = config.copy(deviceId = deviceId, deviceName = device?.label ?: config.deviceName,
        onBelow = onBelow, offAt = offAt, offWhenStopped = whenStopped)

    AlertDialog(
        onDismissRequest = close,
        title = { Text("Configure charger") },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Box {
                    OutlinedButton(onClick = { choosing = true }, enabled = unavailable == null) {
                        Text(device?.label ?: config.deviceName.ifBlank { "Choose device" })
                    }
                    DropdownMenu(expanded = choosing && unavailable == null, onDismissRequest = { choosing = false }) {
                        choices.forEach { choice ->
                            DropdownMenuItem(text = { Text(choice.label) }, onClick = {
                                deviceId = choice.deviceId
                                choosing = false
                            })
                        }
                    }
                }
                unavailable?.let { Text(it) }
                ChargerThreshold("Turn on below", turnOn, { turnOn = it }, below, { below = it }, "1–100", onBelow == null)
                ChargerThreshold("Turn off at or above", turnOff, { turnOff = it }, cutoff, { cutoff = it }, "0–100", offAt == null)
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Text("Turn off when unplugged", Modifier.weight(1f))
                    Switch(whenStopped, { whenStopped = it },
                        modifier = Modifier.semantics { contentDescription = "Turn off when unplugged" })
                }
                if (whenStopped) Text("Turn off when the phone is unplugged. A charge limit keeps the charger on.",
                    color = CompanionPalette.Muted)
                if (!turnOn && !turnOff && !whenStopped) Text("Enable at least one rule.", color = MaterialTheme.colorScheme.error)
                if (onBelow != null && offAt != null && onBelow > offAt)
                    Text("The turn-on threshold must be at or below the turn-off threshold.", color = MaterialTheme.colorScheme.error)
            }
        },
        confirmButton = {
            TextButton(
                onClick = { save(updated) },
                enabled = unavailable == null && device != null && updated.configured &&
                    (!turnOn || onBelow != null) && (!turnOff || offAt != null),
            ) { Text("Save") }
        },
        dismissButton = { TextButton(onClick = close) { Text("Cancel") } },
    )
}

@Composable
private fun ChargerThreshold(
    label: String, enabled: Boolean, toggle: (Boolean) -> Unit,
    value: String, change: (String) -> Unit, range: String, invalid: Boolean,
) {
    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
        Text(label, Modifier.weight(1f))
        Switch(enabled, toggle, modifier = Modifier.semantics { contentDescription = label })
    }
    if (enabled) OutlinedTextField(
        value = value,
        onValueChange = { if (it.length <= 3 && it.all(Char::isDigit)) change(it) },
        modifier = Modifier.fillMaxWidth(),
        label = { Text("Battery percentage") },
        suffix = { Text("%") },
        singleLine = true,
        isError = invalid,
        supportingText = if (invalid) { { Text("Enter $range%.") } } else null,
        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
    )
}
