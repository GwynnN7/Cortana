import QtQuick
import Caelestia.I18n

// Dashboard tab slot (requires plugin API 3)
QtObject {
    readonly property string name: Tr.tr("Cortana")
    readonly property string icon: "home_iot_device"
    readonly property bool enabled: CortanaSettings.values.showDashboardTab
    readonly property Component component: Component {
        CortanaDashboardTab {}
    }
}
