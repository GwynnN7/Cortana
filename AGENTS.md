# Working on Cortana

Read [REQUIREMENTS.md](REQUIREMENTS.md) before changing architecture or cross-component behavior. Use the [source map](CortanaLib/Storage/docs/FILES.md) to find implementation entry points and the [developer guide](CortanaLib/Storage/docs/DEV.md) for current behavior and verification. The [roadmap](CortanaLib/Storage/docs/roadmap.md) and [implementation review](CortanaLib/Storage/docs/review.md) track open work and rollout evidence.

## Code ownership

- `CortanaLib` owns shared contracts, the .NET API client, primitives, scaffolding, and reusable utilities. It has no project dependency on the Kernel or a client.
- `CortanaKernel` owns application policy and state. API handlers adapt requests and responses, application services coordinate work, domain code holds rules, and infrastructure handles external systems. HTTP callers and AI capabilities use the same Kernel operations for shared actions.
- Web, Android, Telegram, Discord, and Desktop own their presentation and platform integrations. AI belongs inside the Kernel as an optional API-facing module. The desktop agent uses the hardware transport and owns OS-local effects. ESP32 firmware belongs in `CortanaEmbedded`.
- Keep core status and module controls independent of optional features. Design for enable and disable in the running Kernel. Review every affected consumer when changing a shared HTTP payload, event, or TCP frame, including Android and firmware where applicable.

## Task-specific skills

Read the matching `SKILL.md` before editing the affected behavior. Read both when a task crosses these boundaries.

| Work | Skill |
|---|---|
| Kernel feature, module lifecycle, HTTP/SSE contract, AI capability, or client integration that changes shared behavior | [cortana-kernel-change](skills/cortana-kernel-change/SKILL.md) |
| Desktop or ESP32 protocol, source availability, hardware registration, channel binding, or physical outputs | [cortana-hardware-protocol](skills/cortana-hardware-protocol/SKILL.md) |

## Verification

- Follow `.editorconfig` and the conventions of adjacent code. Build the tracked .NET solution with `dotnet build Cortana.slnx` using the .NET 10 SDK. For Android, use the [companion build instructions](CortanaAndroid/README.md#build).
- Prefer loopback peers, fake outputs, and temporary state for network, persistence, and automation checks. The ignored `Cortana.Tests` harness is available only in some checkouts. Use the [developer guide](CortanaLib/Storage/docs/DEV.md#verify-a-change) to run it where present.
- Keep local `.env`, firmware `secrets.h`, and live state out of commits and fixtures. The Kernel can restore relay outputs at startup. Run Pi deployment, firmware flashing, and live device actions only when the task authorizes them.
