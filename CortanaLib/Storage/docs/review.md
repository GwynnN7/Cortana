# Implementation review

Use the [roadmap](roadmap.md) for priorities and the [developer guide](DEV.md) for verification and rollout commands. This review records current behavior, the evidence available, and what remains to check.

## Audit baseline

The December 2, 2026 audit at `c6d8097` found 19,485 desktop fact parse errors in 20,839 Kernel journal entries, stale facts after the initial desktop handshake, and an unresolved PC power-feed registration. It also found missed calendar occurrence logic and duration summaries that depended on the current sampling cadence. Those findings drove the fixes below. Production observations use read-only probes unless a live action is explicitly described.

## Desktop power

The hardware editor preserves channel source and ID pairs, pulse configuration, and the PC supply relationship. The Kernel distinguishes a registered supply, an explicitly independent PC and an unresolved legacy mapping.

A direct manual **Power Off** requests shutdown from the connected desktop. Its countdown starts when that connection closes and defaults to 60 seconds. A reconnect, an overlapping On request or an intervening reboot or suspend cancels the cutoff. The desktop agent's disconnect is the timing signal. The Kernel leaves the feed on for an already offline desktop, an unresolved feed, and Room or automation requests that would cut that feed.

**Still open.** Verify the configured feed and the timed sequence on the installed hardware. A future automatic cutoff would need an independent shutdown signal and a controlled hardware check.

## Desktop protocol

The agent and Kernel share typed v1 frames, bounded framing, and per-connection correlation for replies. The UI and CLI expose connected-since, last readings and facts, and command outcomes. Compatibility fixtures cover fragmentation, Unicode, oversized frames, out-of-order replies and reconnects. The live Kernel currently sees the desktop online with reading and fact timestamps and an online station.

**Rollout check.** After a change to the Kernel, agent or station firmware, observe two metrics cycles, advancing uptime, a station motion change and the absence of new fact parse errors in the Kernel journal. Use the existing v1 compatibility fixture before introducing another protocol change.

## Desktop controls

Pause and Play target the player behind the displayed track when available and report the resulting state. The live desktop advertised both media commands and Remind. A live Play command succeeded during development. Reminders use a 25-second window and a correlated Done action.

The Linux tray opens `cortana.desktop`. Its native menu offers Show, Lamp, Sleep, Restart and Quit. Tests exercised the launcher and toggles against fixtures. Restart and Quit were verified on the live user service.

**Still open.** Verify pause, resume, and Done versus dismissal with the owner’s usual player and notification daemon. Keep a hotkey or additional desktop controls in the experiment list until there is a specific workflow for them.

## Android companion

The companion keeps its pairing in the Android Keystore-backed private store. It provides dedicated Lamp and Sleep controls, configurable Quick Settings tiles, and a widget. A tap reads the current state and requests its opposite over the private Kernel API. The actual dashboard opens in a themed Custom Tab. Web shortcut visits, reloads and Back were checked for zero writes.

Android maintains one foreground notification. Its status line shows desktop activity, or Idle when the desktop is offline. Status changes and alerts share the private event stream. Alert text appears in the notification title. The live Kernel responded with an enabled status event. Browser push remains an independent destination for occasional alerts. The emulator verified status and alerts while the app was backgrounded, swipe-to-restore, and widget and tile actions. The APK has been installed on the Pixel 7.

### Android build setup

