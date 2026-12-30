# Cortana

Cortana runs a home and its desktop from a Raspberry Pi 4. An ESP32 station reports room conditions. The desktop reports activity and accepts commands. The Kernel decides when to switch devices, records what happened, and explains its decisions through the dashboard, bots and CLI.

```mermaid
flowchart LR
    ST["ESP32 station<br/>sensors"] -->|TCP| K
    OUT["ESP32 outputs<br/>relays"] <-->|TCP| K
    DA["Desktop agent"] <-->|TCP| K
    K{{"Kernel<br/>Raspberry Pi 4"}} <-->|"HTTP + SSE"| C["Web · Android · Telegram<br/>Discord · CLI"]
    K -.->|optional| AI["AI module"]
```

## Where to start

| To… | Go to |
|---|---|
| Use Cortana | Open the dashboard for devices, sensors, hardware setup and chat. `cortana status` shows the whole house, `cortana pc` the desktop. |
| Ask a question | `cortana ask "Why is the lamp on?"` for one shot, `cortana chat` for a conversation. |
| Build locally | Install the .NET 11 SDK and run `dotnet build Cortana.slnx`. See [development](docs/development.md). |
| Understand the design | [Requirements](docs/requirements.md) → [architecture](docs/architecture.md) → [source map](docs/source-map.md) |
| Deploy or roll out | [Operations](docs/operations.md) |
| Pick work | [Roadmap](docs/roadmap.md) (committed) and [ideas](docs/ideas.md) (speculative) |
| Work with an agent | [Agent instructions](AGENTS.md) and the [skills](.skills/) |

## Components

| Folder | Role |
|---|---|
| `CortanaKernel` | Pi service: HTTP API, automation, state, optional AI and Fabric hardware modules |
| `CortanaLib` | Shared contracts, .NET API client, utilities |
| `CortanaWeb` | Dashboard |
| `CortanaAndroid` | [Companion app](CortanaAndroid/README.md): status, alerts, Quick Settings, widgets |
| `CortanaTelegram`, `CortanaDiscord` | Bots |
| `CortanaDesktop` | [Desktop agent, CLI, IPC and Linux tray](CortanaDesktop/README.md) |
| `CortanaEmbedded` | ESP32 firmware: `ESP32Station` (sensors), `ESP32Outputs` (relays) |

## Install

```mermaid
flowchart TD
    A["Pi: cortana install, then start"] --> B["Set ~/.config/cortana/.env"]
    B --> C["Desktop: link CLI, enable user unit"]
    C --> D["Flash ESP32 boards"]
    D --> E["Hardware → Devices: configure outputs"]
    E --> F["Optional: Android, bots, nginx"]
```

