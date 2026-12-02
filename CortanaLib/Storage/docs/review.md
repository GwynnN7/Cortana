# Implementation review

Use the [roadmap](roadmap.md) to choose one item. Each section gives the observed behavior, the code to change and an acceptance check. Locations refer to audit commit `c6d8097`. Short paths beginning with `Application/` or `Infrastructure/` are under `CortanaKernel/`. Paths beginning with `Components/` or `wwwroot/` are under `CortanaWeb/`.

## Audit baseline

| Evidence on December 2, 2026 | Engineering consequence |
|---|---|
| Local and Pi revisions matched. All four Cortana user services were active. The ESP32 and desktop each had an established connection. | Exercise mixed versions during release. The desktop and Pi ship independently. |
| Kernel journal, Nov 18 12:45 to Dec 2 12:35 CET: 19,485 desktop fact parse errors in 20,839 entries. Device writes by origin: 272 automation, 19 web, 6 desktop. | Fix the protocol and preserve reliable automatic switching first. These are writes, not counts of users or sessions. |
| Live API: 4 sources, 5 devices, 21 physical/virtual sensor registrations plus 1 composite, 1 bind, 1 warning, 0 schedules. Disk: 1 note, 9 memory entries, 1 saved web conversation with 4 messages, 94 day summaries. | Use the installed shapes as sanitized fixtures. Retained objects do not measure feature lifetime usage. |
| 67,182 samples across 96 daily CSVs, 6.7 MiB total. Pi had 3.1 GiB available RAM, no swap in use and 9.3 GiB disk free. Recent median recorded CPU was 0.9%. | Keep per-day files, one Kernel, shared physical-channel state and bounded snapshot streams. Prioritize correctness over a database migration. |
| Nginx recorded 815 requests from Nov 18 through Dec 2, including 23 for `/api/computer` and 8 for `/api/devices/lamp`. | Direct clients and navigation inside a Blazor circuit are absent from this count. |
| The audit used read-only GETs, journals and stored data. Physical wiring, phone display receipts, hardware failures and past missed schedules were unverified. | Use fake clocks, sockets, writers and temporary stores for fault cases. Report actual hardware results separately during rollout. |

## Desktop power

**Evidence.** Live `GET /registrations` and `Registrations.json` showed `computer.poweredBy = null`. Power and Room both include `raspberry/pin23`. Defaults set the relationship to Power. The guard reads that relationship. The editor rebuilds every channel with the first source and drops `Pulse` and `PoweredBy`. The audit could not establish which edit created the live value.

**Implement.** In `CortanaWeb/Components/Pages/Hardware.razor` (`Edit`, `SaveDevice`), edit a copy of the complete record and retain each `ChannelRef(Source, Channel)`. Expose the supply relationship for a computer. In `CortanaKernel/Domain/Fabric/Fabric.cs` validate supply references on update/removal. Distinguish a verified independent machine from an unresolved legacy mapping. Offer an explicit repair for the latter and require the operator to identify the actual feed. Never infer wiring from a pin number. In `Application/DeviceService.cs` route direct, alias, group and automatic cuts through the same check. Treat ambiguous PC power as a configuration error wherever the target is a candidate supply. Account for an agent disconnect while the OS is still running.

**Accept.** With fake writers, rename an icon on a pulsed device, a multi-source group and a powered computer. All hidden settings and channel pairs survive reload. For a confirmed feed, Room Off waits for shutdown and grace, an overlapping On cancels cutoff, and failed/uncertain shutdown leaves the feed on. An old null mapping surfaces a repair message. Confirm the installed feed with the owner before any physical test.

## Desktop protocol

**Evidence.** `CortanaDesktop/Agent.cs:216` sends numeric readings and string facts separately. `CortanaLib/Contracts/Protocol.cs` defines both under `values`. `CortanaKernel/Infrastructure/Network/DesktopComputerEndpoint.cs:18` deserializes every frame into a type whose `Values` requires doubles. The journal repeatedly reports conversion failure at `$.values.name`. Initial hello facts mask stale subsequent facts. `ConnectionServer.cs:54` reads the hello in one receive. `DesktopComputerEndpoint.Dropped` cancels the shared pending table when a previous socket closes.

