# Source map

Paths below start at the repository root. Choose the observable behavior, then follow it inward.

| Change or investigate | Entry points |
|---|---|
| A route, shared payload or client call | `CortanaKernel/Api/Endpoints/` → `CortanaLib/Contracts/` → `CortanaLib/Client/CortanaClient.cs` |
| Desktop connection or replies | `CortanaDesktop/Agent.cs` ↔ `CortanaKernel/Infrastructure/Network/{ConnectionServer,DesktopComputerEndpoint}.cs`. Shared wire types live in `CortanaLib/Contracts/Protocol.cs`. |
| Desktop activity, actions or CLI | `CortanaDesktop/{Activity,DesktopOs,Cli}.cs`, `CortanaDesktop/Scripts/cortana`, `CortanaKernel/Application/ComputerPresenceService.cs` |
| Room sensing or station firmware | `CortanaEmbedded/ESP32Station/ESP32Station.ino` → `CortanaKernel/Infrastructure/Network/StationSource.cs` → `CortanaKernel/Application/SensorService.cs` |
| Device switching and power protection | `CortanaKernel/Application/DeviceService.cs`, `CortanaKernel/Domain/Fabric/`, `CortanaKernel/Infrastructure/Gpio/` |
| Automation, sleep or schedules | `CortanaKernel/Domain/{Automation,Scheduling}/` and `CortanaKernel/Application/{AutomationService,ScheduleService}.cs` |
| Recording, daily summaries or persistence | `CortanaKernel/Application/HistoryService.cs`, `CortanaKernel/Domain/History/`, `CortanaKernel/Infrastructure/Persistence/`, `CortanaLib/Runtime/JsonStore.cs` |
| Assistant behavior | `CortanaKernel/Application/{AiService,CapabilityRegistry,VolitionService}.cs`, `CortanaKernel/Infrastructure/Ai/`, `CortanaLib/Storage/prompt.txt` |
| Dashboard, shortcuts or browser push | `CortanaWeb/Components/{Pages,Shared}/`, `CortanaWeb/Services/CortanaState.cs`, `CortanaWeb/wwwroot/`, `CortanaKernel/Infrastructure/Push/PushService.cs` |
| Android status, alerts or pinned shortcuts | `CortanaAndroid/app/src/main/`, `CortanaAndroid/app/src/test/`, `CortanaKernel/Api/Endpoints/HomeEndpoints.cs` |
| Hardware-free verification | `Cortana.Tests/`, `Cortana.Tests/run-isolated.sh`, `Cortana.Tests/release-fixture.sh` |
| Telegram or Discord | `CortanaTelegram/{Menus,Runtime}/`, `CortanaDiscord/{Modules,Runtime}/` and each bot’s `Program.cs` |
| Startup, release or reverse proxy | `CortanaKernel/Program.cs`, `CortanaKernel/Scripts/`, `CortanaDesktop/Scripts/` |

[Architecture and invariants](DEV.md) · [Implementation tasks](review.md)
