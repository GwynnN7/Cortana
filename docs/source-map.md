# Source map

Paths start at the repository root. Pick the behavior you want to change, then follow it inward.

```mermaid
flowchart LR
    subgraph Lib["CortanaLib (shared)"]
        C["Contracts/"]
        CL["Client/CortanaClient.cs"]
        RT["Runtime/JsonStore.cs"]
    end
    subgraph K["CortanaKernel"]
        EP["Api/Endpoints"] --> APP["Application"] --> DOM["Domain"]
        APP --> INF["Infrastructure<br/>Network, Gpio, Persistence, Ai, Push"]
    end
    subgraph Clients["Clients"]
        W["CortanaWeb"]
        A["CortanaAndroid"]
        T["CortanaTelegram"]
        D["CortanaDiscord"]
        DK["CortanaDesktop"]
    end
    E["CortanaEmbedded<br/>ESP32 firmware"]
    Clients --> CL --> C
    EP --> C
    INF <--> E
    INF <--> DK
```

| Change or investigate | Entry points |
|---|---|
| A route, shared payload or client call | `CortanaKernel/Api/Endpoints/` → `CortanaLib/Contracts/` → `CortanaLib/Client/CortanaClient.cs` |
| Desktop connection or replies | `CortanaDesktop/Agent/{Agent,DesktopIpc,DesktopGateway}.cs` ↔ `CortanaKernel/Infrastructure/Network/{ConnectionServer,DesktopComputerEndpoint}.cs`. Wire types: `CortanaLib/Contracts/Protocol.cs` |
| Desktop activity, actions or CLI | `CortanaDesktop/{Cli,Controls,Monitoring,Platform}/`, `CortanaKernel/Application/ComputerPresenceService.cs` |
| Room sensing or station firmware | `CortanaEmbedded/ESP32Station/ESP32Station.ino` → `CortanaKernel/Infrastructure/Network/StationSource.cs` → `CortanaKernel/Application/SensorService.cs` |
| Relay board firmware | `CortanaEmbedded/ESP32Outputs/ESP32Outputs.ino` → `CortanaKernel/Infrastructure/Network/ConnectionServer.cs` |
| Device switching and power protection | `CortanaKernel/Application/DeviceService.cs`, `CortanaKernel/Domain/Fabric/`, `CortanaKernel/Infrastructure/Gpio/` |
| Automation, sleep or schedules | `CortanaKernel/Domain/{Automation,Scheduling}/`, `CortanaKernel/Application/{AutomationService,ScheduleService}.cs` |
| Recording, summaries or persistence | `CortanaKernel/Application/HistoryService.cs`, `CortanaKernel/Domain/History/`, `CortanaKernel/Infrastructure/Persistence/`, `CortanaLib/Runtime/JsonStore.cs` |
| Assistant behavior | `CortanaKernel/Application/{AiService,CapabilityRegistry,VolitionService}.cs`, `CortanaKernel/Infrastructure/Ai/`, `CortanaLib/Storage/prompt.txt` |
| Dashboard, shortcuts or browser push | `CortanaWeb/Components/{Pages,Shared}/`, `CortanaWeb/Services/CortanaState.cs`, `CortanaWeb/wwwroot/`, `CortanaKernel/Infrastructure/Push/PushService.cs` |
| Android status, alerts or shortcuts | `CortanaAndroid/app/src/main/` (Kernel adapter: `net/cortana/companion/Kernel.kt`), `CortanaAndroid/app/src/test/`, `CortanaKernel/Api/Endpoints/HomeEndpoints.cs` |
| Telegram or Discord | `CortanaTelegram/{Menus,Runtime}/`, `CortanaDiscord/{Modules,Runtime}/`, each bot's `Program.cs` |
| Startup, release or reverse proxy | `CortanaKernel/Program.cs`, `CortanaKernel/Scripts/`, `CortanaDesktop/Scripts/` |
| Hardware-free verification | `Cortana.Tests/` (local only), `Cortana.Tests/run-isolated.sh`. See [development](development.md#run-the-tests) |

Related: [architecture](architecture.md) · [development](development.md) · [operations](operations.md)
