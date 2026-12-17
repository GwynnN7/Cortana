# Development

Build, test and verify a change. Read [architecture](architecture.md) first for the behavior to preserve and the [source map](source-map.md) for where to look.

## Build

Needs the .NET 11 SDK. After restoring packages:

```bash
dotnet build Cortana.slnx --no-restore -m:1 -nr:false -p:UseSharedCompilation=false
```

Android has its own Gradle build. See [Android setup](#android).

## Run the tests

```mermaid
flowchart LR
    B["dotnet build Cortana.slnx"] --> T["dotnet build Cortana.Tests"]
    T --> R["Cortana.Tests/run-isolated.sh"]
    R --> N["Bubblewrap sandbox:<br/>loopback only, empty home,<br/>read-only artifacts, temp storage"]
```

The `Cortana.Tests/` harness is ignored by Git and exists only in some checkouts. Where present:

```bash
dotnet build Cortana.Tests/Cortana.Tests.csproj --no-restore -m:1 -nr:false -p:UseSharedCompilation=false
Cortana.Tests/run-isolated.sh
```

| Variable | Use |
|---|---|
| `CORTANA_TEST_ASPNET` | The `Microsoft.AspNetCore.App` framework directory, if the host ASP.NET Core runtime is installed separately. |
| `CORTANA_TEST_BROWSER` | A Brave installation directory, for the browser fixture. |
| `CORTANA_TEST_PLAYWRIGHT` | The installed `playwright-core` directory. |
| `CORTANA_TEST_BLAZOR_ASSETS` | The SDK's ASP.NET Core `_framework` assets directory. |

The browser fixture starts the real Razor pages against a loopback fake API and opens a fresh headless profile.

Latest local run: 51 .NET tests (including the browser checks) and 8 Android tests passed.

## Verify without hardware

- Use loopback peers and fake output writers for connection replacement, late replies, offline readings and changing power state.
- Start with `Cortana.Tests/ProtocolTests.cs` and `DeviceTests.cs`. Use the existing v1 protocol compatibility fixture before changing a frame.
- Use temporary state for persistence, schedule and automation checks. Never use live `.env`, `secrets.h` or Pi state in fixtures.
- Run hardware checks on the live Pi, firmware or devices only when authorized. Follow the [rollout checklist](operations.md#rollout-checklist).

## Android

Use the Android Studio JDK and installed Android SDK. The project compiles with API 37 and targets API 36.

```bash
export JAVA_HOME="/var/lib/flatpak/app/com.google.AndroidStudio/current/active/files/extra/jbr"
export ANDROID_HOME="$HOME/Android/Sdk"
export PATH="$JAVA_HOME/bin:$ANDROID_HOME/platform-tools:$PATH"
cd CortanaAndroid
./gradlew --offline assembleDebug testDebugUnitTest
```

The debug APK is `CortanaAndroid/app/build/outputs/apk/debug/app-debug.apk`. Unit tests use a fake Kernel on loopback.

## Change checklist

```mermaid
flowchart TD
    S["Shared payload, event, TCP frame?"] -->|yes| C["Review every consumer:<br/>Web, Android, bots, desktop, firmware"]
    S -->|no| M
    C --> M["Optional module?"]
    M -->|yes| L["Test enable, disable, re-enable in one run"]
    M -->|no| V
    L --> V["Run tests + build"]
```

For a skill-guided workflow, see [`cortana-kernel-change`](../skills/cortana-kernel-change/SKILL.md) and [`cortana-hardware-protocol`](../skills/cortana-hardware-protocol/SKILL.md).
</Content>
