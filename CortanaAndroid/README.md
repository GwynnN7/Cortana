# Cortana for Android

Connect once with the private Kernel API URL and the existing API key. Use the dashboard's `/api/` base URL when available to enable links back to the dashboard. Enable **Notifications** in Core and **Android alerts** in Settings, open the paired companion, and allow notifications. Its foreground service refreshes the status every 15 seconds and listens for alerts on the private Kernel stream. If you disable delivery, the service stops. After re-enabling it, open the companion again. Browser push can be enabled independently in Settings for occasional desktop alerts.

Choose devices for the two configurable tiles in the companion. Open the Android Quick Settings editor and add **Sleep**, **Device tile 1**, or **Device tile 2**. Tapping reads the current state and requests the opposite state directly from the shade. Only eligible, non-pulsed devices with confirmed state can be switched. Device IDs survive renames. The app keeps the URL and credential encrypted with Android Keystore.

## Build

Use the Android Studio JDK and Android SDK already installed on the workstation. The project compiles with API 37 and targets API 36. Java 25.0.4.1 and Gradle 9.9.1 were used for the debug build. [Android build setup](../CortanaLib/Storage/docs/review.md#android-build-setup)

```bash
./gradlew --version
./gradlew assembleDebug testDebugUnitTest
```

Debug APK `app/build/outputs/apk/debug/app-debug.apk`. Unit tests use a fake Kernel bound to loopback.
