# Cortana for Android

Connect once with the private Kernel API URL and the existing API key. Use the dashboard's `/api/` base URL when available to enable links back to the dashboard. The companion displays a timestamped snapshot and supports launcher shortcuts such as Lamp On and Sleep On. The Kernel API needs the companion's desired-state route. Device IDs remain stable across renames. Pulsed outputs and the desktop power command are unavailable to native shortcuts.

The app keeps the URL and credential in its private store, encrypted with Android Keystore. It applies shortcuts immediately and reports a lost response as unconfirmed. It never keeps an offline queue.

The Status and Alerts notification channels are separate. Request Android permission using **Show status notification**. To receive alerts while the companion is open, enable **Android alerts** in the web dashboard. That keyed stream remains on the private network. Use the dashboard for settings and the alert log. Background delivery and screen-off latency require a separate provider decision and testing on the handset.

## Build

Use the Android Studio JDK and Android SDK already installed on the workstation. The project compiles with API 37 and targets API 36. Java 25.0.4.1 and Gradle 9.9.1 were used for the debug build. [Android build setup](../CortanaLib/Storage/docs/review.md#android-build-setup)

```bash
./gradlew --version
./gradlew assembleDebug testDebugUnitTest
```

Debug APK `app/build/outputs/apk/debug/app-debug.apk`. Unit tests use a fake Kernel bound to loopback.
