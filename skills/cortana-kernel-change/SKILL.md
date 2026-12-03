---
name: cortana-kernel-change
description: Change a Cortana Kernel feature, module lifecycle, HTTP or event contract, or AI capability. Use when a client change alters shared Kernel behavior or requires a new Kernel operation.
---

# Change a Kernel feature

1. Trace the behavior from `CortanaKernel/Api/Endpoints` or `Application/CapabilityRegistry.cs` through the application service, domain rules, and adapter. Use the [source map](../../CortanaLib/Storage/docs/FILES.md) to locate the relevant files. Put shared decisions behind application operations and keep transport and client presentation at the edges.
2. For optional features, trace all entry points that can start work, including API routes, AI tools, background services, subscriptions, timers, and indirect callers. Check the [live module lifecycle](../../REQUIREMENTS.md#optional-module-lifecycle) and keep core status and module controls available during transitions. `PluginService.cs` currently reports feature switches backed by settings, and `Program.cs` wires services and workers at startup.
3. Compose services in `CortanaKernel/Program.cs`. When a hosted service is also injected into callers, register a singleton and bind the hosted service to that same instance. Register `Lazy<T>` dependencies explicitly where used. Startup materializes the endpoint graph.
4. For HTTP or SSE changes, check `CortanaLib/Contracts`, `CortanaLib/Client/CortanaClient.cs`, and the consumers of the changed payload or route. Android has its own `CortanaAndroid/app/src/main/java/net/cortana/companion/Kernel.kt` adapter. Preserve keyed access and the matching `ApiAccess` classification. Follow the [developer guide](../../CortanaLib/Storage/docs/DEV.md#data-flow) for the reverse-proxy prefix and bounded stream behavior.
5. Verify the supported entry point with the affected consumers. For module lifecycle changes, exercise enable, disable, and re-enable within one Kernel run. Check cleanup, persisted state, an unavailable dependency, and continued access to core status. For AI tool changes, test trusted and untrusted calls and a tool invocation after its module was disabled. For persistence changes, consult the [state invariants](../../CortanaLib/Storage/docs/DEV.md#state-that-matters) and use temporary data or existing fixtures.
