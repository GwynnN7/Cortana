pragma ComponentBehavior: Bound

import QtQuick
import Quickshell
import Caelestia
import Caelestia.Config
import Caelestia.I18n

// Launcher command (`>cortana ...`) for quick inline LLM asks, desktop service controls,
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

    // Only use the expandable inline AI delegate while in `>cortana ask ...` mode so the
    // regular command/device/sensor list keeps the shell's maxVisibleRows height clamping.
    property bool askMode: false
    property ListView activeList: null

    readonly property Component item: askMode ? askItemComponent : null
    readonly property Component askItemComponent: Component {
        CortanaAskItem {
            launcher: root
        }
    }

    // Persistent sentinel object for `>cortana ask ...` so ScriptModel never destroys and
    // recreates CortanaAskItem on each keystroke, while still exposing onClicked(list) for Enter.
    readonly property var askModelItem: ({
            name: Tr.tr("Ask Cortana"),
            desc: Tr.tr("Type a question and press Enter"),
            icon: "auto_awesome",
            onClicked: list => root.activateAsk(list)
        })

    // Frozen snapshot for the current launcher session
    property var cachedItems: []
    property bool cachedOnline: false

    Component.onCompleted: opened()

    onAskModeChanged: Qt.callLater(ensureCurrentItem)

    function ensureCurrentItem(): void {
        if (activeList && activeList.count > 0 && !activeList.currentItem) {
            activeList.currentIndex = -1;
            activeList.currentIndex = 0;
        }
    }

    function setAskMode(next: bool): void {
        if (root.askMode !== next)
            root.askMode = next;
    }

    function extractAskQuery(fullText: string): string {
        const prefix = `${GlobalConfig.launcher.actionPrefix}cortana`;
        if (!fullText || !fullText.startsWith(prefix))
            return "";
        const rest = fullText.slice(prefix.length).trim();
        if (!/^ask(?:\s|$)/i.test(rest))
            return "";
        return rest.slice(3).trim();
    }

    function activateAsk(list: var): void {
        const query = extractAskQuery(list?.search?.text ?? "");
        if (!query)
            return;

        // Already thinking about this exact question: acknowledge Enter without duplicating the request
        if (query === Cortana.askQuery && Cortana.askBusy) {
            Cortana.pulseAskFeedback();
            return;
        }

        // Answer already displayed for this exact question: copy to clipboard and close
        if (query === Cortana.askQuery && Cortana.askAnswer && !Cortana.askError) {
            Quickshell.execDetached(["wl-copy", Cortana.askAnswer]);
            Toaster.toast(Tr.tr("Answer copied"), "", "content_copy", Toast.Success);
            if (list?.screenState)
                list.screenState.launcher = false;
            return;
        }

        // Submit new question or retry after error (keeps launcher open to show the answer above)
        Cortana.ask(query);
    }

    function opened(): void {
        askMode = false;
        if (!Cortana.askBusy)
            Cortana.clearAsk();

        cachedOnline = Cortana.online;
        const items = [];

        if (Cortana.online) {
            items.push({
                name: Tr.tr("Ask Cortana"),
                desc: Tr.tr("Type a question and see the answer here"),
                icon: "auto_awesome",
                onClicked: list => {
                    list.search.text = `${GlobalConfig.launcher.actionPrefix}cortana ask `;
                    list.search.cursorPosition = list.search.text.length;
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
            desc: Tr.tr("Press Enter to ask and show the answer here"),
            icon: "auto_awesome",
            onClicked: list => {
                Cortana.ask(text);
                list.search.text = `${GlobalConfig.launcher.actionPrefix}cortana ask ${text}`;
                list.search.cursorPosition = list.search.text.length;
            }
        };
    }

    // Reads ONLY cachedItems + search so SSE ticks never invalidate the launcher model
    function results(search: string): var {
        const raw = (search ?? "").trim();
        const low = raw.toLowerCase();

        // Explicit `>cortana ask <question>` mode renders inline above the search bar
        if (low === "ask" || low.startsWith("ask ")) {
            if (!root.askMode)
                Qt.callLater(root.setAskMode, true);
            return [root.askModelItem];
        }

        if (root.askMode)
            Qt.callLater(root.setAskMode, false);

        if (!raw)
            return cachedItems;

        const matched = cachedItems.filter(item => item.name.toLowerCase().includes(low) || item.desc.toLowerCase().includes(low));
        if (cachedOnline)
            return [...matched, makeAskItem(raw)];
        return matched;
    }
}
