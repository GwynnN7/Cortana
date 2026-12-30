import QtQuick
import Caelestia.I18n

// Desktop menu and utilities button to open the Cortana dashboard (launcher uses Launcher.qml instead)
QtObject {
    readonly property string name: Tr.tr("Cortana")
    readonly property string icon: "home_iot_device"
    readonly property string description: Tr.tr("Open the Cortana dashboard")
    readonly property string command: "cortana-open"
    readonly property list<string> places: ["menu", "utilities"]
    readonly property bool active: Cortana.serviceActive && Cortana.online

    function run(screen: string): void {
        Cortana.openDashboard();
    }
}
