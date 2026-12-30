import QtQuick
import Caelestia.Config
import Caelestia.I18n

// Launcher command (`>cortana ...`) for quick one-shot LLM asks, desktop service controls,
// device toggles, house commands, and live sensor snapshots.
//
// Items are snapshotted once in opened() so background SSE sensor updates never rebuild the
// ListView model or reset selection back to the top while browsing.
QtObject {
    id: root

    readonly property string command: "cortana"
    readonly property string name: Tr.tr("Cortana")
    readonly property string icon: "home_iot_device"
    readonly property string description: Tr.tr("Ask Cortana, control service, devices and commands")

    // Frozen snapshot for the current launcher session
    property var cachedItems: []
    property bool cachedOnline: false

    Component.onCompleted: opened()

    function opened(): void {
        cachedOnline = Cortana.online;
        const items = [];

        if (Cortana.online) {
            items.push({
                name: Tr.tr("Ask Cortana"),
                desc: Tr.tr("Send a question to Cortana"),
                icon: "auto_awesome",
                onClicked: list => {
                    list.search.text = `${GlobalConfig.launcher.actionPrefix}cortana ask `;
                }
            });
        }

        items.push({
            name: Tr.tr("Open Cortana dashboard"),
            desc: Cortana.online ? Tr.tr("Kernel online") : Tr.tr("Open web app"),
            icon: "open_in_new",
            onClicked: list => {
                list.screenState.launcher = false;
                Cortana.openDashboard();
            }
        });

        // Desktop background service controls
        const svcState = Cortana.serviceState;
        const svcActive = Cortana.serviceActive;
        items.push({
            name: svcActive ? Tr.tr("Stop desktop service") : Tr.tr("Start desktop service"),
            desc: `cortana-desktop (${svcState})`,
            icon: svcActive ? "stop_circle" : "play_circle",
            onClicked: list => {
                list.screenState.launcher = false;
                Cortana.serviceAction(svcActive ? "stop" : "start");
            }
        });

        items.push({
            name: Tr.tr("Restart desktop service"),
            desc: `cortana-desktop (${svcState})`,
            icon: "restart_alt",
            onClicked: list => {
                list.screenState.launcher = false;
                Cortana.serviceAction("restart");
            }
        });

        // House automation & screen share commands
        if (Cortana.online) {
            items.push({
                name: Cortana.automationEnabled ? Tr.tr("Pause automation") : Tr.tr("Enable automation"),
                desc: Tr.tr("Status: %1").arg(Cortana.automationStatus || Tr.tr("Unknown")),
                icon: "smart_toy",
                onClicked: list => {
                    list.screenState.launcher = false;
                    Cortana.toggleAutomation("Toggle");
                }
            });

            if (Cortana.screenShareAvailable) {
                items.push({
                    name: Cortana.screenSharing ? Tr.tr("Stop screen share") : Tr.tr("Start screen share"),
                    desc: Cortana.screenSharing ? Tr.tr("Screen sharing is active") : Tr.tr("Screen sharing is off"),
                    icon: "screen_share",
                    onClicked: list => {
                        list.screenState.launcher = false;
                        Cortana.toggleScreenShare("toggle");
                    }
                });
            }

            items.push({
                name: Cortana.sleepMode ? Tr.tr("Turn off Sleep mode") : Tr.tr("Turn on Sleep mode"),
                desc: Cortana.sleepMode ? Tr.tr("Sleep mode is active") : Tr.tr("Sleep mode is off"),
                icon: "bedtime",
                onClicked: list => {
                    list.screenState.launcher = false;
                    Cortana.toggleSleepMode("Toggle");
                }
            });

            if (Cortana.hasHolds) {
                items.push({
                    name: Tr.tr("Release automation holds"),
                    desc: Tr.tr("Return manual overrides back to automation"),
                    icon: "lock_open",
                    onClicked: list => {
                        list.screenState.launcher = false;
                        Cortana.releaseHolds();
                    }
                });
            }
        }

        // All devices in saved order (including Computer)
        for (const dev of Cortana.orderedDevices) {
            const on = Cortana.isDeviceOn(dev);
            const stateText = dev.offline ? Tr.tr("Offline") : dev.pulse ? Tr.tr("Pulse") : on ? Tr.tr("On") : Tr.tr("Off");
            const id = dev.device;
            items.push({
                name: dev.name,
                desc: `${Tr.tr("Device")} · ${stateText}`,
                icon: Cortana.materialIcon(dev.icon, "power_settings_new"),
                onClicked: list => {
                    list.screenState.launcher = false;
                    Cortana.toggleDevice(id, "Toggle");
                }
            });
        }

        // Configured sensors in saved order
        for (const s of Cortana.visibleSensors) {
            items.push({
                name: `${s.name}: ${Cortana.formatSensorValue(s)}`,
                desc: `${Tr.tr("Sensor")} · ${s.source ?? ""}`,
                icon: Cortana.materialIcon(s.icon, "sensors"),
                onClicked: list => {
                    list.screenState.launcher = false;
                    Cortana.openDashboard();
                }
            });
        }

        cachedItems = items;
    }

    function makeAskItem(prompt: string): var {
        const text = prompt.trim();
        return {
            name: Tr.tr("Ask Cortana: %1").arg(text),
            desc: Tr.tr("Send a question to Cortana"),
            icon: "auto_awesome",
            onClicked: list => {
                list.screenState.launcher = false;
                Cortana.ask(text);
            }
        };
    }

    // Reads ONLY cachedItems + search so SSE ticks never invalidate the launcher model
    function results(search: string): var {
        const raw = (search ?? "").trim();
        const low = raw.toLowerCase();

        // Explicit `>cortana ask <question>` mode
        if (low === "ask" || low.startsWith("ask ")) {
            const prompt = raw.slice(3).trim();
            if (!prompt) {
                return [{
                        name: Tr.tr("Ask Cortana"),
                        desc: Tr.tr("Send a question to Cortana"),
                        icon: "auto_awesome",
                        onClicked: list => {}
                    }];
            }
            return [makeAskItem(prompt)];
        }

        if (!raw)
            return cachedItems;

        const matched = cachedItems.filter(item => item.name.toLowerCase().includes(low) || item.desc.toLowerCase().includes(low));
        if (cachedOnline)
            return [...matched, makeAskItem(raw)];
        return matched;
    }
}
