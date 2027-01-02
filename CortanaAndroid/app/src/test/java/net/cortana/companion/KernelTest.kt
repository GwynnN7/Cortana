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
        assertTrue(status.devices.single { it.id == "lamp" }.shortcut)
        assertEquals(listOf("GET /api/snapshot"), requests.toList())
    }

    @Test
    fun disabledModulesOverrideLegacySettings() = withKernel(modules = """
        [{"id":"notifications","active":false},{"id":"automation","active":false}]
    """.trimIndent()) { kernel, requests ->
        val status = kernel.status()
        assertFalse(status.androidAlerts)
        assertFalse(status.sleepAvailable)
        assertThrows(KernelFailure::class.java) { Controls.state(status, ControlTarget.Sleep) }
        assertThrows(KernelFailure::class.java) { Controls.state(status, ControlTarget.Automation) }
        assertEquals(listOf("GET /api/snapshot"), requests.toList())
    }

    @Test
    fun chargerMessagesArePublishedThroughTheKernel() = withKernel { kernel, requests ->
        kernel.publish("phone-charger", "Charger turned on")
        assertEquals(listOf("POST /api/notifications/incoming"), requests.toList())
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
    fun automationTileReadsAndSwitchesAutomationIndependentlyOfSleep() = withKernel { kernel, requests ->
        val status = kernel.status()
        assertEquals("Automation" to true, Controls.state(status, ControlTarget.Automation))
        assertEquals("Sleep" to false, Controls.state(status, ControlTarget.Sleep))
        assertEquals("Updated", kernel.apply(ShortcutAction(null, DesiredState.Off, automation = true)))
        assertEquals(listOf("GET /api/snapshot", "POST /api/automation Off"), requests.toList())
    }

    @Test
    fun computerIsAnAvailableTileAndUsesTheRegisteredDevice() = withKernel { kernel, requests ->
        val status = kernel.status()
        val computer = ControlTarget.choices(status).single { it.deviceId == "computer" }
        assertEquals("Computer" to true, Controls.state(status, computer))
        assertEquals("Updated", kernel.apply(ShortcutAction(computer.deviceId, DesiredState.Off)))
        assertEquals(listOf("GET /api/snapshot", "POST /api/devices/computer/desired-state Off"), requests.toList())
    }

    @Test
    fun chargerSharesAllTileDevicesAndUsesTheirStableIds() = withKernel { kernel, requests ->
        val status = kernel.status()
        val devices = ControlTarget.deviceChoices(status)
        assertEquals(ControlTarget.choices(status).filter { it.deviceId != null }, devices)
        assertEquals(listOf("lamp", "computer", "power", "room"), devices.map { it.deviceId })
        val device = devices.single { it.label == "Room" }
        assertEquals("Updated", kernel.apply(ShortcutAction(device.deviceId, DesiredState.Off)))
        assertEquals(
            listOf("GET /api/snapshot", "POST /api/devices/room/desired-state Off"),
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
        assertEquals(StatusNotification("Home · 💡 · 💠 21°C", "2026-12-02T18:00:00+01:00", true), kernel.statusNotification())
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
        kernel.alerts({ true }, { events.add(it.message) }, { events.add(it.line) })
        assertEquals(listOf("Coding · 🖥💡♪ · 💠 21°C", "Temperature warning"), events)
        assertEquals(listOf("GET /api/events/notifications?channel=Android&status=true&heartbeat=${Kernel.SSE_HEARTBEAT_SECONDS}"), requests.toList())
    }

    @Test
    fun notificationInboxSeparatesQuietUpdatesFromPromotedAlerts() = withKernel { kernel, requests ->
        val (quiet, promoted, warning) = kernel.inbox(androidOnly = true)
        assertEquals("Fold 2 finished", quiet.message)
        assertFalse(quiet.important)
        assertTrue(promoted.important)
        assertEquals(InboxLevel.Info, quiet.priority)
        assertEquals(InboxLevel.Critical, promoted.priority)
        assertEquals(InboxLevel.Warning, warning.priority)
        kernel.dismiss(promoted.id!!, promoted.version!!)
        assertEquals(
            listOf("GET /api/notifications/inbox?channel=Android", "DELETE /api/notifications/inbox/request/v2"),
            requests.toList(),
        )
    }

    @Test
    fun openingANotificationReturnsCortanasFirstTurnAndChatCanBeDeleted() = withKernel { kernel, requests ->
        val draft = NativeChat.draft()
        assertTrue(draft.id.matches(Regex("android-[0-9a-f]{32}")))
        assertTrue(draft.turns.isEmpty())
        assertTrue(requests.isEmpty())
        val seeded = kernel.openNotice("request", "v2")
        assertEquals(NativeTurn(false, "The tests need your approval.", false), seeded.turns.single())
        assertEquals(listOf(ChatSummary(seeded.id, "Approval needed", null)), kernel.chats())
        kernel.deleteChat(seeded.id)
        assertEquals(
            listOf("POST /api/notifications/inbox/request/v2/chat", "GET /api/ai/conversations", "DELETE /api/ai/seeded"),
            requests.toList(),
        )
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

    @Test
    fun sendStreamsSseDeltasAndReturnsDoneReply() = withKernel { kernel, requests ->
        val chunks = mutableListOf<String>()
        val reply = kernel.send("android-1", "hi") { chunks.add(it) }
        assertEquals("Hello Chief!", reply)
        assertEquals(listOf("Hello ", "Chief!"), chunks)
        assertEquals(listOf("POST /api/ai"), requests.toList())
    }

    @Test
    fun completedSendDetectionCoversNormalAndTrimmedHistory() {
        val before = NativeChat(
            "android-1",
            listOf(NativeTurn(true, "hi", false), NativeTurn(false, "hello", false)),
        )
        val unchanged = before
        val replied = before.copy(
            turns = before.turns + listOf(NativeTurn(true, "ping", false), NativeTurn(false, "pong", false)),
        )
        val trimmed = NativeChat(
            "android-1",
            listOf(NativeTurn(true, "ping", false), NativeTurn(false, "pong", false)),
        )
        val onlyUser = before.copy(turns = before.turns + NativeTurn(true, "ping", false))

        assertFalse(hasCompletedSend(before, unchanged, "ping"))
        assertFalse(hasCompletedSend(before, onlyUser, "ping"))
        assertTrue(hasCompletedSend(before, replied, "ping"))
        assertTrue(hasCompletedSend(before, trimmed, "ping"))
    }

    private fun withKernel(modules: String = "[]", block: (Kernel, List<String>) -> Unit) {
        val requests = java.util.concurrent.CopyOnWriteArrayList<String>()
        val fake = HttpServer.create(InetSocketAddress(InetAddress.getByName("127.0.0.1"), 0), 0)
        fake.createContext("/api/") { exchange ->
            if (exchange.requestHeaders.getFirst("X-Api-Key") != "fixture-only") {
                exchange.reply(401, "{}")
            } else {
                val path = exchange.requestURI.path
                val method = exchange.requestMethod
                val action = if (method == "POST") {
                    JSONObject(exchange.requestBody.bufferedReader().use { it.readText() }).optString("action")
                        .takeIf(String::isNotBlank)?.let { " $it" }.orEmpty()
                } else ""
                val statusStream = path == "/api/events/notifications" && exchange.requestURI.query?.contains("status=true") == true
                val recordedPath = exchange.requestURI.query?.let { "$path?$it" } ?: path
                requests.add("$method $recordedPath$action")
                when (path) {
                    "/api/snapshot" -> exchange.reply(200, """
                        {"timestamp":"2026-12-02T18:00:00+01:00",
                         "sources":[{"kind":"Computer","state":"Online"}],"automation":{"enabled":true,"sleepMode":false},
                         "plugins":$modules,"notificationRoutes":[{"channel":"Android","enabled":true,"minLevel":"Warning","categories":["Alert","System","Message","Job"]}],
                         "settings":[{"setting":"SleepEnabled","value":"On"}],
                         "devices":[{"device":"lamp","name":"Reading lamp","state":"Off","shortcutEligible":true},
                                    {"device":"computer","name":"Computer","state":"On","shortcutEligible":true},
                                    {"device":"power","name":"Power","state":"On","shortcutEligible":true},
                                    {"device":"room","name":"Room","state":"On","shortcutEligible":true},
                                    {"device":"pulse","name":"Pulse","state":"Off","shortcutEligible":false}]}
                    """.trimIndent())
                    "/api/notifications/status" -> exchange.reply(
                        200, """{"enabled":true,"statusLine":"Home · 💡 · 💠 21°C","timestamp":"2026-12-02T18:00:00+01:00"}""",
                    )
                    "/api/devices/lamp/desired-state", "/api/devices/computer/desired-state",
                    "/api/devices/room/desired-state", "/api/automation/sleep", "/api/automation" ->
                        exchange.reply(200, """{"message":"Updated"}""")
                    "/api/notifications/inbox" -> exchange.reply(200, """
                        {"entries":[
                          {"id":"training","version":"v1","source":"Jobs","timestamp":"2026-12-02T18:00:00+01:00","level":"Info","message":"Fold 2 finished"},
                          {"id":"request","version":"v2","source":"Jobs","timestamp":"2026-12-02T18:01:00+01:00","level":"Critical","message":"Approval needed"},
                          {"id":"air","version":"v3","source":"Warnings","timestamp":"2026-12-02T18:02:00+01:00","level":"Warning","message":"Open a window"}
                        ]}
                    """.trimIndent())
                    "/api/notifications/incoming" -> exchange.reply(200, """{"message":"Sent"}""")
                    "/api/notifications/inbox/request/v2" -> exchange.reply(200, """{"message":"Dismissed"}""")
                    "/api/notifications/inbox/request/v2/chat" -> exchange.reply(200, """
                        {"conversation":"seeded","turns":[{"mine":false,"text":"The tests need your approval."}]}
                    """.trimIndent())
                    "/api/ai" -> exchange.reply(
                        200,
                        "event: delta\ndata: {\"text\":\"Hello \"}\n\n" +
                            "event: delta\ndata: {\"text\":\"Chief!\"}\n\n" +
                            "event: done\ndata: {\"reply\":\"Hello Chief!\",\"conversation\":\"android-1\"}\n\n",
                        "text/event-stream",
                    )
                    "/api/ai/conversations" ->
                        exchange.reply(200, """{"conversations":[{"id":"seeded","title":"Approval needed"}]}""")
                    "/api/ai/seeded" -> exchange.reply(200, """{"message":"Conversation forgotten"}""")
                    "/api/events/notifications" -> exchange.reply(
                        200,
                        (if (statusStream) "event: status\ndata: " +
                            """{"enabled":true,"statusLine":"Coding · 🖥💡♪ · 💠 21°C","timestamp":"2026-12-02T18:01:00+01:00"}""" +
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
