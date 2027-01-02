package net.cortana.companion

import android.app.Application
import android.app.NotificationManager
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

internal class ChatModel(app: Application) : AndroidViewModel(app) {
    var inbox by mutableStateOf<List<Alert>>(emptyList())
        private set
    var chats by mutableStateOf<List<ChatSummary>>(emptyList())
        private set
    var current by mutableStateOf<NativeChat?>(null)
        private set
    var routes by mutableStateOf<List<ChannelRoute>>(emptyList())
        private set
    var working by mutableStateOf(false)
        private set
    var streamingReply by mutableStateOf("")
        private set
    var openingNotice by mutableStateOf(false)
        private set
    var error by mutableStateOf<String?>(null)
        private set

    private var pairing: Pairing? = null
    private var refreshing = false
    private var generation = 0
    private var navigation = 0
    private var pendingSyncChatId: String? = null

    fun connect(config: Pairing?) {
        if (pairing == config) return
        pairing = config
        generation++
        inbox = emptyList()
        chats = emptyList()
        routes = emptyList()
        current = null
        working = false
        openingNotice = false
        error = null
        pendingSyncChatId = null
    }

    fun clearError() {
        error = null
    }

    fun refresh() {
        val config = pairing ?: return
        if (refreshing || working) return
        val request = generation
        val nav = navigation
        val open = current
        refreshing = true
        viewModelScope.launch {
            try {
                val kernel = Kernel(config)
                val entries = withContext(Dispatchers.IO) {
                    val routed = kernel.inbox(androidOnly = true)
                    if (routed.isNotEmpty()) routed else kernel.inbox(androidOnly = false)
                }
                if (request != generation) return@launch
                inbox = entries
                val threads = withContext(Dispatchers.IO) {
                    try { kernel.chats() } catch (_: KernelFailure) { emptyList() }
                }
                if (request != generation) return@launch
                chats = threads
                if (open != null && (open.turns.isNotEmpty() || pendingSyncChatId == open.id)) {
                    val synced = withContext(Dispatchers.IO) { runCatching { kernel.chat(open.id) }.getOrNull() }
                    if (request == generation && nav == navigation && !working && current?.id == open.id &&
                        synced != null && synced.turns.isNotEmpty() && synced.turns != open.turns) {
                        current = synced
                        if (pendingSyncChatId == open.id) pendingSyncChatId = null
                        error = null
                    }
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (request == generation && current == null) error = failure.message ?: "Could not load inbox"
            } finally { refreshing = false }
        }
    }

    fun dismiss(id: String, version: String) = runCommand({ it.dismiss(id, version) }) {
        removeNotice(id, version)
    }

    fun markAllRead() = runCommand({ it.markAllRead() }) {
        inbox = inbox.map { if (it.readAt == null) it.copy(readAt = it.timestamp) else it }
        InboxUpdates.changed.tryEmit(Unit)
    }

    fun clearInbox() = runCommand({ it.clearInbox() }) {
        inbox = emptyList()
        InboxUpdates.changed.tryEmit(Unit)
    }

    fun openNotice(id: String, version: String) {
        if (pairing == null || working) return
        val page = navigation
        openingNotice = true
        runCommand({ it.openNotice(id, version) }) { chat ->
            removeNotice(id, version)
            if (page == navigation) current = chat
        }
    }

    fun openChat(id: String) {
        val page = navigation
        runCommand({ it.chat(id) }) { if (page == navigation) current = it }
    }

    fun newChat() {
        if (pairing == null || working) return
        error = null
        current = NativeChat.draft()
    }

    fun deleteChat(id: String) = runCommand({ it.deleteChat(id) }) {
        chats = chats.filterNot { it.id == id }
        if (current?.id == id) current = null
    }

    fun closeChat() {
        if (working) return
        showInbox()
    }

    fun showInbox() {
        navigation++
        current = null
        openingNotice = false
        error = null
        pendingSyncChatId = null
        refresh()
    }

    fun send(text: String, onRestoreDraft: (String) -> Unit) {
        val config = pairing ?: return
        val before = current ?: return
        if (working) return
        val userText = text.trim()
        if (userText.isEmpty()) return
        val request = ++generation
        val page = navigation
        working = true
        streamingReply = ""
        error = null
        pendingSyncChatId = null
        // Show the user's bubble right away while Cortana thinks, like the web chat
        current = before.copy(turns = before.turns + NativeTurn(true, userText, false))
        viewModelScope.launch {
            try {
                val partial = StringBuilder()
                val reply = withContext(Dispatchers.IO) {
                    Kernel(config).send(before.id, userText) { chunk ->
                        partial.append(chunk)
                        val snapshot = partial.toString()
                        viewModelScope.launch(Dispatchers.Main.immediate) {
                            if (request == generation && page == navigation && current?.id == before.id) {
                                streamingReply = snapshot
                            }
                        }
                    }
                }
                if (request == generation && page == navigation && current?.id == before.id) {
                    streamingReply = ""
                    current = before.copy(
                        turns = before.turns + listOf(NativeTurn(true, userText, false), NativeTurn(false, reply, false)),
                    )
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (request != generation) return@launch
                streamingReply = ""
                val synced = withContext(Dispatchers.IO) { runCatching { Kernel(config).chat(before.id) }.getOrNull() }
                if (request != generation || page != navigation || current?.id != before.id) return@launch
                if (synced != null && hasCompletedSend(before, synced, userText)) {
                    current = synced
                    return@launch
                }
                pendingSyncChatId = before.id
                current = before
                onRestoreDraft(userText)
                error = failure.message ?: "Could not complete the request"
            } finally {
                if (request == generation) {
                    streamingReply = ""
                    working = false
                }
            }
        }
    }

    fun loadRoutes() = runCommand(Kernel::notificationRoutes) { routes = it }

    fun saveRoute(route: ChannelRoute, changed: () -> Unit) = runCommand({ kernel ->
        kernel.saveRoute(route)
        kernel.notificationRoutes()
    }) {
        routes = it
        changed()
    }

    private fun removeNotice(id: String, version: String) {
        inbox = inbox.filterNot { it.id == id && it.version == version }
        StatusService.cancelVersion(getApplication<Application>().getSystemService(NotificationManager::class.java), id, version)
        InboxUpdates.changed.tryEmit(Unit)
    }

    private fun <T> runCommand(operation: (Kernel) -> T, apply: (T) -> Unit) {
        val config = pairing ?: return
        if (working) return
        val request = ++generation
        working = true
        error = null
        viewModelScope.launch {
            try {
                val result = withContext(Dispatchers.IO) { operation(Kernel(config)) }
                if (request == generation) apply(result)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (request == generation) error = failure.message ?: "Could not complete the request"
            } finally {
                if (request == generation) {
                    working = false
                    openingNotice = false
                }
            }
        }
    }
}

internal fun hasCompletedSend(before: NativeChat, synced: NativeChat, sentText: String): Boolean {
    if (synced.turns.size < 2 || synced.turns == before.turns) return false
    val last = synced.turns.last()
    val previous = synced.turns[synced.turns.lastIndex - 1]
    return !last.mine && previous.mine && previous.text == sentText
}
