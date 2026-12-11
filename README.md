# Cortana

Cortana runs a home and its desktop from a Raspberry Pi 4. The ESP32 reports room conditions. The desktop reports activity and accepts commands. The Kernel decides when to switch devices, records what happened, and explains decisions through the dashboard, bots and CLI.

| To… | Start here |
|---|---|
| Use Cortana | Open the dashboard for devices, sensors, hardware setup and chat. Use `cortana status` for the whole house or `cortana pc` for the desktop. |
| Ask a question | `cortana ask "Why is the lamp on?"` is a one-shot request. `cortana chat` keeps a conversation. |
| Run a local build | Install the .NET 10 SDK and run `dotnet build Cortana.slnx`. |
| Find the relevant code | [Source map](CortanaLib/Storage/docs/FILES.md) and [developer guide](CortanaLib/Storage/docs/DEV.md) |
| Work on Cortana with an agent | [Agent instructions](AGENTS.md) and [project requirements](REQUIREMENTS.md) |
| Pick work | [Prioritized roadmap](CortanaLib/Storage/docs/roadmap.md) and [implementation review](CortanaLib/Storage/docs/review.md) |

## Configure

On the Pi, set values in `~/.config/cortana/.env`. On Linux desktops, use `~/.config/environment.d/cortana.conf` for the systemd user service and desktop session. Run `systemctl --user daemon-reload` after editing the file and start a fresh desktop session to refresh shell variables.

| Component | Settings |
|---|---|
| Kernel and clients | `CORTANA_API` (Kernel base URL), `CORTANA_API_KEY` (sent in `X-Api-Key`), `CORTANA_API_PORT` (Kernel listener), `CORTANA_TCP_PORT` (station and desktop listener). |
| Desktop | Set `CORTANA_KERNEL_OCTET=117` and `CORTANA_TCP_PORT` for the agent. On each connection attempt, the agent replaces the last octet of the desktop's IPv4 default gateway with the configured octet. Desktop CLI requests use `CORTANA_API` and `CORTANA_API_KEY`. The Linux tray opens the installed `cortana.desktop` entry. It uses Python 3, PyGObject, GdkPixbuf and a StatusNotifier host. The tray menu uses libdbusmenu-glib. Restart and Quit use the desktop wrapper's user-service commands. |
| Web | `CORTANA_WEB_PORT` defaults to 5118. `CORTANA_WEB_PASSWORD` enables an optional persistent login. This installation uses owner-managed LAN and Tailscale access. |
| Optional integrations | `CORTANA_GEMINI_KEY` for AI. `CORTANA_TELEGRAM_TOKEN` and `CORTANA_DISCORD_TOKEN` for the bots. `CORTANA_IGDB_CLIENT` and `CORTANA_IGDB_SECRET` for game lookup. Install `yt-dlp` for YouTube tools. |
| Pi power | Configure a scoped sudo rule for the intended host commands. The existing password fallback reads `CORTANA_PASSWORD`. |

Under the same config directory, `CortanaKernel/Network.json` holds location profiles keyed by the default `gateway`. The two bots read their own `Data.json` for group, topic, guild and channel IDs. Telegram Home is the owner's private group.

Start in **Hardware → Devices** once a board announces its outputs. Select Switch or Pulse, optionally select a Boolean sensor as the status source, and choose a dependency and delay if needed. The Pi advertises zero local outputs unless `CortanaKernel/Pins.json` declares a pin map. Wake-on-LAN is under **Utility**.

Both ESP32 sketches join the Pi’s `Cortana` access point and connect to `10.42.0.1:5116`. The Wi-Fi password is embedded in the sketches. Leave the Pi’s internet default route on its Ethernet or other uplink. The Kernel listens for hardware peers on all IPv4 interfaces.

## Run

| Host | Setup and operation |
|---|---|
| Raspberry Pi | Check out the repository at `~/Cortana`. Run `~/Cortana/CortanaKernel/Scripts/cortana install`, then the same script with `start`. The Kernel user unit starts Web. Enable the Telegram and Discord units individually if wanted. Use `status` and `log kernel` to inspect them. |
| Desktop | The shipped user unit expects the repo at `~/Projects/Cortana`. Link `CortanaDesktop/Scripts/cortana` onto your PATH, copy the desktop unit to `~/.config/systemd/user/`, run `systemctl --user daemon-reload`, then `cortana service start`. |
| ESP32 | Install `arduino-cli` and the Espressif ESP32 core on the computer with the USB connection. Use `cortana flash station [port]` for sensors or `cortana flash outputs <port>` for relays. The wrapper installs each sketch’s libraries. Check the relay pin map in [ESP32Outputs.ino](CortanaEmbedded/ESP32Outputs/ESP32Outputs.ino) before flashing. |
| Android | Build and pair the [Android companion](CortanaAndroid/README.md) with the private Kernel API. |
| Reverse proxy | The [nginx config](CortanaKernel/Scripts/nginx) serves the dashboard at `/` and the Kernel at `/api/`. The dashboard’s **Docs** page links to the API reference. |

Push your changes, then run `cortana update` in a shell on the Pi. The Pi pulls the tracked branch and restarts its Cortana services. Use `cortana service restart` for the local desktop agent. [First rollout checklist](CortanaLib/Storage/docs/DEV.md#first-rollout-checklist) · [License](LICENSE)

`cortana pc keep-awake on` uses Caelestia to prevent automatic display sleep, suspend, and lock. When Caelestia is unavailable, the systemd user service holds an idle and sleep inhibitor until you turn it off or the user service manager stops. Use `cortana pc keep-awake off` to release Keep Awake. The same controls are available on the dashboard when the desktop advertises support.
