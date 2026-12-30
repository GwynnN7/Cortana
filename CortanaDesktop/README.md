# Cortana Desktop

Resident desktop agent, CLI, local IPC server, and Linux system tray for Cortana.

Running `cortana` with no arguments starts the resident agent (connected to the Kernel over TCP). Running `cortana <command>` executes the CLI.

## Install

`cortana-desktop.service` builds `CortanaDesktop` into `~/.local/share/cortana/desktop/` and symlinks `~/.local/bin/cortana` to the built binary on every start.

```bash
install -m 644 Scripts/cortana-desktop.service ~/.config/systemd/user/
systemctl --user daemon-reload
systemctl --user enable --now cortana-desktop
```

Make sure `~/.local/bin` is on your `PATH`. Configure environment variables in `~/.config/environment.d/cortana.conf` (then run `systemctl --user daemon-reload` and start a fresh session).

## CLI commands

### Kernel & AI

| Command | Description |
|---|---|
| `cortana chat` | Interactive persistent conversation (`/reset` clears it, `/exit` or `Ctrl-D` quits) |
| `cortana chat <message>` | Send one message through the persistent desktop conversation (exits 1 on error) |
| `cortana ask <question>` | One-shot question without conversation history (exits 1 on error, stderr only) |
| `cortana status` | Show devices, sensors, automation, services, and local machine metrics |
| `cortana snapshot` | Fetch one compact JSON `CortanaSnapshot` from `GET /snapshot` |
| `cortana events` | Stream live `CortanaSnapshot` updates from `GET /events` as NDJSON (one JSON object per line) |
| `cortana open` | Open `cortana.desktop` (falling back to the dashboard URL derived from `CORTANA_API`) |
| `cortana modules` | Show Kernel module status |
| `cortana pc` | Show what the Kernel last heard from this machine |
| `cortana pc pause \| play` | Pause or resume the desktop media player via the Kernel |
| `cortana publish <type> [--level Info\|Warning\|Messages] <message\|->` | Publish a Kernel notification (default level `Messages`; `-` reads from stdin) |
| `cortana api [-delete] [--json] [route] [-act\|-cmd\|-val\|-msg\|-txt\|-kind <value>]` | Raw GET/POST/DELETE against the Kernel API (`--json` outputs raw JSON; bare `cortana api` prints identity and Pi temperature) |

### Local desktop & IPC

| Command | Description |
|---|---|
| `cortana screen [on\|off\|toggle\|status] [--json]` | Toggle virtual screen sharing to the Pi display via the resident agent's IPC socket (default: `toggle`; `status --json` returns machine-readable JSON) |
| `cortana pc keep-awake [on\|off]` | Control the local idle/sleep inhibitor (Caelestia IPC or systemd fallback) |
| `cortana monitor [--watch]` | Live local CPU, GPU, RAM, disk, and temperature bars |
| `cortana idle [on\|off\|start\|stop\|1\|0]` | Write or read `$XDG_RUNTIME_DIR/cortana/idle` (for `hypridle` callbacks) |
| `cortana notify [-t Title]` | Strip ANSI codes from piped stdin and send a desktop notification via `notify-send` |

### Service & development

| Command | Description |
|---|---|
| `cortana service [status] [--json]` | Show `systemctl --user status cortana-desktop` (or machine-readable JSON with `--json`) |
| `cortana service start \| stop \| restart` | Control the `cortana-desktop` user service |
| `cortana service build` | Build Release output into `~/.local/share/cortana/desktop` and refresh `~/.local/bin/cortana` |
| `cortana git status` | Show `git status` for the local Cortana checkout |
| `cortana help` | Print command help |

## Local IPC (`desktop.sock`)

When the resident agent is running, it listens on a Unix domain socket:

- **Linux:** `$XDG_RUNTIME_DIR/cortana/desktop.sock` (`0600`)
- **Windows:** `%LOCALAPPDATA%\cortana\desktop.sock`

The protocol is one newline-delimited JSON request followed by one JSON response:

```json
{"command":"screen","argument":"toggle"}
```

```json
{"ok":true,"message":"Screen sharing enabled (CORTANA -> cortana@192.168.1.117:5900)"}
```

### IPC commands

| Command | Arguments | Behavior |
|---|---|---|
| `screen` | `toggle` (default), `on`, `off`, `status` | **Linux only.** Manages `wayvnc` as a child process of the resident agent, probes the VNC TCP port natively, creates/removes the Hyprland headless output when running under Hyprland, switches the Pi between `cage@tty1.service` and `vnc-monitor@tty1.service` over SSH, and cleans up automatically on failure or agent exit. |

## Virtual screen sharing (`cortana screen`)

`wayvnc` captures an existing Wayland output and does not create virtual outputs on its own. When running under Hyprland, `CortanaDesktop` creates and removes the headless output (`CORTANA` by default) automatically, while Hyprland applies the resolution, position, and scale from your Hyprland config:

```lua
hl.monitor({ output = "CORTANA", mode = "800x480@60", position = "auto-left", scale = 1 })
```

Or in classic `.conf` syntax:

```ini
monitor = CORTANA, 800x480@60, auto-left, 1
```

On non-Hyprland Wayland compositors, `hyprctl` is skipped and `wayvnc` binds directly to `CORTANA_SCREEN_OUTPUT`.

## Environment variables

| Variable | Default | Purpose |
|---|---|---|
| `CORTANA_API` | *(required for HTTP CLI)* | Kernel API base URL |
| `CORTANA_API_KEY` | — | API key sent as `X-Api-Key` |
| `CORTANA_TCP_PORT` | *(required for agent)* | Kernel TCP port for the desktop agent |
| `CORTANA_KERNEL_OCTET` | `117` | Last IPv4 octet combined with the default gateway to reach the Pi |
| `CORTANA_PATH` | `~/Projects/Cortana` | Local repository path (used by `service build` and `git`) |
| `CORTANA_DESKTOP_OUT` | `~/.local/share/cortana/desktop` | Build/install directory for `CortanaDesktop` |
| `CORTANA_PI_HOST` | `${CORTANA_PI_USER}@<gateway>.${CORTANA_KERNEL_OCTET}` | Explicit SSH target for `cortana screen` (falls back to `CORTANA_API` host if no IPv4 gateway) |
| `CORTANA_PI_USER` | `cortana` | SSH user when deriving the Pi host |
| `CORTANA_SCREEN_OUTPUT` | `CORTANA` | Wayland output captured by `wayvnc` |
| `CORTANA_SCREEN_BIND` | `0.0.0.0` | Listen address for `wayvnc` |
| `CORTANA_SCREEN_PORT` | `5900` | Listen port for `wayvnc` |
| `CORTANA_KIOSK_SERVICE` | `cage@tty1.service` | Pi kiosk systemd unit stopped while sharing |
| `CORTANA_VNC_SERVICE` | `vnc-monitor@tty1.service` | Pi VNC viewer systemd unit started while sharing |

## Tray, idle reporting, and Keep Awake

- **Linux tray**: Started automatically by the resident agent (`Scripts/cortana-tray.py`). Requires Python 3, PyGObject, GdkPixbuf, a StatusNotifier host, and `libdbusmenu-glib`.
- **Idle reporting**: Configure `hypridle` to call `cortana idle on` and `cortana idle off`. See [Desktop idle reporting](../docs/operations.md#desktop-idle-reporting).
- **Keep Awake**: Uses Caelestia IPC when available, falling back to a systemd user idle/sleep inhibitor.
