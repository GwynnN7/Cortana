pragma Singleton

import QtQuick
import Quickshell
import Quickshell.Io
import Caelestia
import Caelestia.I18n

// Live bridge to CortanaDesktop via the `cortana` CLI.
// Nothing runs unless Service.qml has marked the plugin installed.
Singleton {
    id: root

    readonly property string script: decodeURIComponent(Qt.resolvedUrl("cortana-bridge.py").toString().slice(7))

    // Driven by Service.qml while the plugin is installed
    property bool installed: false

    // Local CortanaDesktop service state (`cortana service`)
    property string serviceState: "unknown"
    property string serviceSubState: ""
    property bool serviceLoaded: false
    property bool serviceBusy: false
    readonly property bool serviceActive: serviceState === "active"
    readonly property bool serviceFailed: serviceState === "failed"

    // Virtual screen sharing state (`cortana screen`)
    property bool screenSharing: false
    property bool screenShareAvailable: false
    property bool screenShareBusy: false

    // Kernel connection state: "unconfigured" | "connecting" | "connected" | "offline"
    property string connectionState: "connecting"
    property string connectionError: ""
    readonly property bool online: connectionState === "connected"

    // Inline launcher AI ask state
    property int askRequestId: 0
    property int askSubmitSeq: 0
    property double askSubmittedAt: 0
    property string askQuery: ""
    property string askAnswer: ""
    property string askError: ""
    property bool askBusy: false
    property bool askLauncherOpen: false

    // Live CortanaSnapshot data
    property var sensors: []
    property var devices: []
    property var sources: []
    property var automation: ({})
    property var raspberry: []
    property var services: []
    property var notifications: []
    property int unreadNotifications: 0
    property string activeWarning: ""

    readonly property var activeNotifications: (notifications ?? []).filter(n => (n.state ?? "Active").toLowerCase() !== "resolved")
    readonly property var topNotification: {
        const list = activeNotifications;
        if (list.length === 0)
            return null;
        return list.find(n => (n.level ?? "").toLowerCase() === "critical")
            ?? list.find(n => (n.level ?? "").toLowerCase() === "warning")
            ?? list[0];
    }
    readonly property bool hasCriticalUnread: activeNotifications.some(n => !n.readAt && (n.level ?? "").toLowerCase() === "critical")

    // Stable metadata lists (only replaced when ids or names change, so ListEditor drag-reordering
    // is never interrupted by live sensor/device value ticks)
    property var sensorMeta: []
    property var deviceMeta: []

    readonly property var computerSource: sources.find(s => s.id === "computer") ?? null
    readonly property bool agentConnected: (computerSource?.state ?? "").toLowerCase() === "online"

    readonly property bool automationEnabled: automation.enabled ?? false
    readonly property string automationStatus: automation.status ?? ""
    readonly property bool sleepMode: automation.sleepMode ?? false
    readonly property bool hasHolds: automationStatus === "Holding" || (automation.sleepHold ?? false) || (automation.desktopHold ?? false)
    readonly property bool warningActive: automation.warningActive ?? false

    // All sensors / devices sorted according to saved order (new ones appended at the end)
    readonly property var orderedSensors: sortByOrder(sensors, "sensor", CortanaSettings.values.sensorOrder ?? [])
    readonly property var orderedDevices: sortByOrder(devices, "device", CortanaSettings.values.deviceOrder ?? [])
    readonly property var orderedSensorMeta: sortByOrder(sensorMeta, "id", CortanaSettings.values.sensorOrder ?? [])
    readonly property var orderedDeviceMeta: sortByOrder(deviceMeta, "id", CortanaSettings.values.deviceOrder ?? [])

    // Sensors filtered according to user configuration, preserving saved order.
    // Empty selection defaults to available numeric non-computer sensors so boolean flags
    // (like Night/Sleep) do not crowd the summary or popout unless explicitly enabled.
    readonly property var visibleSensors: {
        const picked = CortanaSettings.values.selectedSensors ?? [];
        if (picked.length > 0)
            return orderedSensors.filter(s => picked.includes(s.sensor));
        const numericRoom = orderedSensors.filter(s => s.available && (s.source ?? "").toLowerCase() !== "computer" && !isBooleanSensor(s));
        if (numericRoom.length > 0)
            return numericRoom.slice(0, 6);
        const numericAny = orderedSensors.filter(s => s.available && !isBooleanSensor(s));
        if (numericAny.length > 0)
            return numericAny.slice(0, 6);
        return orderedSensors.filter(s => s.available).slice(0, 6);
    }

    // Devices filtered according to user configuration, preserving saved order (empty = all devices)
    readonly property var visibleDevices: {
        const picked = CortanaSettings.values.selectedDevices ?? [];
        if (picked.length > 0)
            return orderedDevices.filter(d => picked.includes(d.device));
        return orderedDevices;
    }

    // Primary sensor summary for the notch bubble (prefers numeric readings; labels booleans)
    readonly property string primarySensorSummary: {
        const avail = visibleSensors.filter(s => s.available);
        const numeric = avail.filter(s => !isBooleanSensor(s)).slice(0, 2);
        if (numeric.length > 0)
            return numeric.map(s => formatSensorValue(s)).join(" · ");
        const fallback = avail.slice(0, 2);
        if (fallback.length === 0)
            return "";
        return fallback.map(s => `${s.name}: ${formatSensorValue(s)}`).join(" · ");
    }

    readonly property bool shown: root.installed && CortanaSettings.values.showBarIcon
    readonly property bool urgent: root.installed && (root.warningActive || root.hasCriticalUnread)

    function sortByOrder(items: var, idKey: string, order: var): var {
        if (!items || items.length === 0)
            return [];
        if (!order || order.length === 0)
            return items;
        const rank = {};
        for (let i = 0; i < order.length; i++)
            rank[order[i]] = i;
        return [...items].sort((a, b) => {
            const ra = rank[a[idKey]];
            const rb = rank[b[idKey]];
            if (ra !== undefined && rb !== undefined)
                return ra - rb;
            if (ra !== undefined)
                return -1;
            if (rb !== undefined)
                return 1;
            return 0;
        });
    }

    function send(payload: var): void {
        if (!bridge.running)
            return;
        bridge.write(JSON.stringify(payload) + "\n");
    }

    function refresh(): void {
        send({
            cmd: "refresh"
        });
    }

    function serviceAction(action: string): void {
        serviceBusy = true;
        send({
            cmd: "service",
            action: action
        });
    }

    function toggleScreenShare(action: string): void {
        screenShareBusy = true;
        send({
            cmd: "screen",
            action: action || "toggle"
        });
    }

    function toggleDevice(deviceId: string, action: string): void {
        send({
            cmd: "toggle_device",
            device: deviceId,
            action: action || "Toggle"
        });
    }

    function toggleAutomation(action: string): void {
        send({
            cmd: "automation",
            action: action || "Toggle"
        });
    }

    function toggleSleepMode(action: string): void {
        send({
            cmd: "sleep_mode",
            action: action || "Toggle"
        });
    }

    function releaseHolds(): void {
        send({
            cmd: "release_holds"
        });
    }

    function dismissNotification(id: string, version: string): void {
        if (!id || !version)
            return;
        send({
            cmd: "dismiss_notification",
            id: id,
            version: version
        });
    }

    function markAllNotificationsRead(): void {
        send({
            cmd: "read_all_notifications"
        });
    }

    function pulseAskFeedback(): void {
        root.askSubmittedAt = Date.now();
        root.askSubmitSeq++;
    }

    function clearAsk(): void {
        root.askRequestId++;
        root.askQuery = "";
        root.askAnswer = "";
        root.askError = "";
        root.askBusy = false;
    }

    function ask(message: string): void {
        const text = (message ?? "").trim();
        if (!text)
            return;

        const id = ++root.askRequestId;
        root.askQuery = text;
        root.askAnswer = "";
        root.askError = "";
        root.pulseAskFeedback();

        if (!root.online) {
            root.askBusy = false;
            root.askError = root.connectionError || Tr.tr("Cortana Kernel is offline");
            return;
        }

        root.askBusy = true;
        send({
            cmd: "ask",
            id: id,
            message: text,
            notify: false
        });
    }

    function openDashboard(): void {
        send({
            cmd: "open"
        });
    }

    function isSensorSelected(sensorId: string): bool {
        return (CortanaSettings.values.selectedSensors ?? []).includes(sensorId);
    }

    function setSensorSelected(sensorId: string, selected: bool): void {
        const cur = Array.from(CortanaSettings.values.selectedSensors ?? []);
        const idx = cur.indexOf(sensorId);
        if (selected && idx < 0)
            cur.push(sensorId);
        else if (!selected && idx >= 0)
            cur.splice(idx, 1);
        CortanaSettings.values.selectedSensors = cur;
    }

    function moveSensor(from: int, to: int): void {
        const ids = orderedSensorMeta.map(m => m.id);
        if (from < 0 || to < 0 || from >= ids.length || to >= ids.length || from === to)
            return;
        const [moved] = ids.splice(from, 1);
        ids.splice(to, 0, moved);
        CortanaSettings.values.sensorOrder = ids;
    }

    function isDeviceSelected(deviceId: string): bool {
        return (CortanaSettings.values.selectedDevices ?? []).includes(deviceId);
    }

    function setDeviceSelected(deviceId: string, selected: bool): void {
        const cur = Array.from(CortanaSettings.values.selectedDevices ?? []);
        const idx = cur.indexOf(deviceId);
        if (selected && idx < 0)
            cur.push(deviceId);
        else if (!selected && idx >= 0)
            cur.splice(idx, 1);
        CortanaSettings.values.selectedDevices = cur;
    }

    function moveDevice(from: int, to: int): void {
        const ids = orderedDeviceMeta.map(m => m.id);
        if (from < 0 || to < 0 || from >= ids.length || to >= ids.length || from === to)
            return;
        const [moved] = ids.splice(from, 1);
        ids.splice(to, 0, moved);
        CortanaSettings.values.deviceOrder = ids;
    }

    function isDeviceOn(dev: var): bool {
        return (dev?.state ?? "").toLowerCase() === "on";
    }

    function isBooleanSensor(s: var): bool {
        if (!s)
            return false;
        if ((s.kind ?? "").toLowerCase() === "boolean")
            return true;
        const low = String(s.value ?? "").trim().toLowerCase();
        return low === "true" || low === "false";
    }

    function formatSensorValue(s: var): string {
        if (!s || !s.available)
            return Tr.tr("Offline");
        const val = String(s.value ?? "").trim();
        const low = val.toLowerCase();
        if (isBooleanSensor(s))
            return (low === "true" || low === "1" || low === "on") ? Tr.tr("On") : Tr.tr("Off");
        const unit = String(s.unit ?? "").trim();
        if (!unit)
            return val;
        // Attach symbol units directly (63%, 22°C), add a space before word units (48 lux, 867 ppm)
        const tight = unit.startsWith("%") || unit.startsWith("°");
        return tight ? `${val}${unit}` : `${val} ${unit}`;
    }

    function materialIcon(token: string, fallback: string): string {
        const raw = (token ?? "").trim().toLowerCase();
        const id = raw.startsWith("icon:") ? raw.slice(5) : raw;
        const map = {
            "cpu": "memory",
            "cpu-temp": "thermostat",
            "gpu": "sports_esports",
            "gpu-temp": "thermostat",
            "vram": "sports_esports",
            "ram": "memory",
            "disk": "hard_drive",
            "power": "bolt",
            "raspberry": "dns",
            "thermo": "thermostat",
            "drop": "water_drop",
            "sun": "light_mode",
            "moon": "dark_mode",
            "co2": "co2",
            "tvoc": "air",
            "motion": "sensors",
            "air-alert": "air",
            "flask": "science",
            "germ": "warning",
            "lamp": "lightbulb",
            "leds": "flare",
            "computer": "desktop_windows",
            "charger": "power",
            "plug": "power",
            "stereo": "speaker",
            "guitar-amp": "speaker",
            "equalizer": "equalizer",
            "amp": "music_note",
            "switch": "power_settings_new",
            "presence": "directions_walk",
            "away": "person_off",
            "activity": "mouse",
            "gaming": "sports_esports",
            "fullscreen": "fullscreen",
            "window": "web_asset",
            "lock": "lock",
            "unlock": "lock_open",
            "bed": "bedtime",
            "eye": "visibility",
            "robot": "smart_toy",
            "bell": "notifications",
            "kernel": "neurology",
            "telegram": "send",
            "discord": "chat",
            "web": "public"
        };
        return map[id] ?? fallback;
    }

    function _syncMeta(nextSensors: var, nextDevices: var): void {
        const sm = nextSensors.map(s => ({
                id: s.sensor,
                name: s.name ?? s.sensor,
                source: s.source ?? ""
            }));
        if (JSON.stringify(sm) !== JSON.stringify(root.sensorMeta))
            root.sensorMeta = sm;

        const dm = nextDevices.map(d => ({
                id: d.device,
                name: d.name ?? d.device
            }));
        if (JSON.stringify(dm) !== JSON.stringify(root.deviceMeta))
            root.deviceMeta = dm;
    }

    function _handle(line: string): void {
        let msg;
        try {
            msg = JSON.parse(line);
        } catch (e) {
            return;
        }
        if (msg.event === "service") {
            root.serviceState = msg.state ?? "unknown";
            root.serviceSubState = msg.subState ?? "";
            root.serviceLoaded = msg.loaded ?? false;
            root.serviceBusy = false;
        } else if (msg.event === "screen") {
            root.screenShareAvailable = !!msg.available;
            root.screenSharing = !!msg.active;
            root.screenShareBusy = false;
        } else if (msg.event === "connection") {
            root.connectionState = msg.state ?? "offline";
            root.connectionError = msg.error ?? "";
        } else if (msg.event === "snapshot" && msg.data) {
            const nextSensors = msg.data.sensors ?? [];
            const nextDevices = msg.data.devices ?? [];
            root.sensors = nextSensors;
            root.devices = nextDevices;
            root.sources = msg.data.sources ?? [];
            root.automation = msg.data.automation ?? {};
            root.raspberry = msg.data.raspberry ?? [];
            root.services = msg.data.services ?? [];
            root.unreadNotifications = Number(msg.data.unreadNotifications ?? 0);
            root.activeWarning = String(msg.data.activeWarning ?? "");
            root._syncMeta(nextSensors, nextDevices);
        } else if (msg.event === "notifications") {
            root.notifications = Array.isArray(msg.entries) ? msg.entries : [];
            root.unreadNotifications = root.activeNotifications.filter(n => !n.readAt).length;
        } else if (msg.event === "askChunk") {
            if (msg.id !== undefined && msg.id !== null && msg.id !== root.askRequestId)
                return;
            if (root.askBusy)
                root.askAnswer = String(msg.text ?? "");
        } else if (msg.event === "askResult") {
            if (msg.id !== undefined && msg.id !== null && msg.id !== root.askRequestId)
                return;
            root.askBusy = false;
            if (msg.ok) {
                const reply = String(msg.reply ?? "").trim();
                root.askAnswer = reply;
                root.askError = reply ? "" : Tr.tr("Cortana returned no answer");
                // If the launcher was closed while waiting, deliver the reply as a notification
                if (!root.askLauncherOpen && reply) {
                    send({
                        cmd: "notify",
                        title: "Cortana",
                        message: reply
                    });
                }
            } else {
                root.askAnswer = "";
                root.askError = msg.error || Tr.tr("Request failed");
                if (!root.askLauncherOpen)
                    Toaster.toast(Tr.tr("Cortana ask failed"), root.askError, "error", Toast.Error);
            }
        } else if (msg.event === "actionResult") {
            const act = String(msg.action ?? "");
            if (act.startsWith("service:"))
                root.serviceBusy = false;
            else if (act.startsWith("screen:"))
                root.screenShareBusy = false;
            if (!msg.ok && msg.message)
                Toaster.toast(Tr.tr("Cortana action failed"), msg.message, "error", Toast.Error);
        }
    }

    onInstalledChanged: {
        bridge.running = installed;
        if (!installed) {
            restartTimer.stop();
            serviceBusy = false;
            screenSharing = false;
            screenShareAvailable = false;
            screenShareBusy = false;
            connectionState = "offline";
            sensors = [];
            devices = [];
            sources = [];
            automation = {};
            sensorMeta = [];
            deviceMeta = [];
            notifications = [];
            unreadNotifications = 0;
            activeWarning = "";
            clearAsk();
            askLauncherOpen = false;
        }
    }

    Process {
        id: bridge

        running: false
        stdinEnabled: true
        command: ["python3", "-u", root.script]

        Component.onCompleted: {
            if (root.installed)
                running = true;
        }

        onRunningChanged: {
            if (!running) {
                root.serviceBusy = false;
                root.screenShareBusy = false;
            }
        }

        stdout: SplitParser {
            onRead: data => root._handle(data)
        }

        onExited: code => {
            if (root.installed && code !== 0)
                restartTimer.restart();
        }
    }

    Timer {
        id: restartTimer

        interval: 4000
        onTriggered: {
            if (root.installed && !bridge.running)
                bridge.running = true;
        }
    }
}
