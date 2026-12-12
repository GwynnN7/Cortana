# Architecture

How Cortana works today. [Requirements](../REQUIREMENTS.md) define the intent. Use the [source map](source-map.md) to find code, [development](development.md) to verify a change, and [operations](operations.md) to deploy.

## System overview

```mermaid
flowchart LR
    subgraph Peers["Hardware peers (TCP :5116, JSON lines)"]
        ST["ESP32 station<br/>sensors"]
        OUT["ESP32 outputs<br/>relays"]
        DA["Desktop agent<br/>activity + commands"]
    end

    subgraph Kernel["CortanaKernel on Raspberry Pi 4"]
        direction TB
        API["HTTP API + SSE"]
        APP["Application services"]
        DOM["Domain rules"]
        FAB["Fabric module<br/>(GPIO, stations, desktop)"]
        AI["AI module (/ai)"]
        STORE[("JSON + daily CSV")]
        API --> APP
        AI --> APP
        APP --> DOM
        APP --> FAB
        APP --> STORE
    end

    subgraph Clients["Clients (HTTP, API key)"]
        WEB["Web dashboard"]
        AND["Android"]
        TG["Telegram"]
        DC["Discord"]
        CLI["Desktop CLI"]
    end

    ST & OUT & DA <--> FAB
    Clients <--> API
```

`CortanaKernel/Program.cs` assembles the HTTP API, application services, domain components and adapters. `KernelModules` starts and stops optional capabilities in the running Kernel, including Fabric and the AI interface at `/ai`. Use `/modules` to inspect and change module state. The Kernel's systemd unit currently requests the Web unit. [Module lifecycle requirements](../REQUIREMENTS.md#optional-module-lifecycle)

