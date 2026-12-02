package net.cortana.companion

import android.content.Intent
import android.net.Uri
import androidx.browser.customtabs.CustomTabColorSchemeParams
import androidx.browser.customtabs.CustomTabsIntent
import androidx.compose.ui.graphics.toArgb
import java.net.URI

internal object DashboardTab {
    fun intent(url: URI): Intent = CustomTabsIntent.Builder()
        .setColorScheme(CustomTabsIntent.COLOR_SCHEME_DARK)
        .setDefaultColorSchemeParams(
            CustomTabColorSchemeParams.Builder()
                .setToolbarColor(CompanionPalette.Panel.toArgb())
                .setNavigationBarColor(CompanionPalette.Background.toArgb())
                .build(),
        )
        .setShowTitle(true)
        .build().intent.setData(Uri.parse(url.toASCIIString()))
}

internal fun dashboardUrl(apiBase: URI, override: String?, page: String = ""): URI? {
    val root = if (!override.isNullOrBlank()) {
        val url = URI(override.trim())
        require(url.scheme in listOf("https", "http") && !url.host.isNullOrBlank() &&
            url.rawUserInfo == null && url.rawQuery == null && url.rawFragment == null) {
            "Enter a dashboard URL starting with https:// or http://."
        }
        URI(url.toString().trimEnd('/') + "/")
    } else {
        if (!apiBase.path.endsWith("/api/", ignoreCase = true)) return null
        apiBase.resolve("../")
    }
    return root.resolve(page)
}
