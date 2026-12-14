package net.cortana.companion

import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow

internal object InboxUpdates {
    val changed = MutableSharedFlow<Unit>(extraBufferCapacity = 1)
    val changedInService = MutableSharedFlow<Unit>(extraBufferCapacity = 1)
    val streaming = MutableStateFlow(false)
}
