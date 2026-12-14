package net.cortana.companion

import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class NetworkGateTest {
    @Test
    fun offlineGateSuspendsUntilConnectivityReturns() = runBlocking {
        val gate = NetworkGate(initiallyOnline = false)
        val waiting = async { gate.waitRetry(60_000L) }
        delay(20)
        assertFalse(waiting.isCompleted)
        gate.setOnline(true)
        assertTrue(waiting.await())
    }

    @Test
    fun onlineBackoffWakesEarlyOnNudgeAndTimesOutNormallyOtherwise() = runBlocking {
        val gate = NetworkGate(initiallyOnline = true)
        assertFalse(gate.waitRetry(25L))

        val waiting = async { gate.waitRetry(60_000L) }
        delay(20)
        assertFalse(waiting.isCompleted)
        gate.nudge()
        assertTrue(waiting.await())
    }

    @Test
    fun backoffDoublesToMaximumAndResetsWhenWokenEarly() {
        assertEquals(4_000L, NetworkGate.nextBackoff(2_000L, 2_000L, 300_000L, wokenEarly = false))
        assertEquals(300_000L, NetworkGate.nextBackoff(200_000L, 2_000L, 300_000L, wokenEarly = false))
        assertEquals(2_000L, NetworkGate.nextBackoff(128_000L, 2_000L, 300_000L, wokenEarly = true))
    }
}
