# Cortana requirements

These requirements describe the intended architecture. The [architecture guide](docs/architecture.md) describes the current implementation and its verification workflow.

## Shared library and Kernel boundary

- `CortanaLib` owns library code shared by the Kernel and clients, including public contracts, common primitives, client scaffolding, and generic utilities. It must remain independent of Kernel and client implementations. Non-.NET clients use the same wire contracts in their own platform code.
- `CortanaKernel` owns application policy, automation decisions, and authoritative state. Its public API separates client interactions from backend implementation. Application services coordinate domain rules and infrastructure adapters. Clients access Kernel behavior through supported interfaces and have no direct dependency on Kernel internals or storage.
- Keep shared actions consistent across the HTTP API and the AI interface by routing them through the same Kernel application operations. Keep authorization, device policy, and outcomes in the Kernel. Application routes require the API key by default. Root, health, and API documentation are explicit public surfaces.

## Core API

- The base Kernel provides the HTTP API host and access control, service identity and liveness, authenticated Kernel and module status, authenticated module controls, and persistence for module settings.
- The core API must work with every optional module disabled, every external client absent, and every hardware peer disconnected. Core status reports which modules are available and their effective state. Enabled modules can contribute richer status and capabilities. Keep the existing snapshot and event contracts compatible for deployed clients during the transition.

## Optional module lifecycle

- Extend the Kernel through configurable modules with explicit dependencies and capabilities. Fabric, AI, Memory, Volition, sleep/night handling, warnings, and history are examples.
- Enable and disable take effect in the running Kernel. As disabling begins, stop admitting new work through the module's routes, AI tools, and background entry points. Cancel or safely finish in-flight operations, stop workers, remove subscriptions, and release module-owned listeners and connections. Preserve saved configuration and data. Report the module as disabled once cleanup completes.
- On enable, start the module's resources and make capabilities available when the module is ready. Keep at most one active instance of each worker, subscriber, and listener across repeated enable and disable cycles. Expose transitions and failures in core status. A failed transition or unavailable dependency must leave the core and unrelated modules operational.

## Client interfaces

- The Telegram bot, Discord bot, web app, Android app, and desktop client are external interfaces to the Kernel. Each can be absent, stop, or reconnect while the Kernel and other clients continue operating. Cross-client behavior belongs to the Kernel. Each client owns its presentation and platform-specific integration.
- Changes to supported HTTP, event, or device contracts must preserve compatibility with deployed consumers or provide a coordinated migration. This includes clients and firmware that update on different schedules.

## AI module

- AI is an optional in-process Kernel module. Clients use the Kernel's AI API. The module presents structured tool definitions to the model and dispatches selected calls to the registered Kernel application operations used by other interfaces.
- Offer tools according to the current module availability and conversation trust. Check both again at execution because a module can be disabled while the model is responding. Untrusted conversations receive read-only tools. Owner memory requires the trusted path. Volition and morning greetings remain separate opt-ins.

## Hardware peers and bindings

- Group hardware support in one optional Fabric module. It owns source and channel registration, sensor readings, logical device mappings, actuator dispatch, and the Pi GPIO, ESP32 station, and desktop-PC integrations. Keep those integrations internally separate so each remote peer can be absent or offline while Fabric continues to serve the others. The desktop client can still use the core API when its hardware integration is unavailable.
- Fabric hosts the hardware communication server for ESP32 stations and the desktop agent. Peers announce a stable source identity and their available sensor inputs and actuator outputs. A peer can advertise zero outputs. Fabric receives readings and dispatches commands for advertised, supported capabilities. Automation policy can consume Fabric readings and logical devices through module interfaces.
- Keep an announced channel's identity as the source ID plus channel name. The Kernel maps channels to durable sensor and device registrations that can participate in automation binds. Registration IDs must survive display renames and reconnects so saved binds, warnings, and history keep their references.
- Handle peers joining, disconnecting, and reconnecting while the Kernel runs. On disconnect, mark live readings unavailable and retain the saved registrations and binds. Only the current connection may update live readings and outcomes or clear its session state. Commands targeting an unavailable capability must report that outcome.
- Hardware outputs accept On and Off. Device registrations choose Switch or Pulse independently, and several registrations may share the same output. The Kernel times each pulse and releases the output before another registration can use it. A status sensor can supply device feedback, with a threshold for numeric readings.
- Allow a device to request another device Off first and then wait a configured delay. Skip the wait when that device is already Off. Continue with the requested Off when the dependency fails. Reject cycles and overlapping outputs. Cancel pending operations when Fabric stops and keep them out of startup restore.
- Keep desktop agent commands independent from device switching. Expose agent connectivity as a sensor whose offline reading remains available. Wake-on-LAN belongs to the utility API.
- Accept hardware peers over the Pi's local IPv4 interfaces. The access point for stations can run on a separate subnet from the Pi's uplink.

## Stored state

- Preserve existing configuration, user-edited rules, stable IDs, and retained history through upgrades. Seed missing defaults additively and use explicit migrations for legacy formats. Persist changes atomically where a partial write could corrupt saved state.
- Keep daily summaries in History and out of personal recall. Preserve timestamp offsets and handle ambiguous legacy intervals and missing observations when calculating durations. [Storage and compatibility behavior](docs/architecture.md#behavior-to-preserve)
