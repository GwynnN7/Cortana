# Working on Cortana

Read [requirements.md](docs/requirements.md) before changing architecture or cross-component behavior. Docs live in [docs/](docs):

| Need | Read |
|---|---|
| Current design and invariants | [architecture](docs/architecture.md) |
| Where code lives | [source map](docs/source-map.md) |
| Build, test, verify | [development](docs/development.md) |
| Deploy and roll out | [operations](docs/operations.md) |
| Open work and speculative work | [roadmap](docs/roadmap.md) · [ideas](docs/ideas.md) |

## Code ownership

```mermaid
flowchart TD
    LIB["CortanaLib<br/>contracts, client, primitives<br/>(no Kernel or client dependency)"]
    K["CortanaKernel<br/>policy + state<br/>Api → Application → Domain → Infrastructure"]
    CL["Web · Android · Telegram · Discord · Desktop<br/>presentation + platform integration"]
    FW["CortanaEmbedded<br/>ESP32 firmware"]
    K --> LIB
    CL --> LIB
    CL -->|"HTTP / SSE"| K
    FW <-->|"hardware transport"| K
```

- `CortanaLib` owns shared contracts, the .NET API client, primitives, scaffolding and reusable utilities. It has no project dependency on the Kernel or a client.
- `CortanaKernel` owns application policy and state. API handlers adapt requests and responses, application services coordinate work, domain code holds rules, and infrastructure handles external systems. HTTP callers and AI capabilities use the same Kernel operations for shared actions.
- Web, Android, Telegram, Discord and Desktop own their presentation and platform integrations. AI belongs inside the Kernel as an optional API-facing module. The desktop agent uses the hardware transport and owns OS-local effects. ESP32 firmware belongs in `CortanaEmbedded`.
- Keep core status and module controls independent of optional features. Design for enable and disable in the running Kernel. Review every affected consumer when changing a shared HTTP payload, event or TCP frame, including Android and firmware where applicable.

## Task-specific skills

Read the matching `SKILL.md` before editing the affected behavior. Read both when a task crosses these boundaries.

| Work | Skill |
|---|---|
| Kernel feature, module lifecycle, HTTP/SSE contract, AI capability, or client integration that changes shared behavior | [cortana-kernel-change](./skills/cortana-kernel-change/SKILL.md) |
| Desktop or ESP32 protocol, source availability, hardware registration, channel binding, or physical outputs | [cortana-hardware-protocol](./skills/cortana-hardware-protocol/SKILL.md) |

## Verification

- Follow `.editorconfig` and the conventions of adjacent code. Build the tracked .NET solution with `dotnet build Cortana.slnx` using the .NET 11 SDK. For Android, use the [Android setup](docs/development.md#android).
- Prefer loopback peers, fake outputs and temporary state for network, persistence and automation checks. The ignored `Cortana.Tests` harness exists only in some checkouts. Run it as described in [development](docs/development.md#run-the-tests).
- Keep local `.env`, firmware `secrets.h` and live state out of commits and fixtures. The Kernel can restore relay outputs at startup. Run Pi deployment, firmware flashing and live device actions only when the task authorizes them.
