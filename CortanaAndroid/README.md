# Cortana for Android

Connect once with the private Kernel API URL and the existing API key. Use the dashboard's `/api/` base URL when available to enable links back to the dashboard. Enable **Notifications** in Core and **Android alerts** in Settings, open the paired companion, and allow notifications. Its foreground service receives status changes and alerts over one private Kernel stream. With older Kernels it refreshes status every 15 seconds and after alerts. If you disable delivery, the service stops. After re-enabling it, open the companion again. Browser push can be enabled independently in Settings for occasional desktop alerts.

**Overview** opens the dashboard in a dark browser tab that shares your existing browser login. A pairing URL ending in `/api/` supplies the dashboard address automatically. Use **Settings → Edit dashboard URL** when the web app lives at a different address.

The Android notification uses the body for the live status and lets Android show the app name. The status starts with desktop activity when the PC is connected and Home when it is offline. Automation state, configured device and warning icons, music, sleep, and selected sensor readings follow. In the companion's **Settings → Notifications**, choose whether incoming alerts appear in the title or body for 10 seconds. The status uses the other line during an alert. Swipe the alert away to restore the usual layout when Android allows dismissal. Expand the notification to reach the Lamp and Sleep toggles.

Add the dedicated **Lamp** and **Sleep** tiles or configure up to four additional device tiles with distinct icons. On Android 13 and later, use the Add buttons in the companion. On earlier versions, use the Quick Settings editor. Add a **Cortana toggle** from the widget picker and choose Sleep or a device. The home screen and supported lock-screen widget hosts can both use it.

Taps read the current state and request the opposite state. Only eligible, non-pulsed devices with confirmed state can be switched. Device IDs survive renames. The app keeps the URL and credential encrypted with Android Keystore.

## Build

Use the Android Studio JDK and Android SDK already installed on the workstation. The project compiles with API 37 and targets API 36. Java 25.0.4.1 and Gradle 9.9.1 were used for the debug build. [Android build setup](../CortanaLib/Storage/docs/review.md#android-build-setup)

```bash
./gradlew --version
./gradlew assembleDebug testDebugUnitTest
```

Debug APK `app/build/outputs/apk/debug/app-debug.apk`. Unit tests use a fake Kernel bound to loopback.
