pragma ComponentBehavior: Bound

import QtQuick
import QtQuick.Layouts
import Quickshell
import Caelestia.Config
import Caelestia.I18n
import Caelestia.Scheme
import qs.components
import qs.components.controls

// Compact hover popout for the Cortana taskbar icon. Full sensor & device grids live in the
// Cortana dashboard tab.
Item {
    id: root

    readonly property var popoutSensors: Cortana.visibleSensors.slice(0, 4)
    readonly property var popoutDevices: CortanaSettings.values.showDevicesInPopout ? ((CortanaSettings.values.selectedDevices ?? []).length > 0 ? Cortana.visibleDevices : Cortana.visibleDevices.slice(0, 4)) : []

    implicitWidth: 340
    implicitHeight: layout.implicitHeight

    ColumnLayout {
        id: layout

        anchors.left: parent.left
        anchors.right: parent.right
        spacing: Tokens.spacing.medium

    // Header
    RowLayout {
        Layout.topMargin: Tokens.padding.extraSmall
        Layout.fillWidth: true
        spacing: Tokens.spacing.small

        StyledText {
            Layout.fillWidth: true
            text: Tr.tr("Cortana")
            font: Tokens.font.body.builders.medium.weight(Font.Medium).build()
        }

        StyledRect {
            implicitWidth: statusPill.implicitWidth + Tokens.padding.small * 2
            implicitHeight: statusPill.implicitHeight + Tokens.padding.extraSmall
            radius: Tokens.rounding.full
            color: Cortana.online ? Colours.palette.primaryContainer : Colours.palette.surfaceContainerHighest

            StyledText {
                id: statusPill

                anchors.centerIn: parent
                text: Cortana.online ? Tr.tr("Online") : Cortana.connectionState === "unconfigured" ? Tr.tr("Unconfigured") : Tr.tr("Offline")
                color: Cortana.online ? Colours.palette.onPrimaryContainer : Colours.palette.onSurfaceVariant
                font: Tokens.font.label.small
            }
        }

        IconButton {
            type: IconButton.Text
            icon: "refresh"
            onClicked: Cortana.refresh()
        }
    }

    // Background desktop service control strip
    StyledRect {
        Layout.fillWidth: true
        implicitHeight: serviceRow.implicitHeight + Tokens.padding.small * 2
        radius: Tokens.rounding.large
        color: Colours.tPalette.surfaceContainerHigh

        RowLayout {
            id: serviceRow

            anchors.fill: parent
            anchors.margins: Tokens.padding.small
            spacing: Tokens.spacing.small

            StyledRect {
                implicitWidth: 34
                implicitHeight: 34
                radius: Tokens.rounding.full
                color: Cortana.serviceFailed ? Qt.alpha(Colours.palette.error, 0.16) : Cortana.serviceActive ? Qt.alpha(Colours.palette.primary, 0.14) : Colours.palette.surfaceContainerHighest

                MaterialIcon {
                    anchors.centerIn: parent
                    text: Cortana.serviceFailed ? "error" : Cortana.serviceActive ? "memory" : "power_off"
                    color: Cortana.serviceFailed ? Colours.palette.error : Cortana.serviceActive ? Colours.palette.primary : Colours.palette.onSurfaceVariant
                    fontStyle: Tokens.font.icon.small
                    fill: Cortana.serviceActive ? 1 : 0
                }
            }

            ColumnLayout {
                Layout.fillWidth: true
                spacing: 0

                StyledText {
                    Layout.fillWidth: true
                    text: Tr.tr("Desktop service")
                    font: Tokens.font.label.large
                    elide: Text.ElideRight
                }

                StyledText {
                    Layout.fillWidth: true
                    color: Cortana.serviceFailed ? Colours.palette.error : Colours.palette.onSurfaceVariant
                    font: Tokens.font.label.small
                    elide: Text.ElideRight
                    text: {
                        if (Cortana.serviceBusy)
                            return Tr.tr("Updating…");
                        if (!Cortana.serviceLoaded)
                            return Tr.tr("Unit not installed");
                        if (Cortana.serviceActive)
                            return Cortana.agentConnected ? Tr.tr("Running · Connected") : Tr.tr("Running · Connecting…");
                        return Tr.tr("State: %1").arg(Cortana.serviceState);
                    }
                }
            }

            IconButton {
                type: IconButton.Tonal
                isRound: true
                disabled: Cortana.serviceBusy || !Cortana.serviceLoaded
                icon: Cortana.serviceActive ? "stop" : "play_arrow"
                onClicked: Cortana.serviceAction(Cortana.serviceActive ? "stop" : "start")
            }

            IconButton {
                type: IconButton.Text
                isRound: true
                disabled: Cortana.serviceBusy || !Cortana.serviceLoaded
                icon: "restart_alt"
                onClicked: Cortana.serviceAction("restart")
            }
        }
    }

    // Connection hint when Kernel isn't reachable
    StyledText {
        Layout.fillWidth: true
        visible: !Cortana.online
        color: Colours.palette.onSurfaceVariant
        font: Tokens.font.body.small
        wrapMode: Text.WordWrap
        text: Cortana.connectionState === "unconfigured" ? Tr.tr("Configure CortanaDesktop (CORTANA_API in your session environment).") : (Cortana.connectionError || Tr.tr("Cannot reach Cortana Kernel"))
    }

    // Active notifications strip (up to 3 items with quick dismiss)
    ColumnLayout {
        Layout.fillWidth: true
        visible: Cortana.online && Cortana.activeNotifications.length > 0
        spacing: Tokens.spacing.extraSmall

        RowLayout {
            Layout.fillWidth: true
            spacing: Tokens.spacing.small

            StyledText {
                Layout.fillWidth: true
                text: Cortana.unreadNotifications > 0
                    ? Tr.tr("Notifications (%1 unread)").arg(Cortana.unreadNotifications)
                    : Tr.tr("Notifications")
                color: Colours.palette.onSurfaceVariant
                font: Tokens.font.label.medium
            }

            IconButton {
                visible: Cortana.unreadNotifications > 0
                type: IconButton.Text
                icon: "done_all"
                padding: Tokens.padding.extraSmall / 2
                font: Tokens.font.icon.small
                onClicked: Cortana.markAllNotificationsRead()
            }
        }

        Repeater {
            model: ScriptModel {
                values: Cortana.activeNotifications.slice(0, 3)
            }

            StyledRect {
                id: noticeRow

                required property var modelData
                readonly property string lvl: (modelData.level ?? "Info").toLowerCase()
                readonly property color tint: lvl === "critical" ? Colours.palette.error : lvl === "warning" ? Colours.palette.tertiary : Colours.palette.primary

                Layout.fillWidth: true
                implicitHeight: noticeInner.implicitHeight + Tokens.padding.small * 2
                radius: Tokens.rounding.large
                color: Colours.tPalette.surfaceContainerHigh

                RowLayout {
                    id: noticeInner

                    anchors.fill: parent
                    anchors.margins: Tokens.padding.small
                    spacing: Tokens.spacing.small

                    MaterialIcon {
                        text: noticeRow.lvl === "critical" || noticeRow.lvl === "warning" ? "warning" : "notifications"
                        color: noticeRow.tint
                        fontStyle: Tokens.font.icon.small
                        fill: 1
                    }

                    ColumnLayout {
                        Layout.fillWidth: true
                        spacing: 0

                        StyledText {
                            Layout.fillWidth: true
                            text: noticeRow.modelData.message ?? ""
                            color: Colours.palette.onSurface
                            font: Tokens.font.label.medium
                            elide: Text.ElideRight
                        }

                        StyledText {
                            Layout.fillWidth: true
                            visible: !!(noticeRow.modelData.reason || noticeRow.modelData.source)
                            text: noticeRow.modelData.reason || noticeRow.modelData.source || ""
                            color: Colours.palette.onSurfaceVariant
                            font: Tokens.font.label.small
                            elide: Text.ElideRight
                        }
                    }

                    IconButton {
                        visible: !!(noticeRow.modelData.id && noticeRow.modelData.version)
                        type: IconButton.Text
                        icon: "close"
                        padding: Tokens.padding.extraSmall / 2
                        font: Tokens.font.icon.small
                        onClicked: Cortana.dismissNotification(noticeRow.modelData.id, noticeRow.modelData.version)
                    }
                }
            }
        }
    }

    // Compact 2x2 sensors grid
    ColumnLayout {
        Layout.fillWidth: true
        visible: Cortana.online && root.popoutSensors.length > 0
        spacing: Tokens.spacing.small

        StyledText {
            text: Tr.tr("Sensors")
            color: Colours.palette.onSurfaceVariant
            font: Tokens.font.label.medium
        }

        GridLayout {
            Layout.fillWidth: true
            columns: 2
            columnSpacing: Tokens.spacing.small
            rowSpacing: Tokens.spacing.small

            Repeater {
                model: ScriptModel {
                    values: root.popoutSensors
                }

                StyledRect {
                    id: sensorTile

                    required property var modelData

                    Layout.fillWidth: true
                    implicitHeight: sensorLayout.implicitHeight + Tokens.padding.small * 2
                    radius: Tokens.rounding.large
                    color: Colours.tPalette.surfaceContainerHigh
                    opacity: sensorTile.modelData.available ? 1 : 0.55

                    RowLayout {
                        id: sensorLayout

                        anchors.fill: parent
                        anchors.margins: Tokens.padding.small
                        spacing: Tokens.spacing.small

                        MaterialIcon {
                            text: Cortana.materialIcon(sensorTile.modelData.icon, "sensors")
                            color: sensorTile.modelData.available ? Colours.palette.primary : Colours.palette.onSurfaceVariant
                            fontStyle: Tokens.font.icon.small
                            fill: 1
                        }

                        ColumnLayout {
                            Layout.fillWidth: true
                            spacing: 0

                            StyledText {
                                Layout.fillWidth: true
                                text: sensorTile.modelData.name
                                color: Colours.palette.onSurfaceVariant
                                font: Tokens.font.label.small
                                elide: Text.ElideRight
                            }

                            StyledText {
                                Layout.fillWidth: true
                                text: Cortana.formatSensorValue(sensorTile.modelData)
                                color: Colours.palette.onSurface
                                font: Tokens.font.body.builders.small.weight(Font.DemiBold).build()
                                elide: Text.ElideRight
                            }
                        }
                    }
                }
            }
        }
    }

    // Compact devices grid (up to 4 by default, or user's selected devices)
    ColumnLayout {
        Layout.fillWidth: true
        visible: Cortana.online && root.popoutDevices.length > 0
        spacing: Tokens.spacing.small

        StyledText {
            text: Tr.tr("Devices")
            color: Colours.palette.onSurfaceVariant
            font: Tokens.font.label.medium
        }

        GridLayout {
            Layout.fillWidth: true
            columns: 2
            columnSpacing: Tokens.spacing.small
            rowSpacing: Tokens.spacing.small

            Repeater {
                model: ScriptModel {
                    values: root.popoutDevices
                }

                StyledRect {
                    id: devTile

                    required property var modelData
                    readonly property bool isOn: Cortana.isDeviceOn(devTile.modelData)

                    Layout.fillWidth: true
                    implicitHeight: devLayout.implicitHeight + Tokens.padding.small * 2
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
                        id: devLayout

                        anchors.fill: parent
                        anchors.margins: Tokens.padding.small
                        spacing: Tokens.spacing.small

                        MaterialIcon {
                            text: Cortana.materialIcon(devTile.modelData.icon, "power_settings_new")
                            color: devTile.isOn ? Colours.palette.onPrimary : Colours.palette.onSurfaceVariant
                            fontStyle: Tokens.font.icon.small
                            fill: devTile.isOn ? 1 : 0
                        }

                        ColumnLayout {
                            Layout.fillWidth: true
                            spacing: 0

                            StyledText {
                                Layout.fillWidth: true
                                text: devTile.modelData.name
                                color: devTile.isOn ? Colours.palette.onPrimary : Colours.palette.onSurface
                                font: Tokens.font.label.medium
                                elide: Text.ElideRight
                            }

                            StyledText {
                                Layout.fillWidth: true
                                color: devTile.isOn ? Qt.alpha(Colours.palette.onPrimary, 0.8) : Colours.palette.onSurfaceVariant
                                font: Tokens.font.label.small
                                elide: Text.ElideRight
                                text: {
                                    if (devTile.modelData.offline)
                                        return Tr.tr("Offline");
                                    if (devTile.modelData.statusDetail)
                                        return devTile.modelData.statusDetail;
                                    if (devTile.modelData.pulse)
                                        return Tr.tr("Pulse");
                                    return devTile.isOn ? Tr.tr("On") : Tr.tr("Off");
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    // Uniform quick commands row
    RowLayout {
        Layout.fillWidth: true
        visible: Cortana.online
        spacing: Tokens.spacing.small
        uniformCellSizes: true

        IconTextButton {
            Layout.fillWidth: true
            type: Cortana.automationEnabled ? IconTextButton.Filled : IconTextButton.Tonal
            isRound: true
            horizontalPadding: Tokens.padding.small
            verticalPadding: Tokens.padding.extraSmall
            icon: "smart_toy"
            text: Tr.tr("Auto")
            onClicked: Cortana.toggleAutomation("Toggle")
        }

        IconTextButton {
            Layout.fillWidth: true
            type: Cortana.screenSharing ? IconTextButton.Filled : IconTextButton.Tonal
            isRound: true
            disabled: Cortana.screenShareBusy || !Cortana.screenShareAvailable
            horizontalPadding: Tokens.padding.small
            verticalPadding: Tokens.padding.extraSmall
            icon: "screen_share"
            text: Tr.tr("Screen")
            onClicked: Cortana.toggleScreenShare("toggle")
        }

        IconTextButton {
            Layout.fillWidth: true
            type: Cortana.sleepMode ? IconTextButton.Filled : IconTextButton.Tonal
            isRound: true
            horizontalPadding: Tokens.padding.small
            verticalPadding: Tokens.padding.extraSmall
            icon: "bedtime"
            text: Tr.tr("Sleep")
            onClicked: Cortana.toggleSleepMode("Toggle")
        }
    }

    IconTextButton {
        Layout.fillWidth: true
        visible: Cortana.online && Cortana.hasHolds
        type: IconTextButton.Tonal
        isRound: true
        verticalPadding: Tokens.padding.extraSmall
        icon: "lock_open"
        text: Tr.tr("Release holds")
        onClicked: Cortana.releaseHolds()
    }

    IconTextButton {
        Layout.fillWidth: true
        isRound: true
        inactiveColour: Colours.palette.primaryContainer
        inactiveOnColour: Colours.palette.onPrimaryContainer
        verticalPadding: Tokens.padding.extraSmall
        text: Tr.tr("Open web app")
        icon: "open_in_new"
        onClicked: Cortana.openDashboard()
    }
    }
}
