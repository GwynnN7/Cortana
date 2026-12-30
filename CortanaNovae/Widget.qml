import QtQuick
import Caelestia.I18n

// Desktop widget offering compact (sensors + service status) and full (sensors + device toggles) views
QtObject {
    readonly property string name: Tr.tr("Cortana")
    readonly property string icon: "home_iot_device"
    readonly property url source: Qt.resolvedUrl("CortanaCard.qml")
    readonly property list<var> types: [
        {
            id: "compact",
            name: Tr.tr("Sensors"),
            height: 4
        },
        {
            id: "full",
            name: Tr.tr("Sensors & devices"),
            height: 6
        }
    ]
}
