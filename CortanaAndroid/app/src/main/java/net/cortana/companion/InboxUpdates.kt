package net.cortana.companion

import kotlinx.coroutines.flow.MutableSharedFlow

internal object InboxUpdates {
    val changed = MutableSharedFlow<Unit>(extraBufferCapacity = 1)
    val changedInService = MutableSharedFlow<Unit>(extraBufferCapacity = 1)
}
