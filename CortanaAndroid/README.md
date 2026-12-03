# Cortana for Android

Pair once with the private Kernel API URL and the owner API key. Home shows live activity and device controls. The web dashboard remains available from Home and its URL is configurable in Settings.

### Notifications and chat

Enable **Notifications** in Kernel Core, turn on **Android** in companion Settings, and grant notification permission. The ongoing status shows desktop activity or **Home**, then separate groups for devices, sensors, warnings, and temperature. Under **Settings → Android status**, choose **Title** or **Body** for quiet updates. Quiet updates and separate alerts from warning rules appear for 10 seconds, and their messages stay in the Chat inbox. For a vibrating warning, use **Alert** level and enable vibration for Cortana's **Important alerts** channel in Android settings.

The Chat inbox keeps the latest update for each type. Open an item to start a chat with that update as the first entry, dismiss it to clear it without starting a chat, or use **New chat** to start blank. Notification destinations and source filters are in Settings.

### Send a job update

Provide training jobs and test agents with `CORTANA_API_KEY`, the shared Kernel API key. Set `CORTANA_API` to the Kernel API base URL, including `/api` when using the dashboard proxy.

```bash
cortana publish training:my-run "Fold 2 finished"
cortana publish agent-input:my-run --level alert "The tests need your input"
```

Reuse the same type to replace the previous update for a job. Use a separate type with `--level alert` for requests that need attention. The default level is `info`, and `-` reads the message from standard input. The command exits with an error on rejected requests. Delivery follows the Kernel's destination and **Job updates** source settings.

### Shortcuts

Add the dedicated **Lamp** and **Sleep** tiles or configure up to four additional device tiles with distinct icons. On Android 13 and later, use the Add buttons in the companion. On earlier versions, use the Quick Settings editor. Add a **Cortana toggle** from the widget picker and choose Sleep or a device. The home screen and supported lock-screen widget hosts can both use it.

Taps read the current state and request the opposite state. Only eligible, non-pulsed devices with confirmed state can be switched. Device IDs survive renames. The app keeps the URL and credential encrypted with Android Keystore.

## Build

Use the Android Studio JDK and Android SDK already installed on the workstation. The project compiles with API 37 and targets API 36. Java 25.0.4.1 and Gradle 9.9.1 were used for the debug build. [Android build setup](../CortanaLib/Storage/docs/review.md#android-build-setup)

```bash
./gradlew --version
./gradlew assembleDebug testDebugUnitTest
```

Debug APK `app/build/outputs/apk/debug/app-debug.apk`. Unit tests use a fake Kernel bound to loopback.