1. Dispatch on frame type first. Share command/reply DTOs in CortanaLib and decode facts and readings through their existing typed contracts. Keep v1 hello, welcome, ping, activity, command IDs and the deployed agent’s facts shape. Preserve trailing bytes when hello and the first frame arrive together.
2. Bound frame size and handshake time. Accumulate through a complete delimiter, handle partial UTF-8 and loop until each write completes. Serialize concurrent sends per connection. Keep the station’s supported legacy framing working. Install the connection before dispatching buffered data.
3. Own requests, cancellation and send failures per connection. Ignore a late reply/close from a superseded peer. Distinguish disconnected, timed out, sent and completed. Preserve send-only acknowledgment for power commands whose agent can exit before replying. Summarize repeated parse errors with a count and last failure.
4. Surface last reading, last facts update, connected-since and last command outcome in `cortana pc` and the dashboard computer panel. Show stale values with their timestamp. Keep activity-detail preferences and fullscreen/DND behavior.

**Accept.** Loopback fixtures cover split hello, coalesced hello/reading, split Unicode, oversize frame, two concurrent replies out of order, old-peer disconnect during a new request and station reconnect. Pair the new Kernel with a captured-shape v1 fixture before releasing the desktop. During a later rollout observe two consecutive 30-second metrics cycles with advancing PC uptime, valid numeric readings and zero new `$.values.name` errors. Check the station still reports motion.

## Desktop controls

**First slice.** From the dashboard computer panel, pause playing media, resume it, and see an acknowledgment with the actual player state. This uses the agent’s existing playback observation and the existing Kernel command path.

| Component | Change |
|---|---|
| Agent | Add explicit pause and play operations to `CortanaDesktop/DesktopOs.cs`. Use fixed `playerctl` arguments. Advertise supported operations in an optional hello/facts field. Return structured outcomes for unsupported platform, missing player, timeout and success. |
| Kernel and clients | Extend `ComputerCommand`, `DesktopComputerEndpoint`, `MachineEndpoints` and the typed client. Expose supported operations in the computer view. Disable unavailable controls with a reason. Reuse the same action from CLI and AI via `CapabilityRegistry`. |
| Two-way notification | Add one “Done” action for a desktop reminder. Send a correlation ID and expiry. Return the choice as an agent event. Dedupe duplicate clicks, expire old actions, and honor DND. Plain notification delivery remains available on older agents. |
| Follow-up | Bind a desktop hotkey to the existing one-shot CLI. Promote a status widget, volume, brightness or window actions individually when there is a recurring use. Keep the current activity-detail setting in control of titles and artist data. |

**Accept.** Test old agent/new Kernel and new agent/old Kernel, no active player, disconnected agent and duplicate acknowledgment. Repeated Pause leaves playback paused. A command in flight during reconnect is never replayed automatically. A dismissed notification cannot be counted as Done.

## Android companion

**Decision.** Build a small native phone client for status, alerts and launcher shortcuts. Keep the dashboard for configuration and history. One existing browser subscription and three recorded send failures, including a 403 for an invalid JWT, justify measuring delivery. The audit established no phone display latency.

### Android build setup

Scaffold `CortanaAndroid/` from the command line with Kotlin, Compose and a checked-in Gradle wrapper. On this workstation, run the following in the host build shell to use Android Studio’s bundled JDK and the existing SDK:

```bash
export JAVA_HOME="/var/lib/flatpak/app/com.google.AndroidStudio/current/active/files/extra/jbr"
export ANDROID_HOME="$HOME/Android/Sdk"
export PATH="$JAVA_HOME/bin:$ANDROID_HOME/platform-tools:$PATH"
java -version
javac -version
```

