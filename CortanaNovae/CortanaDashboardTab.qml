pragma ComponentBehavior: Bound

import QtQuick
import QtQuick.Layouts
import Quickshell
import Caelestia.Config
import Caelestia.I18n
import Caelestia.Scheme
import qs.components
import qs.components.controls

// Full Cortana control center inside Caelestia's Dashboard.
Item {
    id: root

    property bool current: false

    implicitWidth: Math.max(840, layout.implicitWidth)
    implicitHeight: layout.implicitHeight

    onCurrentChanged: {
        if (current)
            Cortana.refresh();
    }

    ColumnLayout {
        id: layout

        anchors.left: parent.left
        anchors.right: parent.right
        spacing: Tokens.spacing.medium

        // Top header bar: title + status on left, desktop service & open-web controls on right
        RowLayout {
            Layout.fillWidth: true
            Layout.leftMargin: Tokens.padding.small
            Layout.rightMargin: Tokens.padding.small
            spacing: Tokens.spacing.medium

            RowLayout {
                Layout.fillWidth: true
                spacing: Tokens.spacing.small

                StyledText {
                    text: Tr.tr("Cortana")
                    font: Tokens.font.body.builders.large.size(26).weight(Font.DemiBold).build()
                    color: Colours.palette.onSurface
                }

                StyledRect {
                    implicitWidth: kernelBadge.implicitWidth + Tokens.padding.medium * 2
                    implicitHeight: kernelBadge.implicitHeight + Tokens.padding.extraSmall * 2
                    radius: Tokens.rounding.full
                    color: Cortana.online ? Colours.palette.primaryContainer : Colours.palette.surfaceContainerHighest

                    StyledText {
                        id: kernelBadge

                        anchors.centerIn: parent
                        text: Cortana.online ? Tr.tr("Online") : Cortana.connectionState === "unconfigured" ? Tr.tr("Unconfigured") : Tr.tr("Offline")
                        color: Cortana.online ? Colours.palette.onPrimaryContainer : Colours.palette.onSurfaceVariant
                        font: Tokens.font.label.small
                    }
                }

                Item {
                    Layout.fillWidth: true
                }
            }

            // Compact desktop service control pill
            StyledRect {
                visible: Cortana.serviceLoaded
                implicitWidth: svcControls.implicitWidth + Tokens.padding.medium * 2
                implicitHeight: svcControls.implicitHeight + Tokens.padding.small * 2
                radius: Tokens.rounding.full
                color: Colours.tPalette.surfaceContainer

                RowLayout {
                    id: svcControls

                    anchors.centerIn: parent
                    spacing: Tokens.spacing.small

                    MaterialIcon {
                        text: Cortana.serviceFailed ? "error" : Cortana.serviceActive ? "memory" : "power_off"
                        color: Cortana.serviceFailed ? Colours.palette.error : Cortana.serviceActive ? Colours.palette.primary : Colours.palette.onSurfaceVariant
                        fontStyle: Tokens.font.icon.small
                        fill: Cortana.serviceActive ? 1 : 0
                    }

                    StyledText {
                        text: Cortana.serviceBusy ? Tr.tr("Updating…") : Cortana.serviceActive ? Tr.tr("Agent on") : Tr.tr("Agent off")
                        color: Colours.palette.onSurface
                        font: Tokens.font.label.medium
                    }

                    IconButton {
                        type: IconButton.Tonal
                        disabled: Cortana.serviceBusy
                        icon: Cortana.serviceActive ? "stop" : "play_arrow"
                        padding: Tokens.padding.extraSmall
                        font: Tokens.font.icon.small
                        onClicked: Cortana.serviceAction(Cortana.serviceActive ? "stop" : "start")
                    }

                    IconButton {
                        type: IconButton.Text
                        disabled: Cortana.serviceBusy
                        icon: "restart_alt"
                        padding: Tokens.padding.extraSmall
                        font: Tokens.font.icon.small
                        onClicked: Cortana.serviceAction("restart")
                    }
                }
            }

            IconButton {
                type: IconButton.Tonal
                icon: "refresh"
                onClicked: Cortana.refresh()
            }

            IconTextButton {
                type: IconTextButton.Tonal
                icon: "open_in_new"
                text: Tr.tr("Web app")
                onClicked: Cortana.openDashboard()
            }
        }

        // Quick commands strip
        RowLayout {
            Layout.fillWidth: true
            spacing: Tokens.spacing.small
            visible: Cortana.online

            CommandTile {
                icon: "smart_toy"
                title: Tr.tr("Automation")
                subtitle: Cortana.automationStatus || (Cortana.automationEnabled ? Tr.tr("On") : Tr.tr("Off"))
                active: Cortana.automationEnabled
                onTriggered: Cortana.toggleAutomation("Toggle")
            }

            CommandTile {
                icon: "screen_share"
                title: Tr.tr("Screen share")
                subtitle: Cortana.screenShareBusy ? Tr.tr("Updating…") : !Cortana.screenShareAvailable ? Tr.tr("Agent stopped") : Cortana.screenSharing ? Tr.tr("On") : Tr.tr("Off")
                active: Cortana.screenSharing
                disabled: Cortana.screenShareBusy || !Cortana.screenShareAvailable
                onTriggered: Cortana.toggleScreenShare("toggle")
            }

            CommandTile {
                icon: "bedtime"
                title: Tr.tr("Sleep mode")
                subtitle: Cortana.sleepMode ? Tr.tr("Active") : Tr.tr("Off")
                active: Cortana.sleepMode
                onTriggered: Cortana.toggleSleepMode("Toggle")
            }

            CommandTile {
                visible: Cortana.hasHolds
                icon: "lock_open"
                title: Tr.tr("Release holds")
                subtitle: Tr.tr("Return to auto")
                active: false
                onTriggered: Cortana.releaseHolds()
            }
        }

        // Main two-column area: Sensors (left) & Devices (right)
        RowLayout {
            Layout.fillWidth: true
            visible: Cortana.online
            spacing: Tokens.spacing.medium

            // Sensors panel
            StyledRect {
                Layout.fillWidth: true
                Layout.fillHeight: true
                Layout.preferredWidth: 1
                Layout.alignment: Qt.AlignTop
                implicitHeight: sensorsPanelLayout.implicitHeight + Tokens.padding.large * 2
                radius: Tokens.rounding.extraLarge
                color: Colours.tPalette.surfaceContainer

                ColumnLayout {
                    id: sensorsPanelLayout

                    anchors.left: parent.left
                    anchors.right: parent.right
                    anchors.top: parent.top
                    anchors.margins: Tokens.padding.large
                    spacing: Tokens.spacing.medium

                    RowLayout {
                        Layout.fillWidth: true
                        spacing: Tokens.spacing.small

                        MaterialIcon {
                            text: "sensors"
                            color: Colours.palette.primary
                            fontStyle: Tokens.font.icon.medium
                            fill: 1
                        }

                        StyledText {
                            Layout.fillWidth: true
                            text: Tr.tr("Sensors")
                            font: Tokens.font.title.small
                            color: Colours.palette.onSurface
                        }
                    }

                    StyledText {
                        Layout.fillWidth: true
                        visible: Cortana.visibleSensors.length === 0
                        text: Tr.tr("No sensors available")
                        color: Colours.palette.onSurfaceVariant
                        font: Tokens.font.body.small
                    }

                    GridLayout {
                        Layout.fillWidth: true
                        visible: Cortana.visibleSensors.length > 0
                        columns: 2
                        columnSpacing: Tokens.spacing.small
                        rowSpacing: Tokens.spacing.small

                        Repeater {
                            model: ScriptModel {
                                values: Cortana.visibleSensors
                            }

                            StyledRect {
                                id: sensorCard

                                required property var modelData

                                Layout.fillWidth: true
                                implicitHeight: sensorInner.implicitHeight + Tokens.padding.medium * 2
                                radius: Tokens.rounding.large
                                color: Colours.tPalette.surfaceContainerHigh
                                opacity: sensorCard.modelData.available ? 1 : 0.55

                                RowLayout {
                                    id: sensorInner

                                    anchors.fill: parent
                                    anchors.margins: Tokens.padding.medium
                                    spacing: Tokens.spacing.small

                                    StyledRect {
                                        implicitWidth: 34
                                        implicitHeight: 34
                                        radius: Tokens.rounding.full
                                        color: sensorCard.modelData.available ? Qt.alpha(Colours.palette.primary, 0.14) : Colours.palette.surfaceContainerHighest

                                        MaterialIcon {
                                            anchors.centerIn: parent
                                            text: Cortana.materialIcon(sensorCard.modelData.icon, "sensors")
                                            color: sensorCard.modelData.available ? Colours.palette.primary : Colours.palette.onSurfaceVariant
                                            fontStyle: Tokens.font.icon.small
                                            fill: 1
                                        }
                                    }

                                    ColumnLayout {
                                        Layout.fillWidth: true
                                        spacing: 0

                                        StyledText {
                                            Layout.fillWidth: true
                                            text: sensorCard.modelData.name
                                            color: Colours.palette.onSurfaceVariant
                                            font: Tokens.font.label.small
                                            elide: Text.ElideRight
                                        }

                                        StyledText {
                                            Layout.fillWidth: true
                                            text: Cortana.formatSensorValue(sensorCard.modelData)
                                            color: Colours.palette.onSurface
                                            font: Tokens.font.title.builders.small.weight(Font.DemiBold).build()
                                            elide: Text.ElideRight
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Devices panel
            StyledRect {
                Layout.fillWidth: true
                Layout.fillHeight: true
                Layout.preferredWidth: 1
                Layout.alignment: Qt.AlignTop
                implicitHeight: devicesPanelLayout.implicitHeight + Tokens.padding.large * 2
                radius: Tokens.rounding.extraLarge
                color: Colours.tPalette.surfaceContainer

                ColumnLayout {
                    id: devicesPanelLayout

                    anchors.left: parent.left
                    anchors.right: parent.right
                    anchors.top: parent.top
                    anchors.margins: Tokens.padding.large
                    spacing: Tokens.spacing.medium

                    RowLayout {
                        Layout.fillWidth: true
                        spacing: Tokens.spacing.small

                        MaterialIcon {
                            text: "devices"
                            color: Colours.palette.primary
                            fontStyle: Tokens.font.icon.medium
                            fill: 1
                        }

                        StyledText {
                            Layout.fillWidth: true
                            text: Tr.tr("Devices")
                            font: Tokens.font.title.small
                            color: Colours.palette.onSurface
                        }
                    }

                    StyledText {
                        Layout.fillWidth: true
                        visible: Cortana.visibleDevices.length === 0
                        text: Tr.tr("No devices available")
                        color: Colours.palette.onSurfaceVariant
                        font: Tokens.font.body.small
                    }

                    GridLayout {
                        Layout.fillWidth: true
                        visible: Cortana.visibleDevices.length > 0
                        columns: 2
                        columnSpacing: Tokens.spacing.small
                        rowSpacing: Tokens.spacing.small

                        Repeater {
                            model: ScriptModel {
                                values: Cortana.visibleDevices
                            }

                            StyledRect {
                                id: deviceCard

                                required property var modelData
                                readonly property bool isOn: Cortana.isDeviceOn(deviceCard.modelData)

                                Layout.fillWidth: true
                                implicitHeight: devInner.implicitHeight + Tokens.padding.medium * 2
                                radius: Tokens.rounding.large
                                color: deviceCard.isOn ? Colours.palette.primary : Colours.tPalette.surfaceContainerHigh
                                opacity: deviceCard.modelData.offline ? 0.55 : 1

                                StateLayer {
                                    radius: deviceCard.radius
                                    color: deviceCard.isOn ? Colours.palette.onPrimary : Colours.palette.onSurface
                                    disabled: deviceCard.modelData.offline ?? false
                                    onClicked: Cortana.toggleDevice(deviceCard.modelData.device, "Toggle")
                                }

                                RowLayout {
                                    id: devInner

                                    anchors.fill: parent
                                    anchors.margins: Tokens.padding.medium
                                    spacing: Tokens.spacing.small

                                    StyledRect {
                                        implicitWidth: 34
                                        implicitHeight: 34
                                        radius: Tokens.rounding.full
                                        color: deviceCard.isOn ? Qt.alpha(Colours.palette.onPrimary, 0.14) : Colours.palette.surfaceContainerHighest

                                        MaterialIcon {
                                            anchors.centerIn: parent
                                            text: Cortana.materialIcon(deviceCard.modelData.icon, "power_settings_new")
                                            color: deviceCard.isOn ? Colours.palette.onPrimary : Colours.palette.onSurfaceVariant
                                            fontStyle: Tokens.font.icon.small
                                            fill: deviceCard.isOn ? 1 : 0
                                        }
                                    }

                                    ColumnLayout {
                                        Layout.fillWidth: true
                                        spacing: 0

                                        StyledText {
                                            Layout.fillWidth: true
                                            text: deviceCard.modelData.name
                                            color: deviceCard.isOn ? Colours.palette.onPrimary : Colours.palette.onSurface
                                            font: Tokens.font.label.large
                                            elide: Text.ElideRight
                                        }

                                        StyledText {
                                            Layout.fillWidth: true
                                            color: deviceCard.isOn ? Qt.alpha(Colours.palette.onPrimary, 0.8) : Colours.palette.onSurfaceVariant
                                            font: Tokens.font.label.small
                                            elide: Text.ElideRight
                                            text: {
                                                if (deviceCard.modelData.offline)
                                                    return Tr.tr("Offline");
                                                if (deviceCard.modelData.statusDetail)
                                                    return deviceCard.modelData.statusDetail;
                                                if (deviceCard.modelData.pulse)
                                                    return Tr.tr("Pulse");
                                                return deviceCard.isOn ? Tr.tr("On") : Tr.tr("Off");
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    component CommandTile: StyledRect {
        id: tile

        property string icon
        property string title
        property string subtitle
        property bool active: false
        property bool disabled: false

        signal triggered

        Layout.fillWidth: true
        implicitHeight: tileRow.implicitHeight + Tokens.padding.medium * 2
        radius: Tokens.rounding.large
        color: tile.active ? Colours.palette.primary : Colours.tPalette.surfaceContainer
        opacity: tile.disabled ? 0.55 : 1

        StateLayer {
            radius: tile.radius
            color: tile.active ? Colours.palette.onPrimary : Colours.palette.onSurface
            disabled: tile.disabled
            onClicked: tile.triggered()
        }

        RowLayout {
            id: tileRow

            anchors.fill: parent
            anchors.margins: Tokens.padding.medium
            spacing: Tokens.spacing.small

            MaterialIcon {
                text: tile.icon
                color: tile.active ? Colours.palette.onPrimary : Colours.palette.primary
                fontStyle: Tokens.font.icon.medium
                fill: tile.active ? 1 : 0
            }

            ColumnLayout {
                Layout.fillWidth: true
                spacing: 0

                StyledText {
                    Layout.fillWidth: true
                    text: tile.title
                    color: tile.active ? Colours.palette.onPrimary : Colours.palette.onSurface
                    font: Tokens.font.label.large
                    elide: Text.ElideRight
                }

                StyledText {
                    Layout.fillWidth: true
                    text: tile.subtitle
                    color: tile.active ? Qt.alpha(Colours.palette.onPrimary, 0.8) : Colours.palette.onSurfaceVariant
                    font: Tokens.font.label.small
                    elide: Text.ElideRight
                }
            }
        }
    }
}
