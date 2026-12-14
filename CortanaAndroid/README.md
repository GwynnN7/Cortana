# Cortana for Android

Pair once with the private Kernel API URL and the owner API key. **Home** shows the inbox and chat history, with **New chat** at the bottom. **Dashboard** opens the installed Cortana web app when available and uses a browser otherwise. Set the dashboard address under **Settings → Connection**.

### Notifications and chat

Enable **Notifications** in Kernel Core, turn on **Android** in companion Settings, and grant notification permission. The ongoing status shows desktop activity or **Home**, then separate groups for devices, sensors, warnings, and temperature. **Warning** and **Info** are both quiet updates. They appear in the ongoing status notification for 10 seconds and follow the same **Title** or **Body** setting under **Settings → Android status**. **Messages** posts a separate notification through the **Messages** channel. Enable vibration in that Android channel for a vibrating notification. Messages from warning rules also disappear from the shade after 10 seconds.

The inbox keeps the latest update for each type and groups updates under **Messages**, **Warnings**, and **Info**. Tapping the Android notification opens the inbox. Tap an inbox item for Cortana to explain it in a new chat, or dismiss the item directly. An open chat fills the screen with message bubbles and a composer at the bottom, like the dashboard chat. The dashboard's **Chat** section lists the same saved chats and can start, open and delete them. A blank chat enters history after its first successful exchange. Delete saved chats from **Chat history**. Notification destinations and source filters are in Settings.

### Send a job update

Provide training jobs and test agents with `CORTANA_API_KEY`, the shared Kernel API key. Set `CORTANA_API` to the Kernel API base URL, including `/api` when using the dashboard proxy.

```bash
cortana publish training:my-run "Fold 2 finished"
cortana publish agent-input:my-run --level Messages "The tests need your input"
```

Reuse the same type to replace the previous update for a job. Use a separate type with `--level Messages` for requests that need attention. The default level is `Messages`, and `-` reads the message from standard input. The command exits with an error on rejected requests. Delivery follows the Kernel's destination and **Job updates** source settings.

### Shortcuts

Under **Settings → Quick Settings**, configure up to six tiles. Choose an eligible device, Sleep, or Automation, and select an icon. Tap **Pin** on Android 13 or later. Earlier versions use the Android Quick Settings editor. Use that editor to remove a pinned tile.

Tile icons include Bulb, Plug, Fan, Speaker, Amplifier, Headphones, Music, Charger, Battery, Monitor, Gamepad, Wi-Fi, Lock, Heating and Cooling.

Under **Settings → Notification buttons**, choose up to three actions (the same choices as tiles) for the buttons on the ongoing status notification. Expand the notification to see them. The default is a single Sleep button.

Add **Cortana toggle** from the launcher’s widget picker to use the same controls on your home screen or on supported lock-screen widget hosts.

Taps read the current state and request the opposite state. Every registered device is offered, including pulsed ones such as a PC power button, but only devices with a confirmed state can be switched. A pulsed device presses its output only when its status differs from the request, so the status sensor (for the Computer, the desktop agent) decides what a tap does. Device IDs survive renames. The app keeps the URL and credential encrypted with Android Keystore.

### Phone charger

Under **Settings → Phone charger**, choose the Cortana device powering your charger. Enable **Turn on below**, **Turn off at or above**, **Turn off when unplugged**, or any mix, and set the battery percentages. **Turn off when unplugged** switches the device off once the phone is unplugged, unless the battery is below the turn-on level. A phone's own charge limit does not trigger it, because the phone stays on cable power. Save, then switch on **Phone charger**. The app checks the current battery level when monitoring starts, applies each action once per visit to its range, and retries failed requests while the battery stays there.

When a rule switches the charger, the app publishes a **Messages** update through the Kernel (type `phone-charger`, source Jobs), which delivers it according to the Kernel's destination and **Job updates** settings. It names the device, the new state and the reason (battery level or unplugged). Nothing is sent when the Kernel reports the device was already in that state. When Android status notifications are active, phone charger monitoring shares that same foreground service and ongoing notification. When only phone charger monitoring is active, Android requires one ongoing notification using a minimum-importance channel (**Phone charger monitoring**), so it stays silent and out of the status bar. You can also block that channel in Android settings without stopping the monitoring.

The phone stores the device selection and monitors its own battery in the background. The charger picker uses the same device choices and switch commands as Quick Settings.

## Build

Use the Android Studio JDK and Android SDK already installed on the workstation. The project compiles with API 37 and targets API 36. Java 25.0.4.1 and Gradle 9.9.1 were used for the debug build. Environment variables and the offline command: [Android setup](../docs/development.md#android).

```bash
./gradlew --version
./gradlew assembleDebug testDebugUnitTest
```

Debug APK `app/build/outputs/apk/debug/app-debug.apk`. Unit tests use a fake Kernel bound to loopback.