Use the Android Studio JDK and installed Android SDK. [Android build instructions](../../../CortanaAndroid/README.md#build)

```bash
export JAVA_HOME="/var/lib/flatpak/app/com.google.AndroidStudio/current/active/files/extra/jbr"
export ANDROID_HOME="$HOME/Android/Sdk"
export PATH="$JAVA_HOME/bin:$ANDROID_HOME/platform-tools:$PATH"
cd CortanaAndroid
./gradlew --offline assembleDebug testDebugUnitTest
```

The debug APK is `CortanaAndroid/app/build/outputs/apk/debug/app-debug.apk` from the repository root.

### Phone acceptance

Measure event-to-display delay with the Pixel locked and idle, and while changing networks over Tailscale. Check tunnel loss and reconnect, expired or missed alerts, duplicate deliveries, the lock-screen widget, and tile behavior with notification permission denied. Consider a separate push provider only if this measurement shows a gap worth addressing.

## Calendar schedules

Daily and weekly occurrences use durable claims, the configured local timezone, a one-hour catch-up window, forward handling of spring gaps and a single occurrence on fall-back. Local tests cover boundaries, late wakes, restart, clock reversal and concurrency.

**Still open.** Confirm the Pi's configured timezone and use a harmless notification schedule to observe a single due occurrence and the next day’s advertised time. The live schedule list was empty at review time.

## Durable state

Confirmed relay writes are reconciled after partial failures and unconfirmed outputs are marked uncertain. Pulse completion waits for both edges. Atomic JSON writes preserve unreadable originals and CSV widening is staged adjacent to the current file. Fault-injection fixtures exercised writes and recovery.

**Still open.** Verify GPIO failure behavior on a safe load or bench setup when one is available. Observe persistence across routine Pi deployment. Keep the PC power check separate from relay fault testing.

## History and sessions

History uses offset-bearing timestamps and local-midnight boundaries. Durations and coverage come from observed intervals. Gaps and ambiguous legacy timestamps are accounted for. Logs includes the desktop session digest and weekday heatmap. Daily sensor summaries remain in History. Old generated wrap-ups are excluded from Memory and recall.

**Still open.** Compare coverage around a DST boundary and one coding or gaming session against the retained Pi files. Keep end-of-session prompts optional until the on-demand view proves useful.

## Dashboard feedback

The dashboard preserves drafts on failed saves, keeps layout reads free of writes, reports history failures with Retry, and provides keyboard dialog focus and Escape handling. Computer metrics use the same card on Dashboard, Devices and Sensors. Android and web show contextual moods. Reviewing a concern dismisses its Worried badge while preserving the active issue in Logs. A new occurrence can raise it again. Acknowledgements are held in memory until the Kernel restarts.

**Conditional check.** If the optional passcode is configured, verify sign-in after closing and reopening the owner’s browser. The browser fixtures cover the editing and shortcut regressions.

## Releases

`cortana update` on the Pi fast-forwards the checkout, reloads the user units, and restarts Kernel, Web and the enabled or running bots. Unit builds publish to fixed directories and exclude legacy `out/` sources. The isolated release fixture confirmed that a failed pull exits before reloading or restarting services. The live Kernel returned the new mood fields and an enabled Android status event. After the Web unit finished starting, the dashboard returned 200 and served the current service worker.

**Still open.** Confirm Kernel and Web again at the next planned boot. The Kernel unit wants Web, while optional bots have independent boot enablement. Check the Web journal if the reverse proxy returns 502 during a build. [Pi rollout checks](DEV.md#first-rollout-checklist)

## Resource use

One-shot asks bypass conversation locks, idle gates are reclaimed, and subprocess output is bounded and drained concurrently. Local tests cover large output and timeout cleanup. Measure Kernel RSS and journal write rate over representative live use before further tuning.

## Integration health

Bot controls distinguish outbound delivery, process state, connection health and keyed command outcomes. Telegram polling recovers from bootstrap and polling errors in the local fixture. Discord requests the intents its handlers use. The final live snapshot reported both bot services running.

**Still open.** Verify Telegram and Discord reconnect, slash commands, mentions and member or voice events. Topic ownership and extra identity prompts remain deferred for the private single-member Telegram Home group.

## Maintenance

- **Access.** Public root, health, OpenAPI and Scalar are explicit in the route configuration. Application routes default to API-key access. The live health route returned 200 and a keyless snapshot returned 401.
- **Package contents.** Shared publishing includes the prompt. Desktop publishing also includes the two PNG portraits it consumes. The old ICO and audio file have no tracked runtime consumers. ASP.NET Core OpenAPI is an explicit dependency and supplies the underlying OpenAPI library transitively.
- **Portability of tests.** The current .NET and browser verification harness is ignored by Git. Retain sanitized fixtures and a reproducible runner in the repo or CI so another checkout can run the critical protocol, power, persistence and schedule regressions. Android unit tests are tracked.
- **Sensor labels.** The ENS160 reports equivalent CO₂. Use eCO₂ or equivalent CO₂ consistently in the UI, summaries and history labels while preserving the `co2` ID and stored samples.
- **Hardware identity.** The station and desktop protocol uses the private network as its trust boundary. Revisit provisioned device identity if access expands.

## Future experiments

| Idea | Smallest useful experiment |
|---|---|
| Desktop controls | Bind an existing CLI action to a local hotkey. Add volume, brightness or window actions for a recurring use case. |
| Richer desktop context | Try game or artist totals at the chosen activity-detail level. Collect Discord voice duration with opt-in if there is a concrete question. |
| Attention and rhythm | Keep Off, timed Quiet, sleep suppression and a separate morning greeting opt-in. Test message spacing and novelty only if the owner wants more unsolicited updates. |
| Ventilation, weather and sleep | Compare equivalent CO₂ trends with annotated window openings. Add weather or sleep prediction for a validated question. |
| Station LED and voice | Define an acknowledged station output before adding LED control. Demonstrate a useful push-to-talk action before adding a persistent voice listener. |
