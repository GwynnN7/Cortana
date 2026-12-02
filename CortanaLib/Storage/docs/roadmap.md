# Roadmap

The implementation review records what shipped, what has been verified, and how to check the remainder. [Implementation review](review.md)

## Open work

| Priority | Item | Completion check |
|---|---|---|
| P0 when a shared PC supply needs automatic cutoff | [Verify desktop shutdown before cutting power](review.md#desktop-power) | Confirm the physical feed and choose an independent signal that proves the OS finished shutting down. Until then, the Kernel keeps the protected supply on. |
| Next | [Measure Android delivery on the Pixel](review.md#android-companion) | Check status and alerts with the screen locked or idle, across Wi-Fi and cellular on Tailscale, and after reconnect. Record delay, missed alerts and duplicates. Check the lock-screen widget on the handset. |
| Next | [Finish Pi deployment checks](review.md#releases) | Verify Kernel and Web at the next planned boot. Sample desktop facts and station motion, then observe one harmless daily schedule in the Pi's local timezone. |
| Next | [Make regression checks reproducible](review.md#maintenance) | Track a sanitized hardware-free .NET and browser test suite and document one repeatable way to run it from a fresh checkout. |
| Follow-up | [Label the station's CO₂ estimate](review.md#maintenance) | Show eCO₂ or equivalent CO₂ in current and historical views while preserving the `co2` ID and retained readings. |

## Checks to run when relevant

- **Desktop playback and reminders.** Check Pause and Play with the player in use, and verify Done and dismissal with the installed notification daemon. [Desktop controls](review.md#desktop-controls)
- **Retained history and real output faults.** Compare session and day coverage against retained samples. Check GPIO fault handling on a safe test load when available. [History and sessions](review.md#history-and-sessions) · [Durable state](review.md#durable-state)
- **Optional integrations.** Exercise Telegram and Discord reconnect behavior. Verify browser passcode persistence if enabled. [Integration health](review.md#integration-health) · [Dashboard feedback](review.md#dashboard-feedback)
- **Resource use.** Compare Kernel memory and journal write rates over representative use if they become a concern. [Resource use](review.md#resource-use)

## Completed implementation

- Typed desktop transport, compatibility handling and reply ownership across reconnects. Media controls, actionable reminders and a Linux tray with dashboard launch, Lamp, Sleep, Restart and Quit.
- Power-feed registration and fail-closed cutoff protection. Partial output results, pulse completion and atomic configuration and history writes.
- Native Android pairing, Quick Settings and widgets. A single foreground notification receives status and alert events on one private stream. The companion opens the web UI in a themed browser tab.
- Actionable mood reasons and concern acknowledgement. Daily summaries belong to History and generated wrap-ups are excluded from personal recall.
- Durable daily and weekly schedule claims, session summaries with observed coverage, and dashboard error recovery and keyboard dialogs.
- Pi-local update workflow, bot health and per-surface command counts, documented API access and narrower published assets.

Latest local checks passed 51 .NET tests including the headless browser checks, and 8 Android tests. The .NET suite currently lives in the ignored local verification harness. [Verification setup](DEV.md#verify-a-change)

## Deferred ideas

See [future experiments](review.md#future-experiments) for hotkeys and richer desktop controls, more detailed activity summaries, proactive messaging, ventilation and weather, and station or voice interfaces. Consider a separate mobile push provider only if measured delivery on the private stream falls short.
