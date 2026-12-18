---
name: cortana-kernel-change
description: Change a Cortana Kernel feature, module lifecycle, HTTP or event contract, or AI capability. Use when a client change alters shared Kernel behavior or requires a new Kernel operation.
---

# Change a Kernel feature

```mermaid
flowchart LR
    T["1. Trace"] --> M["2. Module entry points"] --> C["3. Compose"] --> H["4. Contracts"] --> V["5. Verify"]
```

## 1. Trace the behavior

Follow it from `CortanaKernel/Api/Endpoints` or `Application/CapabilityRegistry.cs` through the application service, domain rules and adapter. Locate files with the [source map](../../docs/source-map.md). Put shared decisions behind application operations. Keep transport and client presentation at the edges.

## 2. Optional features: find every entry point

- List everything that can start work: API routes, AI tools, background services, subscriptions, timers and indirect callers.
- Check the [module lifecycle requirements](../../docs/requirements.md#optional-module-lifecycle). Core status and module controls stay available during transitions.
- `PluginService.cs` reports feature switches backed by settings. `Program.cs` wires services and workers at startup.

## 3. Compose in `CortanaKernel/Program.cs`

- When a hosted service is also injected into callers, register a singleton and bind the hosted service to that same instance.
- Register `Lazy<T>` dependencies explicitly where used.
- Startup materializes the endpoint graph, so a missing registration fails at boot.

## 4. HTTP or SSE changes

- Check `CortanaLib/Contracts`, `CortanaLib/Client/CortanaClient.cs` and every consumer of the changed payload or route. Android has its own adapter at `CortanaAndroid/app/src/main/java/net/cortana/companion/Kernel.kt`.
- Keep keyed access and the matching `ApiAccess` classification.
- Mind the reverse-proxy prefix and bounded streams. [Contracts](../../docs/architecture.md#contracts)

## 5. Verify the supported entry point with the affected consumers

| Change | Check |
|---|---|
| Module lifecycle | Enable, disable and re-enable within one Kernel run. Check cleanup, persisted state, an unavailable dependency and continued core status. |
| AI tool | Trusted and untrusted calls, and a call after its module was disabled. |
| Persistence | The [state invariants](../../docs/architecture.md#behavior-to-preserve). Use temporary data or existing fixtures. |

Test commands: [development](../../docs/development.md).
