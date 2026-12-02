package net.cortana.companion

import com.sun.net.httpserver.HttpExchange
import com.sun.net.httpserver.HttpServer
import java.net.InetAddress
import java.net.InetSocketAddress
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class KernelTest {
    @Test
    fun pairingAndTimestampedStatusUseThePrivateApi() = withKernel { kernel, requests ->
        val status = kernel.status()
        assertEquals("2026-12-02T18:00:00+01:00", status.timestamp)
        assertTrue(status.desktopOnline)
        assertTrue(status.devices.single().shortcut)
        assertEquals(listOf("GET /api/snapshot"), requests.toList())
    }

    @Test
    fun lampAndSleepShortcutsUseStableIdsAndExplicitDesiredState() = withKernel { kernel, requests ->
        assertEquals("Updated", kernel.apply(ShortcutAction("lamp", DesiredState.On)))
        assertEquals("Updated", kernel.apply(ShortcutAction(null, DesiredState.Off)))
        assertEquals(
            listOf("POST /api/devices/lamp/desired-state On", "POST /api/automation/sleep Off"),
            requests.toList(),
        )
    }

    @Test
    fun staleRegistrationIsReportedAndTheCommandIsNotReplayed() = withKernel { kernel, requests ->
        val failure = assertThrows(KernelFailure::class.java) {
            kernel.apply(ShortcutAction("deleted", DesiredState.On))
        }
        assertEquals("Registration removed", failure.message)
        assertEquals(listOf("POST /api/devices/deleted/desired-state On"), requests.toList())
    }

    @Test
    fun repeatedIntentDeliveryHasOneClaimInTheDebounceWindow() {
        var time = 10L
        val launches = ShortcutLaunches { time }
        assertTrue(launches.claim("pinned-lamp"))
        assertFalse(launches.claim("pinned-lamp"))
        time += 1500
        assertTrue(launches.claim("pinned-lamp"))
    }

    @Test
    fun mobileStatusReusesTheKernelNotificationLine() = withKernel { kernel, requests ->
        assertEquals(StatusNotification("Calm · 20°C", "2026-12-02T18:00:00+01:00", true), kernel.statusNotification())
        assertEquals(listOf("GET /api/notifications/status"), requests.toList())
    }

    @Test
    fun alertStreamReportsTheEventTimestampSeparatelyFromReceipt() = withKernel { kernel, _ ->
        val alerts = mutableListOf<Alert>()
        kernel.alerts({ true }, alerts::add)
        assertEquals(listOf(Alert("Temperature warning", "2026-12-02T18:01:00+01:00", "Warnings")), alerts)
    }

    @Test
    fun pushedStatusIsDeliveredBeforeItsAlertOnTheSameConnection() = withKernel { kernel, requests ->
        val events = mutableListOf<String>()
        kernel.alerts({ true }, { events.add(it.message) }, {
            events.add(it.line)
            assertEquals(MoodConcern("fixture-id", "Station offline"), it.concern)
        })
        assertEquals(listOf("Worried · Auto off", "Temperature warning"), events)
        assertEquals(listOf("GET /api/events/notifications?channel=Android&status=true"), requests.toList())
    }

    @Test
    fun dashboardLinksReplaceOnlyTheApiSuffixAndAllowAnExplicitHost() {
        val proxied = Pairing.parse("https://home.example/cortana/API/", "fixture-only")
        val direct = Pairing.parse("http://kernel.example:5100/", "fixture-only")
        assertEquals("https://home.example/cortana/", dashboardUrl(proxied.base, null).toString())
        assertEquals("https://home.example/cortana/logs", dashboardUrl(proxied.base, null, "logs").toString())
        assertNull(dashboardUrl(direct.base, null))
        assertEquals("https://web.example/home/logs", dashboardUrl(direct.base, "https://web.example/home", "logs").toString())
        assertThrows(IllegalArgumentException::class.java) {
            dashboardUrl(direct.base, "https://user:secret@web.example/")
        }
    }

    private fun withKernel(block: (Kernel, List<String>) -> Unit) {
        val requests = java.util.concurrent.CopyOnWriteArrayList<String>()
        val fake = HttpServer.create(InetSocketAddress(InetAddress.getByName("127.0.0.1"), 0), 0)
        fake.createContext("/api/") { exchange ->
            if (exchange.requestHeaders.getFirst("X-Api-Key") != "fixture-only") {
                exchange.reply(401, "{}")
            } else {
                val path = exchange.requestURI.path
                val method = exchange.requestMethod
                val action = if (method == "POST") {
                    " " + JSONObject(exchange.requestBody.bufferedReader().use { it.readText() }).getString("action")
                } else ""
                val statusStream = path == "/api/events/notifications" && exchange.requestURI.query?.contains("status=true") == true
                val recordedPath = if (statusStream) "$path?${exchange.requestURI.query}" else path
                requests.add("$method $recordedPath$action")
                when (path) {
                    "/api/snapshot" -> exchange.reply(200, """
                        {"timestamp":"2026-12-02T18:00:00+01:00","mood":"Calm",
                         "sources":[{"kind":"Computer","state":"Online"}],"automation":{"sleepMode":false},
                         "devices":[{"device":"lamp","name":"Reading lamp","state":"Off","shortcutEligible":true}]}
                    """.trimIndent())
                    "/api/notifications/status" -> exchange.reply(
                        200, """{"enabled":true,"statusLine":"Calm · 20°C","timestamp":"2026-12-02T18:00:00+01:00"}""",
                    )
                    "/api/devices/lamp/desired-state", "/api/automation/sleep" ->
                        exchange.reply(200, """{"message":"Updated"}""")
                    "/api/events/notifications" -> exchange.reply(
                        200,
                        (if (statusStream) "event: status\ndata: " +
                            """{"enabled":true,"statusLine":"Worried · Auto off","timestamp":"2026-12-02T18:01:00+01:00","concern":{"id":"fixture-id","reason":"Station offline"}}""" +
                            "\n\n" else "") + "event: notification\ndata: " +
                            """{"notification":{"message":"Temperature warning","timestamp":"2026-12-02T18:01:00+01:00","source":"Warnings"}}""" +
                            "\n\n",
                        "text/event-stream",
                    )
                    else -> exchange.reply(404, """{"detail":"Registration removed"}""")
                }
            }
        }
        fake.start()
        try {
            block(Kernel(Pairing.parse("http://127.0.0.1:${fake.address.port}/api", "fixture-only")), requests)
        } finally {
            fake.stop(0)
        }
    }

    private fun HttpExchange.reply(status: Int, body: String, type: String = "application/json") {
        val bytes = body.toByteArray(Charsets.UTF_8)
        responseHeaders.set("Content-Type", type)
        sendResponseHeaders(status, bytes.size.toLong())
        responseBody.use { it.write(bytes) }
    }
}
