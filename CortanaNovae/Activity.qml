import QtQuick
import Caelestia.I18n

// Taskbar mark, hover popout, and notch bubble for Cortana
QtObject {
    readonly property string name: Tr.tr("Cortana")
    readonly property bool shown: Cortana.shown
    readonly property bool urgent: Cortana.urgent
    readonly property url bubble: Qt.resolvedUrl("Bubble.qml")
    readonly property url bar: Qt.resolvedUrl("BarIcon.qml")
    readonly property url details: Qt.resolvedUrl("Popout.qml")
}
