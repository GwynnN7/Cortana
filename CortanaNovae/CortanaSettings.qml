pragma Singleton

import Quickshell.Io
import qs.components.plugins

// Saved in ~/.config/caelestia/plugins/cortana.json
PluginSettings {
    property alias values: values

    plugin: "cortana"

    JsonAdapter {
        id: values

        property bool showBarIcon: true
        property bool showDashboardTab: true
        property bool showDevicesInPopout: true
        // Empty selected lists mean automatic defaults (numeric room sensors, all devices)
        property list<string> selectedSensors: []
        property list<string> selectedDevices: []
        // Saved display order by sensor / device id
        property list<string> sensorOrder: []
        property list<string> deviceOrder: []
    }
}
