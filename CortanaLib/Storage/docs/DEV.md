# Developer guide

[Requirements](../../../REQUIREMENTS.md) · [Agent instructions](../../../AGENTS.md) · [Source map](FILES.md) · [Roadmap](roadmap.md) · [Implementation review](review.md)

## Current architecture

`CortanaKernel/Program.cs` assembles the HTTP API, application services, domain components, and adapters. `KernelModules` starts and stops optional capabilities while the Kernel is running, including Fabric and the AI interface at `/ai`. Use `/modules` to inspect and change module state. The Pi's Kernel systemd unit currently requests the Web unit. [Module lifecycle requirements](../../../REQUIREMENTS.md#optional-module-lifecycle)

`/health` is a liveness probe. Authenticated `/status` stays available with every optional module off. `/snapshot` reports state from the available modules and the status stream signals when to refresh it. [Core API requirements](../../../REQUIREMENTS.md#core-api)

The TCP listener accepts station sources by ID and uses one reserved desktop source. The desktop project provides both the CLI and the persistent desktop agent. Stations announce channels through the same handshake. The shipped ESP32 sketch supplies sensor readings and declares zero output channels. [Source map](FILES.md)

## Data flow

```text
ESP32 readings ───┐
Desktop agent ────┴─ TCP ── Kernel ── GPIO / desktop commands
                              │
Web / bots / CLI ─── HTTP ────┤
                              ├── snapshots and notifications over SSE
                              └── per-concern JSON and daily CSV
```

| Boundary | Contract |
|---|---|
| Commands | Endpoints parse input. Application services coordinate domain rules and hardware adapters. AI tools call the same application operations. Keep device decisions in the Kernel. |
| Events | The in-process bus announces completed changes. Snapshot subscribers get coalesced updates through a capacity-one queue. Notification streams have their own bounded queues. |
| Composition | Register services in `CortanaKernel/Program.cs`. Alias the same singleton when a hosted service is also injected. Register lazy dependencies explicitly. Startup materializes the endpoint graph. |
| HTTP | Application routes use the shared API key. The root, health probe, OpenAPI document and Scalar are public. Newly mapped application routes default to keyed access. Use the nginx `/api/` prefix when accessing the Kernel through the dashboard host. |
| Desktop TCP | Both peers send newline-delimited JSON. The agent announces its channels and facts, then sends pings, readings, activity and fact updates. The Kernel sends commands with request IDs. Power commands and plain notifications acknowledge transport. Media and reminders return a correlated outcome. The TCP listener assumes trusted LAN or Tailscale peers. See [desktop compatibility and replies](review.md#desktop-protocol). |
| ESP32 TCP | Both sketches send newline-terminated JSON, and the station parser also accepts adjacent objects from older firmware. The output board announces its current output levels on each connection. The sensor station announces zero outputs and samples every five seconds, with a report on motion changes. On I²C failures check bus probing and sensor initialization before changing automation. |

## State that matters

| Area | Behavior to preserve |
|---|---|
| Fabric | A channel is identified by source **and** channel name. A device can span channels and channels can have aliases. Any active channel makes the group read On. Stable registration IDs connect history, warnings and binds. |
| Devices | Switch sends the requested output state. Pulse sends On, waits for its configured duration, then sends Off. A pending release is saved before pressing and retried after reconnect if needed. Registrations can share outputs and choose their own mode and status sensor. An Off dependency receives the first Off request, and the parent switches off after the configured delay even if that request fails. |
| Desktop | The agent announces and sends `desktop_connected` as a normal Boolean reading. The shared sensor option **Report Off when unavailable** lets any registered On/Off sensor read Off without a sample, including after its source disconnects. Desktop commands are independent of device registrations. |
| Presence | Motion can start presence. The desktop can sustain existing presence. A missing idle marker is unknown. A disconnected source loses its readings. |
| Automation | A serialized evaluation applies binds. The one-second tick handles expiries. Manual holds, sleep and fullscreen activity affect decisions. Warning rules use separate firing and clearing margins. |
| Storage | Under `~/.config/cortana/CortanaKernel/`, JSON holds registrations, channels, rules, settings, schedules, notes, memory, conversations and day summaries. `History/YYYY-MM-DD.csv` has its own header. Adding a metric widens the current day by atomic replacement. New rows include offsets. Summaries exclude ambiguous legacy intervals and gaps longer than 65 minutes. |
| Compatibility | Seed missing registrations additively. Keep legacy presence-role migration, stable IDs and user-edited triggers. Bind/warning reset is explicit. Settings readers skip retired enum names. Only registered latching outputs with restorable state are reasserted on boot. |
| Assistant | Owner memory is privileged. Untrusted conversations get read-only tools. Volition and morning greeting are separate opt-ins. Quiet is temporary. Daily summaries live in History. Personal recall excludes generated wrap-ups. Narrative composition gets no tools. A local `Prompt.txt` overrides the shipped prompt. |
| Notifications | The Kernel persists the latest inbox entry for each source and type in `Notifications.json`. Core controls notification delivery globally, and Settings filters sources and destinations. Under Notifications, Hardware alert levels configure disconnect and reconnect importance separately. The Android foreground service maintains live status and promotes Messages-level entries. Tapping an inbox entry in Android starts a chat with a tool-free introduction from Cortana and the original notification as reference. |
| Service logs | Diagnostic output goes to the owning service's systemd journal. The Kernel logs desktop agent connections and disconnects there. The dashboard's Logs page has separate Service logs and Inbox tabs. |
| Web | String component parameters need Razor binding, e.g. `Current="@_tab"`. Update the service-worker cache version when changing cached assets. On narrow screens, the bottom bar links to the Menu page for the remaining destinations. |

## Desk activity with Hypridle

Use a listener dedicated to reporting input. Keep the existing timeout you want for Desk Activity. `ignore_inhibit` applies only to this listener, so Keep Awake can suppress locking and suspend without changing what counts as desk activity.

```ini
listener {
    timeout = 300
    ignore_inhibit = true
    on-timeout = cortana idle on
    on-resume = cortana idle off
}
```

Restart Hypridle after editing the listener so the running daemon reads the change. For the systemd user unit, run `systemctl --user restart hypridle.service`.

Desk Activity follows the most recent `cortana idle` callback. Idle off gives **On** and idle on gives **Off**. Keep Awake changes Caelestia’s idle mode through Quickshell IPC. The input-only listener keeps callbacks running independently of that mode. With Caelestia unavailable, Keep Awake starts the transient user unit `cortana-keep-awake.service` to hold a logind `idle:sleep` inhibitor. Inspect the lock with `systemd-inhibit --list` and release it with `cortana pc keep-awake off`.

The fallback requires a running systemd user manager and permission to acquire a sleep inhibitor without an authentication prompt. On a headless boot with no login session, check the host's logind and polkit configuration if the unit fails. The unit's errors are available in `journalctl --user -u cortana-keep-awake.service`.

`cortana idle` writes `$XDG_RUNTIME_DIR/cortana/idle`. The agent can still read the old marker until the next callback so an upgrade preserves the current reading.

## Verify a change

Build the tracked solution with `dotnet build Cortana.slnx --no-restore -m:1 -nr:false -p:UseSharedCompilation=false` after restoring packages. The ignored `Cortana.Tests/` harness is local to the verification workspace. Where present, build it separately with `dotnet build Cortana.Tests/Cortana.Tests.csproj --no-restore -m:1 -nr:false -p:UseSharedCompilation=false`, then run `Cortana.Tests/run-isolated.sh`. The runner uses Bubblewrap with only loopback, an empty home, read-only build artifacts and temporary storage. If the host ASP.NET Core runtime is installed separately, set `CORTANA_TEST_ASPNET` to its `Microsoft.AspNetCore.App` framework directory.

For the browser fixture, set `CORTANA_TEST_BROWSER` to a Brave installation directory, `CORTANA_TEST_PLAYWRIGHT` to the installed `playwright-core` directory, and `CORTANA_TEST_BLAZOR_ASSETS` to the SDK's ASP.NET Core `_framework` assets directory. The fixture starts the actual Razor pages against a loopback fake API and opens a fresh headless browser profile.

## Updating the Pi

Push to `main`, then run `cortana update` in a shell on the Pi. The Pi fast-forwards its checked-out branch, refreshes the systemd user unit files and restarts Cortana. The units publish on start. Each service writes its app to a fixed directory under `~/.local/share/cortana/apps/` and uses its own build cache under `~/.cache/cortana/`.

## First rollout checklist

Kernel startup can restore configured local switch outputs and evaluate enabled automation. The device model upgrade archives the old registrations as `Registrations.json.before-device-reset` and starts with an empty device list. Retained sensors and history stay in place. Old output values stay in `Channels.json`, and the new registrations use `DeviceChannels.json`. Check board pin mappings and configure each device from its announced outputs before testing on a live load.

1. Push `main`, then run `cortana update` on the Pi. If the installed wrapper still uses the former release script, refresh the checkout once and call the updated wrapper directly:

   ```bash
   cd ~/Cortana
   git pull --ff-only origin main
   rollout_started=$(date --iso-8601=seconds)
   ./CortanaKernel/Scripts/cortana update
   ```

   Expect `Cortana updated`. If a service fails to build or start, inspect `cortana log <service>`.

2. Leave the v1 desktop agent connected for the first check. From the desktop, run `cortana pc` twice at least 35 seconds apart. Verify numeric readings, advancing uptime, newer metrics and facts timestamps, and a steady connected-since time. Confirm Station Motion changes in Sensors when you walk past the sensor. On the Pi, examine only new Kernel messages:

   ```bash
   journalctl --user -u cortana-kernel --since "$rollout_started" --no-pager
   ```

   Expect zero new `$.values.name` errors or desktop malformed-frame summaries. Test public health and OpenAPI through the dashboard's `/api/` prefix. A keyless `GET /api/snapshot` should return 401. Use read-only checks for device states and registered outputs.

3. Restart the desktop agent service from the updated desktop checkout. With already-playing media, run `cortana pc pause` twice and `cortana pc play` once. Expect paused, paused and playing. Repeat with no player and expect a clear failure. With fullscreen/DND inactive, use **Devices → computer → Remind** and press **Done** within 25 seconds. Dismiss a second reminder and verify it never counts as Done.

4. In the dashboard open and refresh `/quick/lamp` and `/quick/sleep`, then navigate Back. Expect no write or state change. In **Hardware → Devices**, inspect the computer and group editors and cancel. Check source/channel pairs and the supply choice. For schedule timing, use **Utility → Schedules** and create a daily `SendNotification` action for the next local minute. Verify one recorded outcome and a next occurrence on the following day. Disable the fixture schedule afterward.

5. Install the Android debug APK and pair using the private `/api/` URL and existing key. Verify the timestamp while on Wi-Fi and cellular over Tailscale. Temporarily disconnect the tunnel and confirm the app shows a failed refresh with stale status, then reconnect. Check Quick Settings toggles with notification permission denied. Enable Android alerts in dashboard Settings, grant permission, background the companion and verify a timestamp change and a harmless alert. Repeat with the phone locked. Use the fake Kernel for action-count checks or explicitly select a physically verified non-shared load for a hardware check.

6. On the Pi, check the Kernel and Web unit statuses and the units' startup configuration. If using the bots, check **Core → Integration health**, run a read-only Telegram command and a Discord slash command, and verify Discord mentions, guild membership and voice events after reconnect. Confirm the optional bots you want at boot are individually enabled. Keep the existing boot path until the user units have been verified at a later planned boot.
