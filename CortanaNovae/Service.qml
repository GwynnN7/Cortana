import QtQuick

// Keeps the Cortana bridge running for as long as the plugin is installed
QtObject {
    function stop(): void {
        Cortana.installed = false;
    }

    Component.onCompleted: Cortana.installed = true
    Component.onDestruction: Cortana.installed = false
}
