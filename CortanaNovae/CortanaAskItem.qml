import QtQuick
import QtQuick.Layouts
import Caelestia.Config
import Caelestia.I18n
import Caelestia.Scheme
import qs.components
import qs.components.controls

// Inline launcher row for `>cortana ask <question>`.
// Mirrors the AI plugin's expandable answer layout above the search bar, with
// explicit Enter-to-submit feedback (press flash, icon pop, live spinner, elapsed timer).
Item {
    id: root

    required property var modelData
    required property var launcher

    // The launcher's list, which this is the only row of in ask mode
    readonly property var list: ListView.view
    readonly property string query: root.launcher ? root.launcher.extractAskQuery(root.list?.search.text ?? "") : ""
    readonly property bool matchesAsk: root.query !== "" && root.query === Cortana.askQuery
    readonly property bool isBusy: root.matchesAsk && Cortana.askBusy
    readonly property bool isStreaming: root.isBusy && Cortana.askAnswer !== ""
    readonly property bool hasError: root.matchesAsk && Cortana.askError !== ""
    readonly property bool hasAnswer: root.matchesAsk && !root.isBusy && !root.hasError && Cortana.askAnswer !== ""
    readonly property bool isReady: root.query !== "" && !root.matchesAsk && Cortana.online
    readonly property bool isOfflineReady: root.query !== "" && !root.matchesAsk && !Cortana.online
    readonly property bool activeInLauncher: root.visible && (root.list?.screenState?.launcher ?? false)

    property int elapsedSeconds: 0

    function onClicked(): void {
        root.modelData?.onClicked?.(root.list);
    }

    function triggerSubmitFeedback(): void {
        root.elapsedSeconds = 0;
        submitAnim.restart();
    }

    onActiveInLauncherChanged: Cortana.askLauncherOpen = root.activeInLauncher

    onIsBusyChanged: {
        if (root.isBusy)
            root.elapsedSeconds = Math.max(0, Math.floor((Date.now() - Cortana.askSubmittedAt) / 1000));
        else
            root.elapsedSeconds = 0;
    }

    Component.onCompleted: {
        Cortana.askLauncherOpen = root.activeInLauncher;
        if (root.launcher && root.list) {
            root.launcher.activeList = root.list;
            Qt.callLater(root.launcher.ensureCurrentItem);
        }
        if (root.isBusy) {
            root.elapsedSeconds = Math.max(0, Math.floor((Date.now() - Cortana.askSubmittedAt) / 1000));
            if (Date.now() - Cortana.askSubmittedAt < 500)
                submitAnim.restart();
        }
    }

    Component.onDestruction: {
        Cortana.askLauncherOpen = false;
    }

    // Grows past the normal row height so a multi-line answer fits whole; the
    // launcher clamps it to the available space and the list scrolls from there
    implicitHeight: Math.max(Tokens.sizes.launcher.itemHeight, rowLayout.implicitHeight + Tokens.padding.medium * 2)

    anchors.left: parent?.left
    anchors.right: parent?.right

    // Tactile highlight flash when Enter submits / retries / acknowledges an ask
    StyledRect {
        id: submitFlash

        anchors.fill: parent
        radius: Tokens.rounding.large
        color: Colours.palette.primary
        opacity: 0
    }

    StateLayer {
        radius: Tokens.rounding.large
        onClicked: root.onClicked()
    }

    RowLayout {
        id: rowLayout

        anchors.left: parent.left
        anchors.right: parent.right
        anchors.verticalCenter: parent.verticalCenter
        anchors.margins: Tokens.padding.medium

        spacing: Tokens.spacing.medium

        Item {
            id: iconSlot

            implicitWidth: 36
            implicitHeight: 36
            Layout.alignment: Qt.AlignVCenter

            CircularIndicator {
                anchors.centerIn: parent
                implicitSize: 28
                strokeWidth: 3
                fgColour: Colours.palette.primary
                bgColour: Colours.palette.primaryContainer
                running: root.isBusy
                visible: root.isBusy
            }

            MaterialIcon {
                anchors.centerIn: parent
                visible: !root.isBusy
                text: root.hasError || root.isOfflineReady ? "error" : "auto_awesome"
                color: {
                    if (root.hasError || root.isOfflineReady)
                        return Colours.palette.error;
                    if (root.hasAnswer || root.isReady)
                        return Colours.palette.primary;
                    return Colours.palette.onSurfaceVariant;
                }
                fontStyle: Tokens.font.icon.extraLarge
                opacity: root.list?.search.activeFocus || !root.isBusy ? 1 : 0.6

                Behavior on color {
                    CAnim {}
                }
            }
        }

        ColumnLayout {
            Layout.fillWidth: true
            Layout.alignment: Qt.AlignVCenter
            spacing: 2

            StyledText {
                color: {
                    if (root.hasError || root.isOfflineReady)
                        return Colours.palette.error;
                    if (!root.query)
                        return Colours.palette.onSurfaceVariant;
                    if (root.isBusy && !root.isStreaming)
                        return Colours.palette.primary;
                    return Colours.palette.onSurface;
                }

                text: {
                    if (root.hasError)
                        return Cortana.askError;
                    if (!root.query)
                        return Tr.tr("Type a question to ask Cortana");
                    if (root.isStreaming)
                        return Cortana.askAnswer;
                    if (root.isBusy)
                        return Tr.tr("Asking Cortana…");
                    if (root.hasAnswer)
                        return Cortana.askAnswer;
                    if (root.isOfflineReady)
                        return Tr.tr("Cortana Kernel is offline");
                    return root.query;
                }

                wrapMode: Text.Wrap
                font: (root.isBusy && !root.isStreaming) ? Tokens.font.body.builders.medium.weight(Font.Medium).build() : Tokens.font.body.medium

                Layout.fillWidth: true
            }

            StyledText {
                readonly property string caption: {
                    if (root.isBusy && !root.isStreaming)
                        return Cortana.askQuery;
                    if (root.hasError)
                        return Tr.tr("Press Enter to try again");
                    if (root.isReady)
                        return Tr.tr("Press Enter to ask Cortana");
                    if (root.isOfflineReady)
                        return Cortana.connectionError || Tr.tr("Check your Cortana Kernel connection");
                    return "";
                }

                visible: caption !== ""
                text: caption
                color: Colours.palette.outline
                font: Tokens.font.body.small
                wrapMode: Text.Wrap
                maximumLineCount: 2
                elide: Text.ElideRight

                Layout.fillWidth: true
            }
        }

        StyledRect {
            id: actionPill

            readonly property color pillBg: {
                if (root.hasAnswer)
                    return Colours.palette.tertiary;
                if (root.hasError)
                    return Colours.palette.errorContainer;
                return Colours.palette.primaryContainer;
            }
            readonly property color pillFg: {
                if (root.hasAnswer)
                    return Colours.palette.onTertiary;
                if (root.hasError)
                    return Colours.palette.onErrorContainer;
                return Colours.palette.onPrimaryContainer;
            }
            readonly property string pillIcon: {
                if (root.hasAnswer)
                    return "content_copy";
                if (root.hasError)
                    return "refresh";
                if (root.isReady)
                    return "keyboard_return";
                return "";
            }
            readonly property string pillText: {
                if (root.hasAnswer)
                    return Tr.tr("Copy answer");
                if (root.isStreaming)
                    return Tr.tr("Streaming…");
                if (root.isBusy)
                    return root.elapsedSeconds >= 2 ? Tr.tr("Thinking · %1s").arg(root.elapsedSeconds) : Tr.tr("Thinking…");
                if (root.hasError)
                    return Tr.tr("Retry");
                return Tr.tr("Ask");
            }

            visible: root.hasAnswer || root.isBusy || root.hasError || root.isReady
            color: pillBg
            radius: Tokens.rounding.large

            implicitWidth: pillRow.implicitWidth + Tokens.padding.medium * 2
            implicitHeight: pillRow.implicitHeight + Tokens.padding.small * 2

            Layout.alignment: Qt.AlignVCenter

            Behavior on color {
                CAnim {}
            }

            StateLayer {
                enabled: !root.isBusy
                color: actionPill.pillFg
                onClicked: root.onClicked()
            }

            RowLayout {
                id: pillRow

                anchors.centerIn: parent
                spacing: Tokens.spacing.extraSmall

                MaterialIcon {
                    visible: actionPill.pillIcon !== ""
                    text: actionPill.pillIcon
                    color: actionPill.pillFg
                    fontStyle: Tokens.font.icon.small
                    Layout.alignment: Qt.AlignVCenter
                }

                StyledText {
                    text: actionPill.pillText
                    color: actionPill.pillFg
                    font: Tokens.font.label.medium
                    Layout.alignment: Qt.AlignVCenter
                }
            }
        }
    }

    ParallelAnimation {
        id: submitAnim

        SequentialAnimation {
            NumberAnimation {
                target: submitFlash
                property: "opacity"
                from: 0
                to: 0.18
                duration: 90
                easing.type: Easing.OutQuad
            }
            NumberAnimation {
                target: submitFlash
                property: "opacity"
                from: 0.18
                to: 0
                duration: 280
                easing.type: Easing.OutCubic
            }
        }

        SequentialAnimation {
            NumberAnimation {
                target: iconSlot
                property: "scale"
                from: 1.0
                to: 0.85
                duration: 80
                easing.type: Easing.OutQuad
            }
            NumberAnimation {
                target: iconSlot
                property: "scale"
                from: 0.85
                to: 1.0
                duration: 220
                easing.type: Easing.OutBack
            }
        }
    }

    Timer {
        interval: 1000
        repeat: true
        running: root.isBusy
        onTriggered: root.elapsedSeconds = Math.max(1, Math.floor((Date.now() - Cortana.askSubmittedAt) / 1000))
    }

    Connections {
        target: Cortana

        function onAskSubmitSeqChanged(): void {
            if (root.query !== "")
                root.triggerSubmitFeedback();
        }
    }
}
