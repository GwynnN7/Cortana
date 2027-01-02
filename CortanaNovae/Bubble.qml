pragma ComponentBehavior: Bound

import QtQuick
import QtQuick.Layouts
import Caelestia.Config
import Caelestia.I18n
import Caelestia.Scheme
import qs.components
import qs.components.controls

// Notch bubble for Cortana: shows live configured sensors, service/Kernel state, or active warnings.
Item {
    id: root

    property real expandProg
    property bool mirrored

    readonly property real detailWidth: detail.implicitWidth

    readonly property color accent: {
        if (Cortana.warningActive || Cortana.hasCriticalUnread || Cortana.serviceFailed)
            return Colours.palette.error;
        if (Cortana.unreadNotifications > 0)
            return Colours.palette.tertiary;
        if (Cortana.online && Cortana.serviceActive)
            return Colours.palette.primary;
        if (Cortana.online || Cortana.serviceActive)
            return Colours.palette.tertiary;
        return Colours.palette.onSurfaceVariant;
    }

    readonly property int nameWidth: 220
    readonly property real textProg: Math.max(0, Math.min(1, (root.expandProg - 0.4) / 0.6))

    readonly property string headline: {
        if (Cortana.activeWarning)
            return Cortana.activeWarning;
        if (Cortana.warningActive)
            return Tr.tr("Cortana warning");
        if (Cortana.unreadNotifications > 0 && Cortana.topNotification?.message)
            return Cortana.topNotification.message;
        if (Cortana.primarySensorSummary)
            return Cortana.primarySensorSummary;
        return Tr.tr("Cortana");
    }

    readonly property string subtitle: {
        if (!Cortana.online) {
            if (Cortana.connectionState === "unconfigured")
                return Tr.tr("API not configured");
            return Cortana.serviceActive ? Tr.tr("Kernel offline · Agent running") : Tr.tr("Kernel offline · Agent stopped");
        }
        const parts = [];
        if (Cortana.sleepMode)
            parts.push(Tr.tr("Sleep mode"));
        else if (Cortana.automationStatus)
            parts.push(Tr.tr("Auto: %1").arg(Cortana.automationStatus));
        parts.push(Cortana.serviceActive ? Tr.tr("Agent on") : Tr.tr("Agent off"));
        return parts.join(" · ");
    }

    Item {
        id: circle

        anchors.top: parent.top
        anchors.bottom: parent.bottom
        anchors.left: root.mirrored ? undefined : parent.left
        anchors.right: root.mirrored ? parent.right : undefined

        implicitWidth: height

        MaterialIcon {
            anchors.centerIn: parent

            text: {
                if (Cortana.warningActive)
                    return "warning";
                if (Cortana.serviceFailed)
                    return "error";
                if (Cortana.sleepMode)
                    return "bedtime";
                return "home_iot_device";
            }
            color: root.accent
            fill: (Cortana.online || Cortana.warningActive) ? 1 : 0
            fontStyle: Tokens.font.icon.small
        }

        TapHandler {
            onTapped: Cortana.openDashboard()
        }
    }

    Item {
        anchors.top: parent.top
        anchors.bottom: parent.bottom
        anchors.left: root.mirrored ? parent.left : circle.right
        anchors.right: root.mirrored ? circle.left : parent.right

        visible: root.expandProg > 0.001
        clip: true

        RowLayout {
            id: detail

            LayoutMirroring.enabled: root.mirrored
            LayoutMirroring.childrenInherit: true

            anchors.verticalCenter: parent.verticalCenter
            anchors.left: root.mirrored ? undefined : parent.left
            anchors.right: root.mirrored ? parent.right : undefined
            anchors.leftMargin: root.mirrored ? 0 : Tokens.spacing.small
            anchors.rightMargin: root.mirrored ? Tokens.spacing.small : 0

            opacity: root.textProg
            spacing: Tokens.spacing.small

            ColumnLayout {
                Layout.alignment: Qt.AlignVCenter
                spacing: 0

                StyledText {
                    Layout.maximumWidth: root.nameWidth
                    text: root.headline
                    color: Colours.palette.onSurface
                    font: Tokens.font.label.large
                    elide: Text.ElideRight
                }

                StyledText {
                    Layout.maximumWidth: root.nameWidth
                    text: root.subtitle
                    color: (Cortana.warningActive || Cortana.serviceFailed) ? Colours.palette.error : Colours.palette.onSurfaceVariant
                    font: Tokens.font.label.small
                    elide: Text.ElideRight
                }
            }

            IconButton {
                Layout.alignment: Qt.AlignVCenter
                Layout.rightMargin: Tokens.spacing.extraSmall

                icon: "open_in_new"
                type: IconButton.Text
                padding: Tokens.padding.extraSmall / 2
                font: Tokens.font.icon.small
                onClicked: Cortana.openDashboard()
            }
        }
    }
}
