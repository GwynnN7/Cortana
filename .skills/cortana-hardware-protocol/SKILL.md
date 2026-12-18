---
name: cortana-hardware-protocol
description: Change Cortana hardware transport, ESP32 or desktop-agent messaging, source availability, sensor and actuator registration, channel bindings, or physical output handling.
---

# Change hardware transport or bindings

```mermaid
flowchart LR
    FW["ESP32 sketch"] <--> SS["StationSource.cs"]
    DA["Desktop Agent.cs"] <--> DE["DesktopComputerEndpoint.cs"]
    SS & DE --> CS["ConnectionServer.cs<br/>+ Contracts/Protocol.cs"]
    CS --> FAB["Domain/Fabric"] --> SV["SensorService / DeviceService"]
```

## 1. Trace both sides of the change

- Start with `CortanaLib/Contracts/Protocol.cs` and `CortanaKernel/Infrastructure/Network/ConnectionServer.cs` for the handshake and message shapes.
- Desktop traffic: `CortanaDesktop/Agent.cs` ↔ `DesktopComputerEndpoint.cs`. Station traffic: `CortanaEmbedded/ESP32Station/ESP32Station.ino` ↔ `StationSource.cs`.
- Registered sensor and device behavior: `CortanaKernel/Domain/Fabric`, `SensorService`, `DeviceService`.
- Keep the advertised source and channel pair distinct from the stable registration ID. The Kernel owns logical grouping and automation. For a grouped output, any active member makes the group read On.
- GPIO, stations and desktop-PC control are integrations inside the optional Fabric module. Keep peer availability independent. When changing Fabric shutdown, verify that it closes the hardware listener and sessions, retains saved registrations, and cancels pending outputs such as a PC supply cutoff.

## 2. Preserve compatibility and connection ownership

- Keep bounded newline-delimited desktop framing and the legacy adjacent-object parsing for stations. Check newer and older peers when changing handshake fields or typed desktop facts. The shipped sensor sketch announces zero outputs. [Transport behavior](../../docs/architecture.md#contracts)
- Process readings, replies and disconnect cleanup against the source's **current** connection. Correlate desktop replies to the request and its owning connection.
- Power commands and plain notifications acknowledge transport. Media and reminders return a correlated outcome. A successful socket write confirms transport only.
- Read the [hardware requirements](../../docs/requirements.md#hardware-peers-and-bindings) before changing disconnect handling, bindings or PC power.
- For relay writes, reconcile partial success, represent unconfirmed outputs as uncertain, and wait for both edges before reporting pulse completion. [Output rules](../../docs/architecture.md#behavior-to-preserve)

## 3. Verify without hardware first

- Use loopback peers and fake output writers for connection replacement, late replies, offline readings and changing power state.
- When available, start with `Cortana.Tests/ProtocolTests.cs` and `DeviceTests.cs`. [Run the tests](../../docs/development.md#run-the-tests)
- Authorized checks on installed hardware follow the [rollout checklist](../../docs/operations.md#rollout-checklist).
