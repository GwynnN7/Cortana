# Operations

Deploy, roll out and run Cortana on the Pi and desktop. Open verification work is tracked in the [roadmap](roadmap.md).

## Release flow

```mermaid
flowchart LR
    P["git push main"] --> U["cortana update (on Pi)"]
    U --> F["fast-forward checkout"]
    F -->|"pull fails"| X["exit, nothing restarted"]
    F --> R["reload user units"]
    R --> S["restart Kernel, Web<br/>+ enabled or running bots"]
    S --> B["units publish to<br/>~/.local/share/cortana/apps/"]
```

Each service builds into a fixed directory under `~/.local/share/cortana/apps/` with its own cache under `~/.cache/cortana/`. Use `cortana service restart` for the local desktop agent.

If the reverse proxy returns 502 during a build, check the Web journal. The Kernel unit wants Web. Optional bots have independent boot enablement.

## Rollout checklist

Use this after changing the Kernel, agent, station firmware, device model or Android app. Kernel startup can restore configured local switch outputs and evaluate enabled automation. Check board pin mappings and configure each device from its announced outputs before testing on a live load.

```mermaid
flowchart TD
    A["1. Update the Pi"] --> B["2. Desktop agent + station"]
    B --> C["3. Media + reminders"]
    C --> D["4. Dashboard + schedule"]
    D --> E["5. Android"]
    E --> F["6. Services + bots"]
```

1. **Update the Pi.** If the installed wrapper still uses the former release script, refresh once and call the updated wrapper directly:

   ```bash
   cd ~/Cortana
   git pull --ff-only origin main
   rollout_started=$(date --iso-8601=seconds)
   ./CortanaKernel/Scripts/cortana update
   ```

   Expect `Cortana updated`. On a build or start failure, run `cortana log <service>`.

2. **Desktop agent and station.** With the v1 agent connected, run `cortana pc` twice at least 35 seconds apart. Expect numeric readings, advancing uptime, newer metrics and facts timestamps and a steady connected-since time. Walk past the station and confirm Station Motion changes in Sensors. On the Pi, read only new Kernel messages:

   ```bash
   journalctl --user -u cortana-kernel --since "$rollout_started" --no-pager
   ```

   Expect no new `$.values.name` errors or malformed-frame summaries. Through the dashboard's `/api/` prefix, public health and OpenAPI should answer and a keyless `GET /api/snapshot` should return 401. Use read-only checks for device states and registered outputs.

3. **Media and reminders.** Restart the desktop agent service. With media playing, run `cortana pc pause` twice and `cortana pc play` once. Expect paused, paused, playing. With no player, expect a clear failure. With fullscreen and DND inactive, use **Devices → computer → Remind** and press **Done** within 25 seconds. Dismiss a second reminder and confirm it never counts as Done.

4. **Dashboard and schedule.** Open and refresh `/quick/lamp` and `/quick/sleep`, then go Back. Expect no write or state change. In **Hardware → Devices**, open the computer and group editors, check source and channel pairs and the supply choice, then cancel. In **Utility → Schedules**, create a daily `SendNotification` for the next local minute. Expect one recorded outcome and a next occurrence the following day. Disable it afterward.

5. **Android.** Install the debug APK and pair with the private `/api/` URL and key. Check the timestamp on Wi-Fi and on cellular over Tailscale. Drop the tunnel and expect a failed refresh with stale status, then reconnect. Check Quick Settings toggles with notification permission denied. Enable Android alerts in dashboard Settings, grant permission, background the app and confirm a timestamp change and a harmless alert. Repeat with the phone locked. Use the fake Kernel for action-count checks, or pick a physically verified non-shared load.

6. **Services and bots.** Check Kernel and Web unit status and startup configuration. If using bots, check **Core → Integration health**, run a read-only Telegram command and a Discord slash command, and verify Discord mentions, guild membership and voice events after a reconnect. Keep the existing boot path until the user units have proven themselves at a later planned boot.

> [!NOTE]
> The device model upgrade archives old registrations as `Registrations.json.before-device-reset` and starts with an empty device list. Old output values stay in `Channels.json`. New registrations use `DeviceChannels.json`. Retained sensors and history are untouched.

## Desktop idle reporting

Desk Activity follows the most recent `cortana idle` callback: idle off reads **On**, idle on reads **Off**. Use a Hypridle listener dedicated to reporting input. `ignore_inhibit` applies only to this listener, so Keep Awake can block locking and suspend without changing what counts as desk activity.

```ini
listener {
    timeout = 300
    ignore_inhibit = true
    on-timeout = cortana idle on
    on-resume = cortana idle off
}
```

Restart afterwards with `systemctl --user restart hypridle.service`.

```mermaid
flowchart TD
    KA["cortana pc keep-awake on"] --> Q{"Caelestia available?"}
    Q -->|yes| IPC["Set idle mode through Quickshell IPC"]
    Q -->|no| UNIT["Start cortana-keep-awake.service<br/>(logind idle:sleep inhibitor)"]
```

- The fallback needs a running systemd user manager and permission to take a sleep inhibitor without a prompt. On a headless boot with no login session, check logind and polkit.
- Inspect the lock with `systemd-inhibit --list`. Release it with `cortana pc keep-awake off`. Errors: `journalctl --user -u cortana-keep-awake.service`.
- `cortana idle` writes `$XDG_RUNTIME_DIR/cortana/idle`. The agent keeps reading the old marker until the next callback so upgrades preserve the current reading.

