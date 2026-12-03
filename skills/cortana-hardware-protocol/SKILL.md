---
name: cortana-hardware-protocol
description: Change Cortana hardware transport, ESP32 or desktop-agent messaging, source availability, sensor and actuator registration, channel bindings, or physical output handling.
---

# Change hardware transport or bindings

## Trace both sides of the change

- Start with `CortanaLib/Contracts/Protocol.cs` and `CortanaKernel/Infrastructure/Network/ConnectionServer.cs` for handshake and message shapes. Follow desktop traffic between `CortanaDesktop/Agent.cs` and `DesktopComputerEndpoint.cs`. Follow station traffic between `CortanaEmbedded/ESP32Station/ESP32Station.ino` and `StationSource.cs`.
- Follow registered sensor and device behavior through `CortanaKernel/Domain/Fabric`, `SensorService`, and `DeviceService`. Keep the advertised source and channel pair distinct from the stable registration ID. The Kernel owns logical grouping and automation. For a grouped output, any active member makes the group read On.
- Treat GPIO, stations, and desktop-PC control as integrations within the optional Fabric module. Keep peer availability independent. When changing Fabric shutdown, verify that it closes the hardware listener and sessions, retains saved registrations, and cancels pending outputs such as a PC supply cutoff.

## Preserve compatibility and connection ownership

- Preserve bounded newline-delimited desktop framing and legacy adjacent-object parsing for stations. Check newer and older peers when changing handshake fields or typed desktop facts. The shipped ESP32 sketch currently announces zero outputs. [Transport behavior](../../CortanaLib/Storage/docs/DEV.md#data-flow)
- Process readings, replies, and disconnect cleanup against the current connection for a source. Correlate desktop replies to the request and its owning connection. Power commands and plain notifications acknowledge transport. Media and reminders return a correlated outcome. A successful socket write by itself confirms transport only. [Desktop protocol review](../../CortanaLib/Storage/docs/review.md#desktop-protocol)
- Check the [hardware requirements](../../REQUIREMENTS.md#hardware-peers-and-bindings) before changing disconnect handling, bindings, or PC power. For relay writes, reconcile partial success, represent unconfirmed outputs as uncertain, and wait for both edges before reporting pulse completion. [Durable state review](../../CortanaLib/Storage/docs/review.md#durable-state)

## Verify without hardware first

Use loopback peers and fake output writers for connection replacement, late replies, offline readings, and changing power state. When available, start with `Cortana.Tests/ProtocolTests.cs` and `Cortana.Tests/DeviceTests.cs` and the [isolated verification instructions](../../CortanaLib/Storage/docs/DEV.md#verify-a-change). For authorized checks on installed hardware, follow the [rollout checklist](../../CortanaLib/Storage/docs/DEV.md#first-rollout-checklist).
