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

Set values in `~/.config/cortana/.env` on each participating machine. The .NET processes read this file. Export variables in the invoking shell for the desktop wrapper’s direct HTTP and deployment commands.

| Component | Settings |
|---|---|
| Kernel and clients | `CORTANA_API` (Kernel base URL), `CORTANA_API_KEY` (sent in `X-Api-Key`), `CORTANA_API_PORT` (Kernel listener), `CORTANA_TCP_PORT` (station and desktop listener). |
| Desktop | `CORTANA_KERNEL_HOST` selects the Pi for TCP. The Linux tray opens the installed `cortana.desktop` entry. It uses Python 3, PyGObject, GdkPixbuf and a StatusNotifier host. The tray menu uses libdbusmenu-glib. Restart and Quit use the desktop wrapper's user-service commands. |
| Web | `CORTANA_WEB_PORT` defaults to 5118. `CORTANA_WEB_PASSWORD` enables an optional persistent login. This installation uses owner-managed LAN and Tailscale access. |
| Optional integrations | `CORTANA_GEMINI_KEY` for AI. `CORTANA_TELEGRAM_TOKEN` and `CORTANA_DISCORD_TOKEN` for the bots. `CORTANA_IGDB_CLIENT` and `CORTANA_IGDB_SECRET` for game lookup. Install `yt-dlp` for YouTube tools. |
| Pi power | Configure a scoped sudo rule for the intended host commands. The existing password fallback reads `CORTANA_PASSWORD`. |

Under the same config directory, `CortanaKernel/Network.json` holds profiles with `location`, `gateway`, `desktopIp` and `desktopMac`. The two bots read their own `Data.json` for group, topic, guild and channel IDs. Telegram Home is the owner's private group.

## Run

| Host | Setup and operation |
|---|---|
| Raspberry Pi | Check out the repository at `~/Cortana`. Run `~/Cortana/CortanaKernel/Scripts/cortana install`, then the same script with `start`. The Kernel user unit starts Web. Enable the Telegram and Discord units individually if wanted. Use `status` and `log kernel` to inspect them. |
| Desktop | The shipped user unit expects the repo at `~/Projects/Cortana`. Link `CortanaDesktop/Scripts/cortana` onto your PATH, copy the desktop unit to `~/.config/systemd/user/`, run `systemctl --user daemon-reload`, then `cortana service start`. |
| ESP32 | Install `arduino-cli` and the Espressif ESP32 core. Copy `CortanaEmbedded/ESP32Station/secrets.example.h` to `secrets.h` beside it and fill in the network details. Run the **Pi** wrapper with `flash [port]`. It saves a private config copy and removes the working secret after flashing. Override board/port with `CORTANA_ESP32_FQBN` / `CORTANA_ESP32_PORT`. |
| Android | Build and pair the [Android companion](CortanaAndroid/README.md) with the private Kernel API. |
| Reverse proxy | The [nginx config](CortanaKernel/Scripts/nginx) serves the dashboard at `/` and the Kernel at `/api/`. The dashboard’s **Docs** page links to the API reference. |

Push your changes, then run `cortana update` in a shell on the Pi. The Pi pulls the tracked branch and restarts its Cortana services. Use `cortana service restart` for the local desktop agent. [First rollout checklist](CortanaLib/Storage/docs/DEV.md#first-rollout-checklist) · [License](LICENSE)

`cortana pc keep-awake on` uses Caelestia to prevent automatic display sleep, suspend, and lock. When Caelestia is unavailable, the systemd user service holds an idle and sleep inhibitor until you turn it off or the user service manager stops. Use `cortana pc keep-awake off` to release Keep Awake. The same controls are available on the dashboard when the desktop advertises support.