- `/health` is a liveness probe. Authenticated `/status` works with every optional module off. `/snapshot` reports state from the available modules, and the status stream signals when to refresh it. [Core API requirements](../REQUIREMENTS.md#core-api)
- The TCP listener accepts station sources by ID and one reserved desktop source. The desktop project provides both the CLI and the persistent agent. Stations announce channels in the same handshake. The shipped sensor station declares zero outputs.

### Module lifecycle

```mermaid
stateDiagram-v2
    [*] --> Disabled
    Disabled --> Starting: enable
    Starting --> Enabled: resources ready
    Starting --> Failed: dependency unavailable
    Enabled --> Stopping: disable
    Stopping --> Disabled: workers, subscriptions, listeners released
    Failed --> Starting: retry
    Failed --> Disabled: disable
```

Every transition is visible in core status. A failed transition leaves the core and unrelated modules running.

## Contracts

| Boundary | Contract |
|---|---|
| Commands | Endpoints parse input. Application services coordinate domain rules and hardware adapters. AI tools call the same application operations. Device decisions stay in the Kernel. |
| Events | The in-process bus announces completed changes. Snapshot subscribers get coalesced updates through a capacity-one queue. Notification streams have their own bounded queues. |
| Composition | Register services in `CortanaKernel/Program.cs`. Alias the same singleton when a hosted service is also injected. Register lazy dependencies explicitly. Startup materializes the endpoint graph. |
| HTTP | Application routes use the shared API key. The root, health probe, OpenAPI document and Scalar are public, and newly mapped routes default to keyed access. Behind nginx, use the `/api/` prefix. |
| Desktop TCP | Newline-delimited JSON in both directions. The agent announces channels and facts, then sends pings, readings, activity and fact updates. The Kernel sends commands with request IDs. Power commands and plain notifications acknowledge transport. Media and reminders return a correlated outcome. The listener assumes trusted LAN or Tailscale peers. |
| ESP32 TCP | Newline-terminated JSON. The station parser also accepts adjacent objects from older firmware. The output board announces its current levels on every connection. The sensor station samples every five seconds and reports motion changes. On I²C failures, check bus probing and sensor initialization before changing automation. |

### Desktop command replies

```mermaid
sequenceDiagram
    participant U as Dashboard / CLI
    participant K as Kernel
    participant A as Desktop agent
    U->>K: command (media, remind, power)
    K->>A: command + request ID
    alt Power or plain notification
        A-->>K: transport ack
    else Media or reminder
        A-->>K: correlated outcome
    end
    K-->>U: result
    Note over K,A: A reply is matched to its request and owning connection.<br/>Late replies after a reconnect are discarded.
```

Reminders use a 25-second window. Only a correlated **Done** counts. Dismissal never does. Pause and Play target the player behind the displayed track and report the resulting state.

## Behavior to preserve

| Area | Rule |
|---|---|
| Fabric | A channel is identified by source **and** channel name. A device can span channels, and channels can have aliases. Any active channel makes the group read On. Stable registration IDs connect history, warnings and binds. Peers can join, drop and return while the Kernel runs. A dropped peer's readings become unavailable and its registrations stay. |
| Devices | Switch sends the requested output state. Pulse sends On, waits for its duration, then sends Off. A pending release is saved before pressing and retried after reconnect. Registrations can share outputs and choose their own mode and status sensor. An Off dependency receives the first Off request. The parent switches off after the configured delay even if that request fails. The delay is skipped when the dependency was already off. Switching a pulsed device uses its status sensor, so a request matching the current state does nothing. |
| Output writes | Confirmed relay writes are reconciled after partial failures. Unconfirmed outputs are marked uncertain. Pulse completion waits for both edges. Only registered latching outputs with restorable state are reasserted on boot. |
| Desktop | The agent sends `desktop_connected` as a normal Boolean reading. **Report Off when unavailable** lets any registered On/Off sensor read Off without a sample. The agent also reports Boolean `locked` and `gaming` sensors from its activity. `gaming` stays On while a game has focus, even when the player is idle on a controller, and is Off when the screen is locked. Desktop commands are independent of device registrations. Wake-on-LAN lives in Utility. Agent shutdown uses the desktop command API. |
| Presence | Motion can start presence. The desktop can sustain existing presence. A missing idle marker is unknown. A disconnected source loses its readings. |
| Automation | A serialized evaluation applies binds. The one-second tick handles expiries. Manual holds, sleep and fullscreen activity affect decisions. Warning rules use separate firing and clearing margins. |
| Schedules | Daily and weekly occurrences use durable claims and the configured local timezone. They have a one-hour catch-up window, skip forward over spring gaps and fire once on fall-back. |
| Storage | Under `~/.config/cortana/CortanaKernel/`, JSON holds registrations, channels, rules, settings, schedules, notes, memory, conversations and day summaries. `History/YYYY-MM-DD.csv` has its own header. Adding a metric widens the current day by atomic replacement. Unreadable originals are preserved. |
| History | Timestamps carry offsets. Days split at local midnight. Durations come from observed intervals. Summaries exclude ambiguous legacy intervals and gaps over 65 minutes. Daily summaries stay in History and out of personal recall. |
| Compatibility | Seed missing registrations additively. Keep legacy presence-role migration, stable IDs and user-edited triggers. Bind and warning reset is explicit. Settings readers skip retired enum names. The device model upgrade archives old registrations as `Registrations.json.before-device-reset`. |
| Assistant | Owner memory is privileged. Untrusted conversations get read-only tools. Volition and morning greeting are separate opt-ins. Quiet is temporary. Personal recall excludes generated wrap-ups. Narrative composition gets no tools. A local `Prompt.txt` overrides the shipped prompt. |
| Notifications | The Kernel persists the latest inbox entry per source and type in `Notifications.json`. Core controls delivery globally, and Settings filters sources and destinations. Hardware alert levels set disconnect and reconnect importance separately. Android keeps live status and promotes Messages-level entries. |
| Service logs | Diagnostics go to the owning service's systemd journal, including desktop agent connects and disconnects. The dashboard's Logs page has Service logs and Inbox tabs. |
| Web | String component parameters need Razor binding, e.g. `Current="@_tab"`. Bump the service-worker cache version when changing cached assets. On narrow screens the bottom bar links to the Menu page. |

### Notification path

```mermaid
flowchart LR
    SRC["Sensor warning,<br/>device event,<br/>job update"] --> K["Kernel inbox<br/>(latest per source + type)"]
    K -->|"private SSE"| AND["Android foreground<br/>status + Messages"]
    K -->|"Web Push"| BR["Browser alerts"]
    K --> TG["Telegram / Discord"]
```

`cortana publish <type> <message>` posts job updates into the same path. [Android usage](../CortanaAndroid/README.md#send-a-job-update)
</Content>
