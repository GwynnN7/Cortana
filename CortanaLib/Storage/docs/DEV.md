# Developer guide

[Source map](FILES.md) · [Roadmap](roadmap.md) · [Implementation review](review.md)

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
| ESP32 TCP | The shipped sketch sends newline-terminated objects. The legacy station parser also accepts adjacent objects. The sketch announces zero outputs. On I²C failures check bus probing and sensor initialization before changing automation. |

## State that matters

| Area | Behavior to preserve |
|---|---|
| Fabric | A channel is identified by source **and** channel name. A device can span channels and channels can have aliases. Any active channel makes the group read On. Stable registration IDs connect history, warnings and binds. |
| PC power | The machine registration’s `PoweredBy` identifies its supply. A protected cutoff requires verified OS shutdown and the grace interval. A later overlapping On cancels a pending cut. The current agent cannot verify completed shutdown, so automatic supply cutoff stays blocked. Legacy null mappings require an explicit supply selection or independent-power declaration. [Power review](review.md#desktop-power) |
| Presence | Motion can start presence. The desktop can sustain existing presence. Missing or pre-suspend idle information is unknown. A disconnected source loses its readings. Hypridle can report idle transitions through `cortana idle on/off`. |
| Automation | A serialized evaluation applies binds. The one-second tick handles expiries. Manual holds, sleep and fullscreen activity affect decisions. Warning rules use separate firing and clearing margins. |
| Storage | Under `~/.config/cortana/CortanaKernel/`, JSON holds registrations, channels, rules, settings, schedules, notes, memory, conversations and day summaries. `History/YYYY-MM-DD.csv` has its own header. Adding a metric widens the current day by atomic replacement. New rows include offsets. Summaries exclude ambiguous legacy intervals and gaps longer than 65 minutes. |
| Compatibility | Seed missing registrations additively. Keep legacy presence-role migration, stable IDs and user-edited triggers. Bind/warning reset is explicit. Settings readers skip retired enum names. Channel beliefs are reasserted on boot. |
| Assistant | Owner memory is privileged. Untrusted conversations get read-only tools. Volition and morning greeting are separate opt-ins. Quiet is temporary. Silent wrap-up computes a digest locally. Narrative composition gets no tools. A local `Prompt.txt` overrides the shipped prompt. |
| Notifications | Web Push updates a status notification with temporary overlays. A provider accepting a send is distinct from a phone displaying it. Telegram and Discord notification switches control outbound delivery. The Android alert stream is keyed and runs while the companion is open. |
| Web | String component parameters need Razor binding, e.g. `Current="@_tab"`. Update the service-worker cache version when changing cached assets. The narrow layout uses the Dashboard More grid for secondary pages. |

## Verify a change

Build the tracked solution with `dotnet build Cortana.slnx --no-restore -m:1 -nr:false -p:UseSharedCompilation=false` after restoring packages. The ignored `Cortana.Tests/` harness is local to the verification workspace. Where present, build it separately with `dotnet build Cortana.Tests/Cortana.Tests.csproj --no-restore -m:1 -nr:false -p:UseSharedCompilation=false`, then run `Cortana.Tests/run-isolated.sh`. The runner uses Bubblewrap with only loopback, an empty home, read-only build artifacts and temporary storage. If the host ASP.NET Core runtime is installed separately, set `CORTANA_TEST_ASPNET` to its `Microsoft.AspNetCore.App` framework directory. Run `Cortana.Tests/release-fixture.sh` for the isolated release workflow.

For the browser fixture, set `CORTANA_TEST_BROWSER` to a Brave installation directory, `CORTANA_TEST_PLAYWRIGHT` to the installed `playwright-core` directory, and `CORTANA_TEST_BLAZOR_ASSETS` to the SDK's ASP.NET Core `_framework` assets directory. The fixture starts the actual Razor pages against a loopback fake API and opens a fresh headless browser profile.

## Release layout

The Pi release script stages all four application packages under `~/.local/share/cortana/releases/`. User units execute the selected `current` artifact. `cortana rollback` on the Pi or `cortana deploy --rollback` on the desktop restores the previous compatible artifact. The release script runs readiness checks over loopback. Keep the existing dotenv and state under `~/.config/cortana/`. Deploy the Kernel first so the deployed v1 desktop and station can reconnect. The desktop agent is released separately.


## First rollout checklist

Kernel startup can restore relay outputs and evaluate enabled automation. On the Pi, make a private backup of `~/.config/cortana/`. Review the saved registrations, channel states and enabled rules before activation. Confirm the physical PC feed and its aliases from the wiring. In Hardware, an existing null supply should appear as unresolved. A verified shared feed still needs an independent shutdown signal before automatic cutoff can be used.

1. Push the chosen branch. Update the Pi checkout with a fast-forward and stage the release from the updated tree. With `revamp` published, the Pi commands are:

   ```bash
   cd ~/Cortana
   git status --short
   git fetch origin revamp
   git merge --ff-only FETCH_HEAD
   rollout_started=$(date --iso-8601=seconds)
   ./CortanaKernel/Scripts/release deploy
   ```

   Review local changes before merging if the status output lists any. Expect an active release message. The first activation retains runnable legacy `out/` packages when available. `./CortanaKernel/Scripts/release rollback` restores the previous compatible artifacts if an application regression appears after readiness succeeds.

2. Leave the v1 desktop agent connected for the first check. From the desktop, run `cortana pc` twice at least 35 seconds apart. Verify numeric readings, advancing uptime, newer metrics and facts timestamps, and a steady connected-since time. Confirm Station Motion changes in Sensors when you walk past the sensor. On the Pi, examine only new Kernel messages:

   ```bash
   journalctl --user -u cortana-kernel --since "$rollout_started" --no-pager
   ```

   Expect zero new `$.values.name` errors or desktop malformed-frame summaries. Test public health and OpenAPI through the dashboard's `/api/` prefix. A keyless `GET /api/snapshot` should return 401. Use read-only checks for the shared supply.

3. Restart the desktop agent service from the updated desktop checkout. With already-playing media, run `cortana pc pause` twice and `cortana pc play` once. Expect paused, paused and playing. Repeat with no player and expect a clear failure. With fullscreen/DND inactive, use **Devices → computer → Remind** and press **Done** within 25 seconds. Dismiss a second reminder and verify it never counts as Done.

4. In the dashboard open and refresh `/quick/lamp` and `/quick/sleep`, then navigate Back. Expect no write or state change. In **Hardware → Devices**, inspect the computer and group editors and cancel. Check source/channel pairs and the supply choice. For schedule timing, use **Utility → Schedules** and create a daily `SendNotification` action for the next local minute. Verify one recorded outcome and a next occurrence on the following day. Disable the fixture schedule afterward.

5. Install the Android debug APK and pair using the private `/api/` URL and existing key. Verify the timestamp while on Wi-Fi and cellular over Tailscale. Temporarily disconnect the tunnel and confirm the app shows a failed refresh with stale status, then reconnect. Deny notification permission first and confirm status and pinning still work. Grant permission, show the Status notification and use Refresh. Enable Android alerts in dashboard Settings and verify a harmless test notification while the app is open. Use the fake Kernel for action-count checks or explicitly select a physically verified non-shared load for a separate hardware check. Screen-off delivery remains open until a background delivery method is selected and measured.

6. On the Pi, check the Kernel and Web unit statuses, the active release pointer and the units' startup configuration. If using the bots, check **Core → Integration health**, run a read-only Telegram command and a Discord slash command, and verify Discord mentions, guild membership and voice events after reconnect. Confirm the optional bots you want at boot are individually enabled. Keep the existing boot path until the user units have been verified at a later planned boot.