## Pi kiosk display

A DSI touchscreen attached to the Raspberry Pi runs `CortanaWeb`'s `/kiosk` view (800×480 touch layout) in Chromium under `cage` on `tty1`.

### Files

| File | Install path | Role |
|---|---|---|
| [cage@.service](../CortanaKernel/Scripts/cage@.service) | `/etc/systemd/system/cage@.service` | System unit that owns `tty1` (replaces `getty@tty1`) and launches `cage` as the Cortana user |
| [cage.pam](../CortanaKernel/Scripts/cage.pam) | `/etc/pam.d/cage` | Minimal PAM session so `cage` gets a `logind` seat for DRM and touch input |
| [vnc-monitor@.service](../CortanaKernel/Scripts/vnc-monitor@.service) | `/etc/systemd/system/vnc-monitor@.service` | System unit that owns `tty1` (replaces `getty@tty1`) and launches `vnc-monitor` as the Cortana user |
| [cortana-kiosk](../CortanaKernel/Scripts/cortana-kiosk) | `/usr/local/bin/cortana-kiosk` | Waits for HTTP 200, clears stale Chromium tabs, and launches Chromium on Wayland (`--kiosk --ozone-platform=wayland`) |
| [install-kiosk](../CortanaKernel/Scripts/install-kiosk) | Run in place | Installs packages, invisible cursor theme, PAM profile, launcher, and `cage@tty1.service` |
| [setup-pi-vnc](../CortanaKernel/Scripts/setup-pi-vnc) | Run in place | Installs everything required to enable the desktop cortana screen share |

### Setup

1. On the Raspberry Pi, optionally set `CORTANA_KIOSK_URL` in `~/.config/cortana/.env` (for example your Tailscale HTTPS `/kiosk?touch=1` URL). When unset, the launcher opens `http://127.0.0.1:${CORTANA_WEB_PORT}/kiosk?touch=1`.
2. Run the installer:

   ```bash
   ~/Cortana/CortanaKernel/Scripts/install-kiosk
   ```

   This installs `cage`, `chromium` and `fonts-noto-color-emoji` (required for emoji icons on Raspberry Pi OS Lite), builds a 24×24/32×32 transparent XCursor theme under `/usr/share/icons/invisible` and `~/.icons/default/cursors` (so `wlroots` hides the pointer arrow), adds the user to `video`, `input` and `render`, disables `getty@tty1`, and enables `cage@tty1.service`.

3. Restart or inspect the kiosk service any time with:

   ```bash
   sudo systemctl restart cage@tty1
   journalctl -u cage@tty1 -n 50 --no-pager
   ```

   `cage` runs with `-s`, so plugging in a keyboard and pressing `Ctrl+Alt+F2` still opens a normal local TTY login.

### Software brightness and Sleep mode

- If the DSI panel exposes `/sys/class/backlight/*/brightness` writable by group `video` (such as `10-0045` on Pi DSI displays), the Kernel automatically advertises `RaspberryInfo.Brightness` and handles `RaspberryCommand.SetBrightness`.
- The kiosk top-right `−` / `+` buttons step brightness between `20%` and `100%`. Tapping the moon button or entering `SleepMode` turns the hardware backlight to `0%` behind a full-screen wake shield so the first touch only wakes the display without clicking buttons underneath.
- Day and Night default brightness levels follow Cortana's `TimeContext` (`Day` / `Night`) and can be adjusted in the kiosk **Customize → Home** dialog. When woken during `SleepMode`, the display turns back off automatically after 20 seconds of inactivity.

### Virtual screen sharing (`cortana screen`)

`cortana screen [on|off|toggle|status]` runs inside `CortanaDesktop` over its local Unix domain socket (`$XDG_RUNTIME_DIR/cortana/desktop.sock`), sharing a virtual desktop output to the Pi touchscreen via `wayvnc` and switching the Pi between `cage@tty1.service` and `vnc-monitor@tty1.service`.

- **Host resolution**: Uses `CORTANA_PI_HOST` if set; otherwise combines `CORTANA_PI_USER` (default `cortana`) with the default IPv4 gateway's `/24` prefix and `CORTANA_KERNEL_OCTET` (default `117`), falling back to the `CORTANA_API` host.
- **Compositor behavior**: `wayvnc` does not create virtual outputs on its own. When running under Hyprland, `cortana screen` creates and removes the headless output (`CORTANA` by default) automatically, while leaving mode, position, and scale to your Hyprland config (e.g. `hl.monitor({ output = "CORTANA", mode = "800x480@60", position = "auto", scale = 1 })` or `monitor = CORTANA, 800x480@60, auto-left, 1`). On other Wayland compositors it manages `wayvnc` and the Pi services directly against `CORTANA_SCREEN_OUTPUT`.
- **Optional overrides**: `CORTANA_SCREEN_OUTPUT` (`CORTANA`), `CORTANA_SCREEN_BIND` (`0.0.0.0`), `CORTANA_SCREEN_PORT` (`5900`), `CORTANA_KIOSK_SERVICE` (`cage@tty1.service`), `CORTANA_VNC_SERVICE` (`vnc-monitor@tty1.service`).
