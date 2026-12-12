# Roadmap

Open work only. Shipped work is described in [architecture](architecture.md). Speculative work lives in [ideas](ideas.md). Commands for the checks are in [operations](operations.md).

```mermaid
flowchart LR
    subgraph Next
        N1["ESP32 outputs<br/>+ PC button"]
        N2["Android delivery<br/>on the Pixel"]
        N3["Pi deployment<br/>checks"]
        N4["Reproducible<br/>tests"]
    end
    subgraph Follow-up
        F1["eCO₂ label"]
    end
    subgraph When relevant
        W1["Playback + reminders"]
        W2["History coverage"]
        W3["GPIO faults"]
        W4["Bots + passcode"]
        W5["Resource use"]
    end
    N4 --> F1
    N2 -.->|"only if a gap shows"| P["Separate push provider"]
```

## Next

| Item | Done when |
|---|---|
| **Verify the ESP32 outputs and PC button** | Pin mappings, pulse release and connectivity on the Pi access point are confirmed. The power button works under each installed OS. Any configured Off dependency is tried with a safe load. |
| **Measure Android delivery on the Pixel** | Delay, missed alerts and duplicates are recorded with the phone locked and idle, across Wi-Fi and cellular on Tailscale, and after tunnel loss and reconnect. The lock-screen widget and tiles are checked, including with notification permission denied. |
| **Finish Pi deployment checks** | Kernel and Web come up at the next planned boot. The Pi's timezone is confirmed. One harmless daily schedule fires once and advertises the next day's time (the schedule list was empty at last review). After a Kernel, agent or firmware change: two metrics cycles, advancing uptime, a station motion change and no new fact parse errors in the journal. |
| **Make regression checks reproducible** | `Cortana.Tests/` is still ignored by Git. Track a sanitized, hardware-free .NET and browser suite and document one repeatable run from a fresh checkout. Android tests are already tracked. |

## Follow-up

| Item | Done when |
|---|---|
| **Label the CO₂ estimate** | The ENS160 reports equivalent CO₂. The UI, summaries and history say eCO₂ or equivalent CO₂ (`FabricDefaults.cs` still says "CO₂"), while the `co2` ID and stored samples stay unchanged. |

## When relevant

| Area | Check |
|---|---|
| Desktop playback and reminders | Pause, resume, **Done** and dismissal behave correctly with the player and notification daemon actually in use. |
| History | Compare coverage across a DST boundary and one coding or gaming session against the retained Pi files. Keep end-of-session prompts optional until the on-demand view proves useful. |
| Output faults | Exercise GPIO failure handling on a safe load or bench rig. Confirm state survives routine Pi deployment. Keep this separate from the PC power check. |
| Bots | Telegram and Discord reconnect, slash commands, mentions, and member or voice events. Topic ownership and extra identity prompts stay deferred for the private single-member Telegram Home. |
| Dashboard passcode | If `CORTANA_WEB_PASSWORD` is set, sign-in survives closing and reopening the owner's browser. |
| Resource use | Measure Kernel RSS and journal write rate over representative use before tuning anything. |
| Hardware identity | Trust is the private network. Provision per-device identity if access ever expands beyond it. |