| Host | Setup |
|---|---|
| Raspberry Pi | Check out the repository at `~/Cortana`. Run `~/Cortana/CortanaKernel/Scripts/cortana install`, then the same script with `start`. The Kernel user unit starts Web. Enable the Telegram and Discord units individually if wanted. Use `status` and `log kernel` to inspect them. |
| Desktop | The shipped user unit expects the repo at `~/Projects/Cortana`. Copy `CortanaDesktop/Scripts/cortana-desktop.service` to `~/.config/systemd/user/`, run `systemctl --user daemon-reload`, and enable/start it — the unit builds `CortanaDesktop` and links `~/.local/bin/cortana` onto `PATH`. See [CortanaDesktop](CortanaDesktop/README.md). |
| ESP32 | Install `arduino-cli` and the Espressif ESP32 core on the computer with the USB connection. Run `CortanaKernel/Scripts/cortana flash station [port]` for sensors or `CortanaKernel/Scripts/cortana flash outputs <port>` for relays. The script installs each sketch's libraries. Check the relay pin map in [ESP32Outputs.ino](CortanaEmbedded/ESP32Outputs/ESP32Outputs.ino) before flashing. |
| Android | Build and pair the [Android companion](CortanaAndroid/README.md) with the private Kernel API. |
| Reverse proxy | The [nginx config](CortanaKernel/Scripts/nginx) serves the dashboard at `/` and the Kernel at `/api/`. The dashboard's **Docs** page links to the API reference. |
| Pi touch display | Attach a DSI touchscreen and run `~/Cortana/CortanaKernel/Scripts/install-kiosk` on the Pi. It installs `cage`, Chromium, `fonts-noto-color-emoji`, the invisible cursor theme and [cage@.service](CortanaKernel/Scripts/cage@.service) for `/kiosk`. [Kiosk setup](docs/operations.md#pi-kiosk-display) |

To update, push your changes and run `cortana update` on the Pi. Use `cortana service restart` for the local desktop agent. [Release flow and rollout checklist](docs/operations.md)

## Configure

On the Pi, set values in `~/.config/cortana/.env`. On Linux desktops, use `~/.config/environment.d/cortana.conf` for the systemd user service and desktop session. Run `systemctl --user daemon-reload` after editing, and start a fresh desktop session to refresh shell variables.

| Component | Settings |
|---|---|
| Kernel and clients | `CORTANA_API` (Kernel base URL), `CORTANA_API_KEY` (sent as `X-Api-Key`), `CORTANA_API_PORT` (Kernel listener), `CORTANA_TCP_PORT` (station and desktop listener). |
| Desktop | `CORTANA_KERNEL_OCTET=117` and `CORTANA_TCP_PORT` for the agent. On each connection attempt the agent replaces the last octet of the desktop's IPv4 default gateway with this octet. CLI requests use `CORTANA_API` and `CORTANA_API_KEY`. |
| Web | `CORTANA_WEB_PORT` (default 5118). `CORTANA_WEB_PASSWORD` enables an optional persistent login. `CORTANA_KIOSK_URL` overrides the URL opened by the Pi touch-display launcher (default `http://127.0.0.1:${CORTANA_WEB_PORT}/kiosk?touch=1`). This installation uses owner-managed LAN and Tailscale access. |
| Optional integrations | `CORTANA_GEMINI_KEY` for AI. `CORTANA_TELEGRAM_TOKEN` and `CORTANA_DISCORD_TOKEN` for the bots. `CORTANA_IGDB_CLIENT` and `CORTANA_IGDB_SECRET` for game lookup. Install `yt-dlp` for YouTube tools. |
| Pi power | Configure a scoped sudo rule for the intended host commands. The password fallback reads `CORTANA_PASSWORD`. |

Under the same config directory, `CortanaKernel/Network.json` holds location profiles keyed by the default `gateway`. The two bots read their own `Data.json` for group, topic, guild and channel IDs. Telegram Home is the owner's private group.

### Desktop tray

The Linux tray opens the installed `cortana.desktop` entry. It needs Python 3, PyGObject, GdkPixbuf, a StatusNotifier host and libdbusmenu-glib. Restart and Quit use the desktop wrapper's user-service commands.

### Keep Awake

`cortana pc keep-awake on` uses Caelestia to prevent automatic display sleep, suspend and lock. Without Caelestia, the systemd user service holds an idle and sleep inhibitor until you run `cortana pc keep-awake off` or the user manager stops. The dashboard offers the same control when the desktop advertises support. [Idle reporting setup](docs/operations.md#desktop-idle-reporting)

## Hardware setup

```mermaid
flowchart LR
    ST["ESP32 station"] & OUT["ESP32 outputs"] -->|"join AP 'Cortana'"| PI["Pi 10.42.0.1:5116"]
    PI --- ETH["Pi uplink<br/>(Ethernet, default route)"]
```

Both ESP32 sketches join the Pi's `Cortana` access point and connect to `10.42.0.1:5116`. The Wi-Fi password is embedded in the sketches. Keep the Pi's internet default route on its Ethernet or other uplink. The Kernel listens for hardware peers on all IPv4 interfaces.

Once a board announces its outputs, open **Hardware → Devices**. Choose Switch or Pulse, optionally pick a Boolean sensor as the status source, and set a dependency and delay if needed. The Pi advertises zero local outputs unless `CortanaKernel/Pins.json` declares a pin map. Wake-on-LAN is under **Utility**.

[License](LICENSE)
