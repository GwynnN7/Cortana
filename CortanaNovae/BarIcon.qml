pragma ComponentBehavior: Bound

import QtQuick
import Caelestia.Config
import Caelestia.Scheme
import qs.components
import qs.services

// Taskbar icon for Cortana: reflects service/Kernel health and warning state.
// Clicking opens the Cortana dashboard; hovering opens Popout.qml.
StyledRect {
    id: root

    readonly property color accent: {
        if (Cortana.warningActive || Cortana.serviceFailed)
            return Colours.palette.error;
        if (Cortana.online && Cortana.serviceActive)
            return Colours.palette.primary;
        if (Cortana.online || Cortana.serviceActive)
            return Colours.palette.tertiary;
        return Colours.palette.onSurfaceVariant;
    }
    readonly property int size: Tokens.sizes.bar.innerWidth

    implicitWidth: root.size
    implicitHeight: root.size

    color: Colours.tPalette.surfaceContainer
    radius: Tokens.rounding.full

    MaterialIcon {
        anchors.centerIn: parent

        animate: true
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

        SequentialAnimation on opacity {
            running: Cortana.warningActive && root.visible && PowerSaving.animations
            alwaysRunToEnd: true
            loops: Animation.Infinite

            Anim {
                from: 1
                to: 0.25
                duration: Tokens.anim.durations.large
                easing: Tokens.anim.standardAccel
            }
            Anim {
                from: 0.25
                to: 1
                duration: Tokens.anim.durations.large
                easing: Tokens.anim.standardDecel
            }
        }
    }

    StateLayer {
        radius: Tokens.rounding.full
        color: root.accent

        onClicked: Cortana.openDashboard()
    }
}
