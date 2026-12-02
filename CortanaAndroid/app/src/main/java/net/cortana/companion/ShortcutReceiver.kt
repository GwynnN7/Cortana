package net.cortana.companion

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.SystemClock
import android.widget.Toast
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/** Dispatches existing launcher shortcuts after the launcher activity has returned. */
class ShortcutReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val token = intent.getStringExtra("token") ?: return
        if (!launches.claim(token)) return
        val pending = goAsync()
        CoroutineScope(Dispatchers.Main).launch {
            try {
                val result = withContext(Dispatchers.IO) {
                    val store = PrivateStore(context)
                    val config = store.pairing() ?: error("Pair the companion first")
                    val action = store.shortcut(token) ?: error("This shortcut expired")
                    Kernel(config).apply(action)
                }
                Toast.makeText(context, result, Toast.LENGTH_SHORT).show()
            } catch (e: Exception) {
                Toast.makeText(context, e.message ?: "Action unconfirmed", Toast.LENGTH_SHORT).show()
            } finally {
                pending.finish()
            }
        }
    }

    private companion object {
        val launches = ShortcutLaunches(SystemClock::elapsedRealtime)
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
