package net.cortana.companion

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull

/** Tracks connectivity and wakes exponential backoff loops when the network returns or changes. */
internal class NetworkGate(initiallyOnline: Boolean = true) {
    private val online = MutableStateFlow(initiallyOnline)
    private val changes = MutableSharedFlow<Unit>(extraBufferCapacity = 1)

    val isOnline: Boolean get() = online.value

    fun setOnline(available: Boolean, notifyChange: Boolean = available) {
        val changed = online.value != available
        online.value = available
        if (available && (changed || notifyChange)) changes.tryEmit(Unit)
    }

    fun nudge() {
        if (online.value) changes.tryEmit(Unit)
    }

    suspend fun awaitOnline() {
        if (!online.value) online.first { it }
    }

    /**
     * Waits for [delayMillis] or until a network change / nudge arrives.
     * Returns true when woken early (caller should reset backoff), false on normal timeout.
     */
    suspend fun waitRetry(delayMillis: Long): Boolean {
        if (!online.value) {
            awaitOnline()
            return true
        }
        val woken = withTimeoutOrNull(delayMillis) {
            changes.first()
            true
        } ?: false
        if (!online.value) {
            awaitOnline()
            return true
        }
        return woken
    }

    companion object {
        fun nextBackoff(currentMillis: Long, initialMillis: Long, maxMillis: Long, wokenEarly: Boolean): Long =
            if (wokenEarly) initialMillis else (currentMillis * 2).coerceAtMost(maxMillis)
    }
}

internal class AndroidNetworkMonitor(
    context: Context,
    val gate: NetworkGate,
    private val onActiveNetworkReplaced: () -> Unit,
) : AutoCloseable {
    private val manager = context.getSystemService(ConnectivityManager::class.java)
    private val lock = Any()
    private var activeNetwork: Network? = null
    private var lastTransports = 0
    private var registered = false

    private val callback = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) {
            val replaced: Boolean
            synchronized(lock) {
                replaced = activeNetwork != null && activeNetwork != network
                activeNetwork = network
                lastTransports = transportMask(runCatching { manager.getNetworkCapabilities(network) }.getOrNull())
            }
            gate.setOnline(available = true, notifyChange = true)
            if (replaced) onActiveNetworkReplaced()
        }

        override fun onLost(network: Network) {
            val lostActive: Boolean
            val stillOnline: Boolean
            synchronized(lock) {
                lostActive = activeNetwork == network
                val current = runCatching { manager.activeNetwork }.getOrNull()
                if (lostActive) {
                    activeNetwork = current
                    lastTransports = current?.let {
                        transportMask(runCatching { manager.getNetworkCapabilities(it) }.getOrNull())
                    } ?: 0
                }
                stillOnline = current != null
            }
            gate.setOnline(available = stillOnline, notifyChange = false)
            if (lostActive) onActiveNetworkReplaced()
        }

        override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) {
            val mask = transportMask(capabilities)
            val transportChanged: Boolean
            synchronized(lock) {
                if (activeNetwork != null && activeNetwork != network) return
                activeNetwork = network
                transportChanged = mask != lastTransports
                lastTransports = mask
            }
            if (transportChanged) gate.setOnline(available = true, notifyChange = true)
        }
    }

    init {
        val current = runCatching { manager.activeNetwork }.getOrNull()
        synchronized(lock) {
            activeNetwork = current
            lastTransports = current?.let {
                transportMask(runCatching { manager.getNetworkCapabilities(it) }.getOrNull())
            } ?: 0
        }
        gate.setOnline(available = current != null, notifyChange = false)
        registered = runCatching {
            manager.registerDefaultNetworkCallback(callback)
            true
        }.getOrElse {
            // Fall back to optimistic online state if the system refuses the callback.
            gate.setOnline(available = true, notifyChange = false)
            false
        }
    }

    override fun close() {
        if (registered) {
            registered = false
            runCatching { manager.unregisterNetworkCallback(callback) }
        }
    }

    private companion object {
        fun transportMask(capabilities: NetworkCapabilities?): Int {
            if (capabilities == null) return 0
            var mask = 0
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) mask = mask or 1
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) mask = mask or 2
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) mask = mask or 4
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) mask = mask or 8
            return mask
        }
    }
}
