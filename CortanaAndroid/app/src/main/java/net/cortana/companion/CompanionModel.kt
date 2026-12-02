package net.cortana.companion

import android.app.Application
import android.os.SystemClock
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import java.io.IOException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

internal class CompanionModel(app: Application) : AndroidViewModel(app) {
    private val store = PrivateStore(app)
    private val launches = ShortcutLaunches(SystemClock::elapsedRealtime)

    var pairing by mutableStateOf<Pairing?>(null)
        private set
    var status by mutableStateOf<CompanionStatus?>(null)
        private set
    var working by mutableStateOf(false)
        private set
    var error by mutableStateOf<String?>(null)
        private set
    var actionResult by mutableStateOf<String?>(null)
        private set

    init {
        try {
            pairing = store.pairing()
        } catch (_: Exception) {
            error = "Saved pairing is unavailable. Enter the private Kernel connection again."
        }
    }

    fun pair(base: String, key: String) = runCommand {
        val config = Pairing.parse(base, key)
        val current = withContext(Dispatchers.IO) {
            Kernel(config).status().also { store.save(config) }
        }
        pairing = config
        status = current
    }

    fun refresh() = runCommand {
        val config = pairing ?: return@runCommand
        val current = withContext(Dispatchers.IO) { Kernel(config).status() }
        status = current
    }

    fun statusNotification(show: (StatusNotification) -> Unit) = runCommand {
        val config = pairing ?: return@runCommand
        val current = withContext(Dispatchers.IO) { Kernel(config).statusNotification() }
        show(current)
    }

    fun forget() {
        if (working) return
        store.forget()
        pairing = null
        status = null
        actionResult = null
        error = null
    }

    fun register(action: ShortcutAction): String = store.newShortcut(action)

    fun shortcut(token: String) {
        if (!launches.claim(token)) return
        if (working) {
            actionResult = "The companion is busy. Tap the shortcut again."
            return
        }

        runCommand {
            val config = pairing ?: throw KernelFailure("Pair with the Kernel before using shortcuts.")
            val action = store.shortcut(token) ?: throw KernelFailure("This shortcut expired. Pin it again from Cortana.")
            actionResult = null
            try {
                actionResult = withContext(Dispatchers.IO) { Kernel(config).apply(action) }
            } catch (_: IOException) {
                throw KernelFailure("The Kernel could not confirm the action. Refresh status to check the result.")
            }
            status = withContext(Dispatchers.IO) { Kernel(config).status() }
        }
    }

    private fun runCommand(block: suspend () -> Unit) {
        if (working) return
        working = true
        error = null
        viewModelScope.launch {
            try {
                block()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (_: IOException) {
                error = "The Kernel is unreachable. Check your private network and refresh."
            } catch (failure: KernelFailure) {
                error = failure.message
            } catch (invalid: IllegalArgumentException) {
                error = invalid.message ?: "Check the Kernel URL and API key."
            } catch (_: Exception) {
                error = "The companion could not complete the request. Check the API URL and try again."
            } finally {
                working = false
            }
        }
    }
}

/** Activity recreation ignores its original launch; repeated delivery through onNewIntent is debounced. */
internal class ShortcutLaunches(private val millis: () -> Long) {
    private var previous: String? = null
    private var acceptedAt = 0L

    fun claim(token: String): Boolean {
        val now = millis()
        if (previous == token && now - acceptedAt < 1500) return false
        previous = token
        acceptedAt = now
        return true
    }
}
