package net.cortana.companion

import android.app.Application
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

    var pairing by mutableStateOf<Pairing?>(null)
        private set
    var status by mutableStateOf<CompanionStatus?>(null)
        private set
    var working by mutableStateOf(false)
        private set
    var error by mutableStateOf<String?>(null)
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

    fun toggle(deviceId: String?) = runCommand {
        val config = pairing ?: return@runCommand
        Controls.toggle(getApplication(), deviceId)
        status = withContext(Dispatchers.IO) { Kernel(config).status() }
    }

    fun forget() {
        if (working) return
        store.forget()
        pairing = null
        status = null
        error = null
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
