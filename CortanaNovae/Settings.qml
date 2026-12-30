pragma ComponentBehavior: Bound

import QtQuick
import QtQuick.Layouts
import Caelestia.Config
import Caelestia.I18n
import Caelestia.Scheme
import qs.components
import qs.modules.nexus.common

// Status, desktop service controls, and drag-to-reorder sensor/device selection in Nexus → Plugins
ColumnLayout {
    id: root

    readonly property string headline: {
        if (Cortana.serviceFailed)
            return Tr.tr("Desktop service failed");
        if (Cortana.online && Cortana.serviceActive)
            return Cortana.agentConnected ? Tr.tr("Online · Desktop agent connected") : Tr.tr("Online · Agent running");
        if (Cortana.online)
            return Tr.tr("Kernel online · Desktop agent stopped");
        if (Cortana.connectionState === "unconfigured")
            return Tr.tr("Kernel API not configured");
        if (Cortana.connectionState === "connecting")
            return Tr.tr("Connecting to Kernel…");
        return Tr.tr("Kernel offline");
    }

    readonly property string explanation: {
        if (Cortana.connectionState === "unconfigured")
            return Tr.tr("Configure CORTANA_API and CORTANA_API_KEY in your session environment for CortanaDesktop.");
        if (!Cortana.online)
            return Cortana.connectionError || Tr.tr("Could not reach Cortana Kernel. Retrying automatically.");
        if (!Cortana.serviceLoaded)
            return Tr.tr("Kernel is reachable, but cortana-desktop is not installed as a systemd user unit.");
        return Tr.tr("%1 sensors and %2 devices available via CortanaDesktop.").arg(Cortana.sensors.length).arg(Cortana.devices.length);
    }

    readonly property color statusColour: {
        if (Cortana.serviceFailed || Cortana.connectionState === "unconfigured" || Cortana.connectionState === "offline")
            return Colours.palette.error;
        if (Cortana.online && Cortana.serviceActive)
            return Colours.palette.tertiary;
        return Colours.palette.primary;
    }

    readonly property string statusIcon: {
        if (Cortana.serviceFailed || Cortana.connectionState === "unconfigured" || Cortana.connectionState === "offline")
            return "error";
        if (Cortana.online && Cortana.serviceActive)
            return "check_circle";
        return "home_iot_device";
    }

    spacing: Tokens.spacing.extraSmall / 2

    SectionHeader {
        text: Tr.tr("Status")
    }

    PluginStatus {
        first: true
        last: false
        icon: root.statusIcon
        colour: root.statusColour
        headline: root.headline
        text: root.explanation
    }

    RowButton {
        visible: Cortana.serviceLoaded
        disabled: Cortana.serviceBusy
        icon: Cortana.serviceActive ? "stop_circle" : "play_circle"
        text: Cortana.serviceActive ? Tr.tr("Stop desktop service") : Tr.tr("Start desktop service")
        subtext: `cortana-desktop (${Cortana.serviceState})`
        onClicked: Cortana.serviceAction(Cortana.serviceActive ? "stop" : "start")
    }

    RowButton {
        visible: Cortana.serviceLoaded
        disabled: Cortana.serviceBusy
        icon: "restart_alt"
        text: Tr.tr("Restart desktop service")
        subtext: Tr.tr("Rebuilds or restarts the background CortanaDesktop agent")
        onClicked: Cortana.serviceAction("restart")
    }

    RowButton {
        last: true
        icon: "open_in_new"
        text: Tr.tr("Open Cortana dashboard")
        subtext: Tr.tr("Opens the Cortana web app")
        onClicked: Cortana.openDashboard()
    }

    SectionHeader {
        visible: Cortana.orderedSensorMeta.length > 0
        text: Tr.tr("Sensors")
    }

    StyledText {
        Layout.fillWidth: true
        Layout.leftMargin: Tokens.padding.largeIncreased
        Layout.rightMargin: Tokens.padding.largeIncreased
        Layout.bottomMargin: Tokens.spacing.extraSmall
        visible: Cortana.orderedSensorMeta.length > 0
        wrapMode: Text.Wrap
        color: Colours.palette.outline
        font: Tokens.font.label.small
        text: (CortanaSettings.values.selectedSensors ?? []).length === 0 ? Tr.tr("Drag to reorder. With none toggled, up to 6 numeric room sensors are shown automatically.") : Tr.tr("Drag to reorder. Showing %1 selected sensors in the dashboard tab, popout and desktop widget.").arg((CortanaSettings.values.selectedSensors ?? []).length)
    }

    ListEditor {
        z: 2
        first: true
        last: true
        removable: false
        visible: Cortana.orderedSensorMeta.length > 0
        values: Cortana.orderedSensorMeta

        function labelFor(item: var): string {
            return item.source ? `${item.name} · ${item.source}` : item.name;
        }

        function toggledFor(item: var): bool {
            return (CortanaSettings.values.selectedSensors ?? []).includes(item.id);
        }

        onItemMoved: (from, to) => Cortana.moveSensor(from, to)
        onItemToggled: (index, checked) => {
            const item = Cortana.orderedSensorMeta[index];
            if (item)
                Cortana.setSensorSelected(item.id, checked);
        }
    }

    SectionHeader {
        visible: Cortana.orderedDeviceMeta.length > 0
        text: Tr.tr("Devices")
    }

    StyledText {
        Layout.fillWidth: true
        Layout.leftMargin: Tokens.padding.largeIncreased
        Layout.rightMargin: Tokens.padding.largeIncreased
        Layout.bottomMargin: Tokens.spacing.extraSmall
        visible: Cortana.orderedDeviceMeta.length > 0
        wrapMode: Text.Wrap
        color: Colours.palette.outline
        font: Tokens.font.label.small
        text: (CortanaSettings.values.selectedDevices ?? []).length === 0 ? Tr.tr("Drag to reorder. With none toggled, all devices are shown.") : Tr.tr("Drag to reorder. Showing %1 selected devices in the dashboard tab, popout and desktop widget.").arg((CortanaSettings.values.selectedDevices ?? []).length)
    }

    ListEditor {
        z: 1
        first: true
        last: true
        removable: false
        visible: Cortana.orderedDeviceMeta.length > 0
        values: Cortana.orderedDeviceMeta

        function labelFor(item: var): string {
            return item.name;
        }

        function toggledFor(item: var): bool {
            return (CortanaSettings.values.selectedDevices ?? []).includes(item.id);
        }

        onItemMoved: (from, to) => Cortana.moveDevice(from, to)
        onItemToggled: (index, checked) => {
            const item = Cortana.orderedDeviceMeta[index];
            if (item)
                Cortana.setDeviceSelected(item.id, checked);
        }
    }

    SectionHeader {
        text: Tr.tr("Settings")
    }

    ToggleRow {
        first: true
        text: Tr.tr("Show dashboard tab")
        subtext: Tr.tr("Add a full Cortana tab to the shell dashboard")
        checked: CortanaSettings.values.showDashboardTab
        onToggled: CortanaSettings.values.showDashboardTab = checked
    }

    ToggleRow {
        text: Tr.tr("Show taskbar icon")
        subtext: Tr.tr("Display Cortana status and popout in the taskbar and notch")
        checked: CortanaSettings.values.showBarIcon
        onToggled: CortanaSettings.values.showBarIcon = checked
    }

    ToggleRow {
        last: true
        text: Tr.tr("Show devices in taskbar popout")
        subtext: Tr.tr("Include quick device switches in the hover popout in addition to the dashboard tab")
        checked: CortanaSettings.values.showDevicesInPopout
        onToggled: CortanaSettings.values.showDevicesInPopout = checked
    }
}
