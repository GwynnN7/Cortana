# Roadmap

Each row links to the implementation scope and acceptance checks in [review.md](review.md). Priorities reflect the owner’s private LAN/Tailscale deployment, single-member Telegram Home group, and preference for a more capable desktop and native Android controls.

## P0 · Protect devices and repair the desktop link

| Deliverable | Done when |
|---|---|
| [Desktop power and registration editing](review.md#desktop-power) | Editing a device preserves its wiring. A group cannot cut a verified PC supply early. |
| [Desktop protocol](review.md#desktop-protocol) | PC facts refresh, fragmented frames parse, and a reconnect cannot cancel another connection’s replies. |

## P1 · Desktop and phone workflows

| Deliverable | Done when |
|---|---|
| [Desktop controls and feedback](review.md#desktop-controls) | The user can pause/resume music, see the result and acknowledge a desktop notification. Older agents keep working. |
| [Shortcuts and native Android](review.md#android-companion) · [Build setup](review.md#android-build-setup) | Opening a web link has no side effect. A phone shortcut performs one intended action, and screen-off alert latency is measured on the owner’s phone. |
| [Calendar schedules](review.md#calendar-schedules) | Daily and weekly occurrences fire once across timer delay, restart and clock changes. |
| [Output and persistence failures](review.md#durable-state) | The Kernel reports partial relay writes and failed saves accurately. |

## P2 · Reliability and usability

| Deliverable | Done when |
|---|---|
| [History and session summaries](review.md#history-and-sessions) | Historical durations survive cadence changes. A desktop session digest and weekday heatmap report coverage. |
| [Dashboard feedback and accessibility](review.md#dashboard-feedback) | A failed load preserves preferences, a failed save preserves the draft, and dialogs work by keyboard. |
| [Release and rollback](review.md#releases) | A restart launches a previously verified artifact. The last working release can be restored. |
| [Bounded resource use](review.md#resource-use) | Short-lived AI conversations and verbose processes have bounded memory costs. |
| [Bot health and feature usage](review.md#integration-health) | Operators can distinguish notification settings, connection health and successful commands. |
| [Access decisions and package cleanup](review.md#maintenance) | The documented route policy matches runtime. Unused payloads and dependencies have an explicit disposition. |

## Implementation status · December 2, 2026

All verification below uses loopback services, isolated temporary state or hardware fakes. Hardware, installed services and phone display remain unverified.

| Deliverable | Local implementation and verification | Remaining |
|---|---|---|
| Desktop protocol | Shared v1 wire types, bounded framing, typed facts and readings, reply ownership per connection, timestamps and last outcome. Loopback fixtures cover split and coalesced frames, Unicode, oversized frames, out-of-order replies and station reconnect. | Roll out the Kernel with the deployed v1 desktop and station. Observe two metrics cycles, advancing uptime, station motion and the journal. |
| Desktop power | The editor carries the full wiring record. The Kernel differentiates unresolved, independent and registered supplies and covers direct, alias, group and automatic paths. Fake cutoff tests cover grace, cancellation and uncertain shutdown. | Confirm the installed feed. Production keeps the supply on because loss of the agent or ICMP response cannot verify that the OS finished shutting down. Room Off includes the supply and is blocked on this configuration until a reliable shutdown signal is available. |
| Desktop controls | Explicit Pause and Play, capability negotiation and actual player-state feedback through the dashboard, CLI and AI command surface. Reminders use a 25-second Done action with correlation, expiry, DND and plain notification fallback. | Test the installed player and desktop notification daemon after deployment. |
| Web shortcuts and Android | Headless browser GET, prerender, refresh and Back produced zero writes. Deliberate clicks used explicit states. The Compose app pairs once, shows timestamped status, pins explicit desired-state actions and uses Status and Alerts notification channels with contextual permission. The private Android notification stream runs in the foreground. Debug build and loopback tests passed. | Decide how to deliver during screen-off or Doze. Measure provider acceptance and handset display separately after pairing a real phone. |
| Calendar schedules | Durable occurrence claims, a one-hour catch-up window, forward gap and single fall-back policies. Tests cover due boundaries, late wakes, restart, clock reversal, enablement and concurrent claims. | Verify the Pi's local timezone and observe an explicitly chosen harmless schedule during rollout. |
| Output and persistence | Confirmed channels are reconciled on partial writes. Failed channels surface as uncertain. Pulse completion waits for both edges. Atomic JSON writes preserve unreadable originals. CSV widening completes beside the original. Fault-injection tests cover failed writes, replacement and state recovery. | Hardware results, SDK behavior on real relay faults, and persistence across a Pi rollout require live checks. |
| History and sessions | Offset-bearing history, locally resolved midnight boundaries, observed duration and coverage, and a coding/gaming digest and weekday heatmap in Logs. Fixtures cover cadence changes, gaps, ambiguous legacy timestamps and 23/25-hour days. | Compare summary coverage and sessions against the owner's retained history after deployment. |
| Dashboard | Typed history errors with Retry, layout reads without writes, saved empty layouts, optimistic rollback after a failed layout write, retained Hardware drafts, keyboard dialogs and mobile sign-out at 860 px. The browser fixture checked focus, Escape and one successful retry after a rejected save. | Check optional passcode persistence on the owner's browser. |
| Release and rollback | Both Pi deployment entry points stage and verify versioned artifacts. Restart uses the active executable. A disposable release fixture covers build failure, readiness failure, rollback and restart. Bots can be enabled independently. | Deploy and check boot units and readiness on the Pi. Retire only the legacy Cortana invocation after verification. |
| Bounded resources | One-shot asks bypass conversation gates. Idle gates are reclaimed when the final user leaves. Child output is drained concurrently with bounded storage and timeout cleanup. | Compare journal rate and RSS over a representative live interval. |
| Bot health | Telegram backoff and recovery use the library's receiver. Discord uses intents required by its handlers. Core separates outbound settings, process and connection status, and counts keyed command outcomes by surface. | Verify real Telegram/Discord reconnection, slash commands, mentions, and member and voice events. |
| Access and packaging | Public root, health, OpenAPI and Scalar are explicit. New application routes default to API-key access. Pi packages keep the prompt. Desktop packaging also keeps its JPEG. The OpenAPI dependency comes from ASP.NET Core. | Keep device identity provision deferred while connectivity remains private. |

### Local verification

- `dotnet build Cortana.slnx --no-restore -m:1 -nr:false -p:UseSharedCompilation=false` builds the tracked projects. The local verification suite is built separately from the ignored `Cortana.Tests/` project.
- `Cortana.Tests/run-isolated.sh` passed 47 tests, including the optional headless browser checks. Set the runtime and browser asset mounts documented in the [developer guide](DEV.md#verify-a-change).
- `Cortana.Tests/release-fixture.sh` passed staged publish, failure recovery, manual rollback and restart without rebuild.
- `./gradlew --no-daemon --offline assembleDebug testDebugUnitTest` passed six Android unit tests in an isolated namespace. The debug APK is under `CortanaAndroid/app/build/outputs/apk/debug/`.
- Release publishes of Kernel and Desktop retained the shipped prompt. The Desktop package also retained its JPEG.

## Ideas

| Possible direction | Evidence needed before expansion |
|---|---|
| [Desktop hotkey, widget and richer controls](review.md#desktop-controls) | Start with the CLI hotkey. Add volume, brightness or window actions when the first media command proves useful. |
| [Games, artists and Discord voice time](review.md#future-experiments) | A concrete session question that current activity categories cannot answer. |
| [Attention budget, curiosity and learned rhythm](review.md#future-experiments) | The owner opts into unsolicited speech and can identify messages worth receiving. |
| [Weather, ventilation and sleep prediction](review.md#future-experiments) | Labeled observations support the proposed inference. |
| [Station LED and voice interaction](review.md#future-experiments) | A useful interaction justifies firmware or audio infrastructure. |
