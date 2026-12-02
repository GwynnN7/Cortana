package net.cortana.companion

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp

internal object CompanionPalette {
    val Background = Color(0xFF070D16)
    val Panel = Color(0xFF0D1725)
    val Raised = Color(0xFF132234)
    val Border = Color(0xFF1E3348)
    val Accent = Color(0xFF7EE0FF)
    val Text = Color(0xFFE6F1FF)
    val Muted = Color(0xFF8AA4C0)
}

@Composable
internal fun CompanionTheme(content: @Composable () -> Unit) {
    val colors = darkColorScheme(
        primary = CompanionPalette.Accent,
        onPrimary = CompanionPalette.Background,
        primaryContainer = Color(0xFF143342),
        onPrimaryContainer = CompanionPalette.Accent,
        background = CompanionPalette.Background,
        onBackground = CompanionPalette.Text,
        surface = CompanionPalette.Panel,
        onSurface = CompanionPalette.Text,
        surfaceVariant = CompanionPalette.Raised,
        surfaceContainer = CompanionPalette.Panel,
        surfaceContainerHigh = CompanionPalette.Raised,
        onSurfaceVariant = CompanionPalette.Muted,
        outline = CompanionPalette.Muted,
        outlineVariant = CompanionPalette.Border,
        error = Color(0xFFFF9B9B),
    )
    MaterialTheme(
        colorScheme = colors,
        shapes = Shapes(small = RoundedCornerShape(9.dp), medium = RoundedCornerShape(14.dp)),
        content = content,
    )
}

@Composable
internal fun CompanionCard(content: @Composable ColumnScope.() -> Unit) {
    Card(
        modifier = Modifier.fillMaxWidth(),
        colors = CardDefaults.cardColors(containerColor = CompanionPalette.Panel),
        border = BorderStroke(1.dp, CompanionPalette.Border),
    ) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
            content = content,
        )
    }
}
