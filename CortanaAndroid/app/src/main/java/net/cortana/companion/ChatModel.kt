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
    var routes by mutableStateOf<Map<String, Boolean>>(emptyMap())
        private set
    var working by mutableStateOf(false)
        private set
    var openingNotice by mutableStateOf(false)
        private set
    var error by mutableStateOf<String?>(null)
        private set

    private var pairing: Pairing? = null
    private var refreshing = false
    private var generation = 0
    private var navigation = 0

    fun connect(config: Pairing?) {
        if (pairing == config) return
        pairing = config
        generation++
        inbox = emptyList()
        chats = emptyList()
        routes = emptyMap()
        current = null
        working = false
        openingNotice = false
        error = null
    }

    fun refresh() {
        val config = pairing ?: return
        if (refreshing || working) return
        val request = generation
        refreshing = true
        viewModelScope.launch {
            try {
                val kernel = Kernel(config)
                val entries = withContext(Dispatchers.IO) { kernel.inbox() }
                if (request != generation) return@launch
                inbox = entries
                val threads = withContext(Dispatchers.IO) {
                    try { kernel.chats() } catch (_: KernelFailure) { emptyList() }
                }
                if (request == generation) chats = threads
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                if (request == generation) error = failure.message ?: "Could not load inbox"
            } finally { refreshing = false }
        }
    }

    fun dismiss(id: String, version: String) = runCommand({ it.dismiss(id, version) }) {
        removeNotice(id, version)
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
        refresh()
    }

    fun send(text: String, sent: () -> Unit) {
        val chat = current ?: return
        val userText = text.trim()
        if (userText.isEmpty()) return
        runCommand({ it.send(chat.id, userText) }) { reply ->
            if (current?.id == chat.id) {
                current = chat.copy(turns = chat.turns + listOf(NativeTurn(true, userText, false), NativeTurn(false, reply, false)))
                sent()
            }
        }
    }

    fun loadRoutes() = runCommand(Kernel::routes) { routes = it }

    fun setRoute(key: String, value: Boolean, changed: () -> Unit) = runCommand({ kernel ->
        kernel.route(key, value)
        kernel.routes()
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