The verified JDK is 25.0.4.1. Pin a Gradle wrapper version **at least 9.1.0** for Java 25 and choose an Android Gradle Plugin version compatible with that wrapper and the selected SDK. Keep workstation paths in the shell environment. From `CortanaAndroid/`, run `./gradlew --version` to confirm the JVM, then `./gradlew assembleDebug testDebugUnitTest`. Report the debug APK path and test results. [Gradle Java compatibility](https://docs.gradle.org/current/userguide/compatibility.html)

### Implementation and phone checks

1. **Fix web shortcuts first.** `CortanaWeb/Components/Pages/Quick.razor:33` toggles from component initialization. Render the target on navigation and issue a command on deliberate activation. Pass explicit desired state through `DeviceEndpoints` or `AutomationEndpoints`. Keep old shortcut URLs usable. Verify GET, prerender, refresh and browser Back perform zero writes.
2. **Native controls.** Pair once with the private Kernel base URL and existing API credential. Store credentials in app-private storage protected by Android Keystore. Use pinned shortcuts for explicit actions such as Lamp On and Sleep On. Resolve stable registration IDs, report deletion/offline state, and never queue a stale physical command for replay. Handle repeated intents and activity recreation without resubmitting. A pulse needs request deduplication at the Kernel or exclusion from the first shortcut set.
3. **Notifications.** Start with separate Status and Alerts channels, one replaceable status notification with a timestamp and Refresh action, and a deep link to the relevant web page. Offer permission in context on Android 13+. Keep controls usable when permission is denied. Use existing Kernel status content and notification policy. Add a native registration/delivery adapter alongside `CortanaKernel/Infrastructure/Push/PushService.cs` and the browser subscription contract. FCM is one option if the owner accepts an external push relay. Keep credentials and commands on the private API. Use foreground fetch/SSE for live views. Routine background status can be delayed in Doze. [Android notification setup](https://developer.android.com/develop/ui/compose/notifications/create-notification) · [Pinned shortcuts](https://developer.android.com/develop/ui/compose/system/shortcuts/creating-shortcuts) · [FCM delivery priority](https://firebase.google.com/docs/cloud-messaging/android-message-priority)
4. **Phone acceptance.** Compare PWA and native on the same handset with screen on, locked/idle, Wi-Fi to cellular via Tailscale, tunnel unavailable, reconnect and notification permission denied. Record event time, provider acceptance and phone observation separately, plus missed/duplicate alerts. Test cold launch, repeated tap and stale registration. Promote native to the default mobile surface once each intended action produces one result and the measured delivery meets the owner’s needs. Avoid duplicate alerts during migration by selecting one active notification surface.

## Calendar schedules

**Evidence.** `CortanaKernel/Domain/Scheduling/ScheduleRepository.cs:56` advances a candidate at or before now. `Application/ScheduleService.cs:366` recomputes it and executes only candidates at or before now. Daily/weekly jobs cannot satisfy both conditions. No schedules were stored on the Pi at audit time.

**Implement and verify.** Separate “next occurrence for display” from “occurrence due for execution.” Retain the due instant across the timer wait and claim a schedule/occurrence once before dispatch. Recheck edits, cancellation and enablement when claiming. Use the configured local timezone for the occurrence date. Define a single fall-back occurrence and a spring-gap policy. On restart apply an explicit missed-run window without replaying old physical actions. Use a fake clock for exact time, late wake, weekly rollover, both DST transitions, restart and concurrent edits. Existing once, interval, event and manual execution paths must still pass.

## Durable state

| Failure and location | Implementation and acceptance |
|---|---|
| Group write fails after an earlier relay moved. `CortanaKernel/Application/DeviceService.cs:116` only updates state after all writes. | Track confirmed channels and propagate partial/unknown results to all aliases. Reconcile confirmed changes even when a later channel fails. Fake a failure on relay two of three. Check the returned error, emitted events, UI and startup restore state. |
| Missing GPIO returns success and pulse returns before either edge. `Infrastructure/Gpio/GpioDeviceController.cs:68`. | Make missing production hardware unavailable. Give simulation an explicit adapter. Await both pulse edges and report failures, including a failed reset. Verify callers cannot record a pulse as successful early. |
| `CortanaLib/Runtime/JsonStore.cs:30` returns failure, but `Infrastructure/Persistence/JsonRepositories.cs` and store interfaces discard it. | Propagate persistence outcomes through repositories, services and endpoints. Stage config updates before publishing success. Preserve unreadable originals and distinguish missing from corrupt. Test write denial, malformed JSON and failed replacement in a temporary directory. Verify no false success after restart. |
| `Infrastructure/Persistence/CsvHistoryRepository.cs:60` widens the live file in place. | Write the rebuilt day alongside the original, finish and close it, then replace atomically under the same writer lock. Inject an interruption before replacement. The original rows and header must remain readable. |

## History and sessions

**Evidence.** `CortanaKernel/Application/HistoryService.cs:113` multiplies counts by today’s cadence and rereads the same files per metric/category. Day summaries use the current UTC offset for past dates. CSV timestamps omit offsets. The retained period spans an offset change.

**Implement.** Emit offset-bearing timestamps going forward. Parse both legacy local timestamps and the new format. Mark ambiguous legacy intervals as uncertain. Resolve each local midnight independently in the target timezone. Compute durations from successive timestamps, cap gaps and expose coverage. Read each day once for digest/summary and keep its own CSV header. Preserve old columns and `Days.json` compatibility.

**Accept.** Fixtures cover a cadence change, long gap, missing sensor, 23/25-hour days and legacy files. Recomputing a historical day after changing cadence yields the same duration. Then offer an on-demand coding/gaming session digest and hour-by-weekday heatmap. The audit’s latest seven CSV files contained 708 coding and 421 gaming samples. Break sessions across gaps or disconnects. Show elapsed time and observed room change. Add an end-of-session trigger only after the on-demand output earns repeat use. Reuse the series for Pi temperature and disk trends.

## Dashboard feedback

| Location | Fix and acceptance |
|---|---|
| `CortanaWeb/Services/CortanaState.cs`, `Components/Shared/HistoryPanel.razor` | Preserve typed API failures. Render loading, empty, offline/error with Retry, and populated states. Force a failed request and ensure “Reading” ends. |
| `Components/Pages/Hardware.razor` (`Done`, `Reload`) | Close only after successful save. Preserve draft and validation message on failure. Reuse each bind/warning response across its related lists and fetch independent reads concurrently. Verify retry sends the edited draft once. |
| `Components/Pages/Dashboard.razor:177` | Initialize defaults only on confirmed missing layout. A read failure issues no save. A deliberately empty layout survives reopening. Report write failures and reconcile optimistic choices. |
| `Components/Shared/Modal.razor`, `Components/Layout/NavMenu.razor`, `wwwroot/app.css:689` | Provide labeled dialog semantics, focus entry/trap/return and Escape. Keep sign-out reachable on mobile when a passcode is configured. Test at the 860 px breakpoint and using keyboard only. |

## Releases

**Evidence.** The installed units in `CortanaKernel/Scripts/` remove published output and rebuild on every start. The November 30 Kernel and Web active timestamps were 62 seconds apart. A separate legacy `rc-local.service` failed at boot with `HOME: unbound variable`.

**Implement.** Update both Pi and desktop deploy wrappers that operate on Pi services. Stage and verify versioned Pi artifacts before switching the active release. Systemd starts the selected executable directly. Retain the previous compatible release. Keep configuration and history outside release directories. The desktop agent has its own build/restart path. Document the compatibility order when its protocol changes.

**Accept.** Exercise failed build, failed health check, rollback and restart without rebuilding in a disposable install. Verify units, paths and readiness after restart. During an authorized Pi rollout, confirm the user units start at boot before retiring the legacy Cortana invocation from `rc.local`. Preserve unrelated boot entries.

## Resource use

- **AI locks.** `CortanaDesktop/Cli.cs:107` generates a fresh ID per one-shot ask. `CortanaKernel/Application/AiService.cs:190` retains its semaphore. Bypass per-conversation locking for independent asks. For retained chats, remove idle gates only when no holder or waiter can still use them. Verify bounded entries after many distinct asks and ordered turns in one chat.
- **Subprocess output.** `CortanaLib/Runtime/Shell.cs:64` accumulates all output before truncating. Drain stdout and stderr concurrently with bounded buffers, including a single line larger than the cap. Preserve timeout behavior, truncation notice and child cleanup. Test a verbose child and a timed-out child.
- **Signal before tuning.** Inspect journal counts, kernel RSS, available memory and disk usage across a representative interval. The 1.8 GiB journal figure includes other activity. Use the protocol error reduction as the first SD-write improvement. Avoid per-sample diagnostic writes.

## Integration health

- **Telegram.** The service logged 2,990 entries containing 502 and 698 containing timeout in the audit window. Inspect polling/backoff in `CortanaTelegram/Program.cs` and the bot library before adding another retry loop. Aggregate repeated failures, expose last success and recover after an injected transient outage. The Home group has one member. Topic ownership and additional identity prompts are deferred under this deployment model.
- **Discord.** `CortanaDiscord/Program.cs:17` requests all intents and downloads users. The journal contained 182 disconnect notices and 177 warnings about the unused scheduled-events intent. Select intents required by actual handlers. Verify slash commands, mentions, guild/member and voice events after reconnect.
- **UI and usage.** `CortanaKernel/Application/PluginService.cs:59` labels outbound notification flags as bot switches. Rename those controls, show process/connection health separately, and count successful commands and failures per surface without storing message bodies. Verify a muted bot can still answer a command. Make optional bot startup independent when the owner disables a service. A small retained AI/notes/schedules footprint alone is insufficient grounds for removal.

## Maintenance

- **Access decision.** The audit saw credential-free Core UI, a protected snapshot and public OpenAPI. The owner intentionally controls reachability via LAN/Tailscale and uses Telegram alone. Preserve the current private workflow. If a browser passcode is wanted, the existing `CORTANA_WEB_PASSWORD` uses a persistent sliding 30-day cookie. Verify login survives closing/reopening the browser. Document intended public metadata and default newly added application routes to keyed access in `CortanaKernel/Program.cs`. Check root/health/docs and protected routes with read-only requests.
- **Hardware identity.** `Infrastructure/Network/ConnectionServer.cs` currently accepts source/kind from the hello. Keep framing and reconnection fixes independent of authentication. Document trusted-network scope. If access expands, add provisioned per-device identity before replacing a live peer. Test an unrecognized peer and a genuine reconnect with fixtures.
- **Cleanup.** The audit found `hello.mp3` and `cortana.ico` copied into each Pi service with no tracked runtime consumer. Check external packaging before narrowing `CortanaLib/CortanaLib.csproj`; retain the desktop JPEG and shipped prompt. Remove the unused settings field from `GpioDeviceController`. Inspect the resolved OpenAPI dependency before removing its direct version pin. Build, inspect published assets and load Scalar/OpenAPI after any change.
- **Regression coverage.** Start a retained hardware-free suite with the desktop facts round trip, powered registration edit, partially failed relay group and calendar occurrence boundary. Add the fault cases above alongside their fixes. Keep documentation synchronized with the observed public metadata, same-day CSV widening and newline-emitting sketch.

## Future experiments

| Idea | Smallest useful experiment |
|---|---|
| Attention and rhythm | Keep persistent Off, timed Quiet, sleep suppression and distinct morning opt-in. Before model use, enforce a daily quota, minimum spacing, expiry and per-cause novelty. Record outcomes. Consider rising thresholds, two-way feedback and learned weights once there are several useful causes. |
| Richer desktop context | Try game identification or artist totals only at the selected activity-detail level. For Discord voice, collect duration with opt-in. Use session summaries and a passive weekday comparison before proposing curiosity prompts or anticipatory automation. |
| Ventilation and weather | Label the ENS160 value as estimated/equivalent CO₂ throughout user-facing views while preserving the `co2` history ID. Compare trends with observed window openings before advising ventilation. Add weather or sleep prediction only for a validated question. |
| Physical and voice interfaces | For the LED, define a read path, acknowledgments and reconnection in firmware; the present sketch announces zero outputs. For voice, first demonstrate one useful push-to-talk desktop interaction before budgeting for an always-listening system. |
