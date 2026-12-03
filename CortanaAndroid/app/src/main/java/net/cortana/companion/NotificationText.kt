package net.cortana.companion

internal fun expandedStatusText(line: String, update: String?): String =
    if (update.isNullOrBlank()) line else "$line\n\n$update"
