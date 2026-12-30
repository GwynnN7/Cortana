pragma ComponentBehavior: Bound

import QtQuick
import QtQuick.Layouts
import Quickshell
import Caelestia.Config
import Caelestia.I18n
import Caelestia.Scheme
import qs.components
import qs.components.controls
import qs.modules.background

// Desktop widget card for Cortana: shows live configured sensors, service status, and (in full
// variant) interactive device toggles and quick commands.
WidgetCard {
    id: root

    readonly property bool full: root.variant === "full"

    readonly property string note: {
        if (!Cortana.installed)
            return Tr.tr("Install the Cortana plugin in Settings → Plugins");
        if (Cortana.connectionState === "unconfigured")
            return Tr.tr("Configure CortanaDesktop (CORTANA_API in your session environment)");
        if (!Cortana.online)
            return Cortana.serviceActive ? Tr.tr("Kernel offline · Desktop agent running") : Tr.tr("Kernel offline · Desktop agent stopped");
        if (Cortana.visibleSensors.length === 0 && (!root.full || Cortana.visibleDevices.length === 0))
            return Tr.tr("No sensors or devices available");
        return "";
    }

    title: Tr.tr("Cortana")
    icon: "home_iot_device"
    padding: Tokens.padding.largeIncreased

    onClicked: Cortana.openDashboard()

    StyledText {
        Layout.fillWidth: true
        visible: root.note !== ""
        text: root.note
        color: Colours.palette.onSurfaceVariant
        font: Tokens.font.body.small
        wrapMode: Text.WordWrap
    }

    // Configured sensors
    GridLayout {
        Layout.fillWidth: true
        visible: Cortana.online && Cortana.visibleSensors.length > 0
        columns: 2
        columnSpacing: Tokens.spacing.small
        rowSpacing: Tokens.spacing.small

        Repeater {
            model: ScriptModel {
                values: Cortana.visibleSensors.slice(0, 4)
            }

            StyledRect {
                id: tile

                required property var modelData

                Layout.fillWidth: true
                implicitHeight: tileRow.implicitHeight + Tokens.padding.small * 2
                radius: Tokens.rounding.large
                color: Colours.tPalette.surfaceContainerHigh
                opacity: tile.modelData.available ? 1 : 0.55

                RowLayout {
                    id: tileRow

                    anchors.fill: parent
                    anchors.margins: Tokens.padding.small
                    spacing: Tokens.spacing.small

                    MaterialIcon {
                        text: Cortana.materialIcon(tile.modelData.icon, "sensors")
                        color: tile.modelData.available ? Colours.palette.primary : Colours.palette.onSurfaceVariant
                        fontStyle: Tokens.font.icon.small
                        fill: 1
                    }

                    ColumnLayout {
                        Layout.fillWidth: true
                        spacing: 0

                        StyledText {
                            Layout.fillWidth: true
                            text: tile.modelData.name
                            color: Colours.palette.onSurfaceVariant
                            font: Tokens.font.label.small
                            elide: Text.ElideRight
                        }

                        StyledText {
                            Layout.fillWidth: true
                            text: Cortana.formatSensorValue(tile.modelData)
                            color: Colours.palette.onSurface
                            font: Tokens.font.body.builders.small.weight(Font.Medium).build()
                            elide: Text.ElideRight
                        }
                    }
                }
            }
        }
    }

    // Interactive devices (full variant)
    GridLayout {
        Layout.fillWidth: true
        visible: root.full && Cortana.online && Cortana.visibleDevices.length > 0
        columns: 2
        columnSpacing: Tokens.spacing.small
        rowSpacing: Tokens.spacing.small

        Repeater {
            model: ScriptModel {
                values: Cortana.visibleDevices.slice(0, 4)
            }

            StyledRect {
                id: devTile

                required property var modelData
                readonly property bool isOn: Cortana.isDeviceOn(devTile.modelData)

                Layout.fillWidth: true
                implicitHeight: devRow.implicitHeight + Tokens.padding.small * 2
                radius: Tokens.rounding.large
                color: devTile.isOn ? Colours.palette.primary : Colours.tPalette.surfaceContainerHigh
                opacity: devTile.modelData.offline ? 0.55 : 1

                StateLayer {
                    radius: devTile.radius
                    color: devTile.isOn ? Colours.palette.onPrimary : Colours.palette.onSurface
                    disabled: devTile.modelData.offline ?? false
                    onClicked: Cortana.toggleDevice(devTile.modelData.device, "Toggle")
                }

                RowLayout {
                    id: devRow

                    anchors.fill: parent
                    anchors.margins: Tokens.padding.small
                    spacing: Tokens.spacing.small

                    MaterialIcon {
                        text: Cortana.materialIcon(devTile.modelData.icon, "power_settings_new")
                        color: devTile.isOn ? Colours.palette.onPrimary : Colours.palette.onSurfaceVariant
                        fontStyle: Tokens.font.icon.small
                        fill: devTile.isOn ? 1 : 0
                    }

                    StyledText {
                        Layout.fillWidth: true
                        text: devTile.modelData.name
                        color: devTile.isOn ? Colours.palette.onPrimary : Colours.palette.onSurface
                        font: Tokens.font.label.medium
                        elide: Text.ElideRight
                    }
                }
            }
        }
    }

    Item {
        Layout.fillHeight: true
    }

    // Bottom status & quick service toggle
    RowLayout {
        Layout.fillWidth: true
        spacing: Tokens.spacing.small

        StyledText {
            Layout.fillWidth: true
            color: Cortana.serviceFailed ? Colours.palette.error : Colours.palette.onSurfaceVariant
            font: Tokens.font.label.small
            elide: Text.ElideRight
            text: {
                const svc = Cortana.serviceActive ? Tr.tr("Agent on") : Tr.tr("Agent off");
                if (!Cortana.online)
                    return svc;
                const auto = Cortana.sleepMode ? Tr.tr("Sleep") : (Cortana.automationStatus || Tr.tr("Auto"));
                return `${svc} · ${auto}`;
            }
        }

        IconButton {
            visible: Cortana.serviceLoaded
            disabled: Cortana.serviceBusy
            type: IconButton.Text
            icon: Cortana.serviceActive ? "stop_circle" : "play_circle"
            onClicked: Cortana.serviceAction(Cortana.serviceActive ? "stop" : "start")
        }
    }
}
