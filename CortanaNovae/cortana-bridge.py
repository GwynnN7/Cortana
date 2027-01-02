#!/usr/bin/env python3
"""Persistent stdlib-only bridge between the Caelestia Cortana plugin and CortanaDesktop CLI.

All interaction with Cortana Kernel and the local CortanaDesktop agent passes exclusively
through `cortana` CLI commands:
  - `cortana events`
  - `cortana snapshot`
  - `cortana service [status --json | start | stop | restart]`
  - `cortana screen [status --json | toggle | on | off]`
  - `cortana api <route> [-act <value>] [-delete]`
  - `cortana ask <question>`
  - `cortana notify -t <title>`
  - `cortana open`

Reads newline-delimited JSON commands on stdin and writes newline-delimited JSON events on stdout:
  - {"event": "service", "service": ..., "state": ..., "loaded": bool, "active": bool, "ipc": bool}
  - {"event": "screen", "available": bool, "active": bool, "output": ..., "host": ...}
  - {"event": "connection", "state": "connected|connecting|offline|unconfigured", "error": ...}
  - {"event": "snapshot", "data": <CortanaSnapshot>}
  - {"event": "actionResult", "ok": bool, "action": ..., "message": ...}
  - {"event": "askChunk", "id": ..., "text": ...}
  - {"event": "askResult", "id": ..., "ok": bool, "question": ..., "reply": ..., "error": ...}
"""

from __future__ import annotations

import codecs
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import threading
import time
import urllib.parse
from pathlib import Path

STOP = threading.Event()
RECONNECT = threading.Event()
WRITE_LOCK = threading.Lock()
EVENTS_PROC_LOCK = threading.Lock()
EVENTS_PROC: subprocess.Popen[str] | None = None
INBOX_LOCK = threading.Lock()
LAST_INBOX_VERSION: str | None = None

ANSI_RE = re.compile(r"\x1b\[[0-9;]*m")
SERVICE_INTERVAL_SECONDS = 8.0


def cortana_bin() -> str:
    found = shutil.which("cortana")
    if found:
        return found
    candidate = Path.home() / ".local" / "bin" / "cortana"
    if candidate.exists():
        return str(candidate)
    return "cortana"


def strip_ansi(text: str) -> str:
    return ANSI_RE.sub("", text).strip()


def run_cortana(
    args: list[str],
    *,
    stdin_text: str | None = None,
    timeout: float = 15.0,
) -> tuple[int, str, str]:
    """Run `cortana <args>` and return (returncode, stdout, stderr)."""
    try:
        proc = subprocess.run(
            [cortana_bin(), *args],
            input=stdin_text,
            capture_output=True,
            text=True,
            timeout=timeout,
        )
        return proc.returncode, proc.stdout, proc.stderr
    except FileNotFoundError:
        return 127, "", "cortana command not found in PATH"
    except subprocess.TimeoutExpired:
        return 124, "", f"cortana {' '.join(args[:2])} timed out"
    except OSError as exc:
        return 1, "", str(exc)


def terminate_events_proc() -> None:
    with EVENTS_PROC_LOCK:
        proc = EVENTS_PROC
    if proc is not None and proc.poll() is None:
        try:
            proc.terminate()
        except OSError:
            pass


def emit(payload: dict) -> None:
    line = json.dumps(payload, separators=(",", ":"), ensure_ascii=False)
    with WRITE_LOCK:
        try:
            sys.stdout.write(line + "\n")
            sys.stdout.flush()
        except BrokenPipeError:
            STOP.set()
            RECONNECT.set()
            terminate_events_proc()
            os.kill(os.getpid(), signal.SIGTERM)


def normalize_snapshot(raw: object) -> dict | None:
    if not isinstance(raw, dict):
        return None
    return {
        "timestamp": raw.get("timestamp", ""),
        "sensors": raw.get("sensors") if isinstance(raw.get("sensors"), list) else [],
        "devices": raw.get("devices") if isinstance(raw.get("devices"), list) else [],
        "sources": raw.get("sources") if isinstance(raw.get("sources"), list) else [],
        "automation": raw.get("automation") if isinstance(raw.get("automation"), dict) else {},
        "raspberry": raw.get("raspberry") if isinstance(raw.get("raspberry"), list) else [],
        "services": raw.get("services") if isinstance(raw.get("services"), list) else [],
        "inboxVersion": raw.get("inboxVersion") or "",
        "unreadNotifications": int(raw.get("unreadNotifications") or 0),
        "activeWarning": raw.get("activeWarning") or "",
    }


def fetch_notifications_async(force: bool = False, version: str | None = None) -> None:
    global LAST_INBOX_VERSION
    with INBOX_LOCK:
        if not force and version is not None and version == LAST_INBOX_VERSION:
            return
        LAST_INBOX_VERSION = version

    def _run() -> None:
        rc, raw_out, _ = run_cortana(["notifications", "--json"], timeout=10.0)
        if rc != 0:
            return
        try:
            data = json.loads(raw_out)
            entries = data.get("entries") if isinstance(data, dict) else None
            if isinstance(entries, list):
                emit({"event": "notifications", "entries": entries})
        except json.JSONDecodeError:
            pass

    threading.Thread(target=_run, daemon=True).start()


def query_service_status() -> dict:
    rc, raw_out, raw_err = run_cortana(["service", "status", "--json"], timeout=8.0)
    if rc == 0:
        try:
            data = json.loads(raw_out)
            if isinstance(data, dict):
                state = str(data.get("state", "unknown")).strip().lower() or "unknown"
                return {
                    "service": str(data.get("service", "cortana-desktop")),
                    "state": state,
                    "subState": "",
                    "loaded": state != "not-found",
                    "active": bool(data.get("active", state == "active")),
                    "ipc": bool(data.get("ipc", False)),
                }
        except json.JSONDecodeError:
            pass
    return {
        "service": "cortana-desktop",
        "state": "not-found" if rc == 127 else "unknown",
        "subState": "",
        "loaded": False,
        "active": False,
        "ipc": False,
        "error": strip_ansi(raw_err) or strip_ansi(raw_out),
    }


def query_screen_status() -> dict:
    rc, raw_out, raw_err = run_cortana(["screen", "status", "--json"], timeout=10.0)
    if rc == 0:
        try:
            data = json.loads(raw_out)
            if isinstance(data, dict):
                return {
                    "available": bool(data.get("agentRunning", False)),
                    "active": bool(data.get("active", False)),
                    "output": str(data.get("output", "")),
                    "host": str(data.get("host", "")),
                }
        except json.JSONDecodeError:
            pass
    return {
        "available": False,
        "active": False,
        "output": "",
        "host": "",
        "error": strip_ansi(raw_err) or strip_ansi(raw_out),
    }


def emit_service_and_screen() -> None:
    emit({"event": "service", **query_service_status()})
    emit({"event": "screen", **query_screen_status()})


def fetch_snapshot_once() -> bool:
    rc, raw_out, raw_err = run_cortana(["snapshot"], timeout=15.0)
    if rc == 0:
        try:
            snap = normalize_snapshot(json.loads(raw_out))
            if snap is not None:
                emit({"event": "connection", "state": "connected", "error": ""})
                emit({"event": "snapshot", "data": snap})
                fetch_notifications_async(force=True, version=snap.get("inboxVersion") or "")
                return True
        except json.JSONDecodeError:
            pass
    detail = strip_ansi(raw_err) or strip_ansi(raw_out) or "Cortana Kernel unreachable"
    state = "unconfigured" if "CORTANA_API is not set" in detail else "offline"
    emit({"event": "connection", "state": state, "error": detail})
    return False


def stream_events_once() -> tuple[str, str]:
    """Run `cortana events` and emit snapshots until exit. Returns (state, error)."""
    global EVENTS_PROC
    try:
        proc = subprocess.Popen(
            [cortana_bin(), "events"],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            bufsize=1,
        )
    except FileNotFoundError:
        return "offline", "cortana command not found in PATH"
    except OSError as exc:
        return "offline", str(exc)

    with EVENTS_PROC_LOCK:
        EVENTS_PROC = proc

    connected = False
    try:
        assert proc.stdout is not None
        for line in proc.stdout:
            if STOP.is_set() or RECONNECT.is_set():
                break
            line = line.strip()
            if not line:
                continue
            try:
                snap = normalize_snapshot(json.loads(line))
            except json.JSONDecodeError:
                continue
            if snap is None:
                continue
            if not connected:
                connected = True
                emit({"event": "connection", "state": "connected", "error": ""})
            emit({"event": "snapshot", "data": snap})
            fetch_notifications_async(version=snap.get("inboxVersion") or "")

        if STOP.is_set() or RECONNECT.is_set():
            terminate_events_proc()

        stderr_text = ""
        if proc.stderr is not None:
            try:
                stderr_text = strip_ansi(proc.stderr.read())
            except OSError:
                pass
        proc.wait(timeout=5)
        if "CORTANA_API is not set" in stderr_text:
            return "unconfigured", stderr_text
        return "offline", stderr_text or "Event stream closed"
    except (OSError, subprocess.TimeoutExpired) as exc:
        terminate_events_proc()
        return "offline", str(exc)
    finally:
        with EVENTS_PROC_LOCK:
            if EVENTS_PROC is proc:
                EVENTS_PROC = None
        if proc.poll() is None:
            try:
                proc.kill()
            except OSError:
                pass


def events_loop() -> None:
    backoff = 3.0
    while not STOP.is_set():
        RECONNECT.clear()
        emit({"event": "connection", "state": "connecting", "error": ""})

        started = time.monotonic()
        err_state, err_msg = stream_events_once()
        if STOP.is_set():
            break
        if RECONNECT.is_set():
            backoff = 3.0
            continue

        if time.monotonic() - started >= 20.0:
            backoff = 3.0
        emit({"event": "connection", "state": err_state, "error": err_msg})
        wait_for = 10.0 if err_state == "unconfigured" else backoff
        RECONNECT.wait(wait_for)
        if err_state != "unconfigured":
            backoff = min(15.0, backoff * 1.5)


def service_monitor_loop() -> None:
    last_svc: dict | None = None
    last_scr: dict | None = None
    while not STOP.is_set():
        svc = query_service_status()
        if svc != last_svc:
            last_svc = svc
            emit({"event": "service", **svc})

        scr = query_screen_status()
        if scr != last_scr:
            last_scr = scr
            emit({"event": "screen", **scr})

        STOP.wait(SERVICE_INTERVAL_SECONDS)


def run_command(msg: dict) -> None:
    cmd = str(msg.get("cmd", "")).strip()

    if cmd == "refresh":
        emit_service_and_screen()
        if not fetch_snapshot_once():
            RECONNECT.set()
            terminate_events_proc()
        return

    if cmd == "open":
        rc, raw_out, raw_err = run_cortana(["open"], timeout=10.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({"event": "actionResult", "ok": rc == 0, "action": "open", "message": detail})
        return

    if cmd == "service":
        action = str(msg.get("action", "")).strip()
        if action not in ("start", "stop", "restart"):
            emit({"event": "actionResult", "ok": False, "action": "service", "message": f"Invalid action: {action}"})
            return
        rc, raw_out, raw_err = run_cortana(["service", action], timeout=60.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({
            "event": "actionResult",
            "ok": rc == 0,
            "action": f"service:{action}",
            "message": detail or f"cortana-desktop {action}",
        })
        emit_service_and_screen()
        return

    if cmd == "screen":
        action = str(msg.get("action", "toggle")).strip() or "toggle"
        if action not in ("on", "off", "toggle", "status"):
            emit({"event": "actionResult", "ok": False, "action": "screen", "message": f"Invalid screen action: {action}"})
            return
        rc, raw_out, raw_err = run_cortana(["screen", action], timeout=30.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({
            "event": "actionResult",
            "ok": rc == 0,
            "action": f"screen:{action}",
            "message": detail,
        })
        emit({"event": "screen", **query_screen_status()})
        return

    if cmd == "toggle_device":
        device = str(msg.get("device", "")).strip()
        action = str(msg.get("action", "Toggle")).strip() or "Toggle"
        if not device:
            return
        route = f"devices/{urllib.parse.quote(device, safe='')}"
        rc, raw_out, raw_err = run_cortana(["api", route, "-act", action], timeout=15.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({"event": "actionResult", "ok": rc == 0, "action": f"device:{device}", "message": detail})
        return

    if cmd == "automation":
        action = str(msg.get("action", "Toggle")).strip() or "Toggle"
        rc, raw_out, raw_err = run_cortana(["api", "automation", "-act", action], timeout=15.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({"event": "actionResult", "ok": rc == 0, "action": "automation", "message": detail})
        return

    if cmd == "sleep_mode":
        action = str(msg.get("action", "Toggle")).strip() or "Toggle"
        rc, raw_out, raw_err = run_cortana(["api", "automation/sleep", "-act", action], timeout=15.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({"event": "actionResult", "ok": rc == 0, "action": "sleep_mode", "message": detail})
        return

    if cmd == "release_holds":
        rc, raw_out, raw_err = run_cortana(["api", "-delete", "automation/holds"], timeout=15.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({"event": "actionResult", "ok": rc == 0, "action": "release_holds", "message": detail})
        return

    if cmd == "dismiss_notification":
        nid = str(msg.get("id", "")).strip()
        ver = str(msg.get("version", "")).strip()
        if not nid or not ver:
            return
        rc, raw_out, raw_err = run_cortana(["notifications", "dismiss", nid, ver], timeout=15.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({"event": "actionResult", "ok": rc == 0, "action": "dismiss_notification", "message": detail})
        fetch_notifications_async(force=True)
        return

    if cmd == "read_all_notifications":
        rc, raw_out, raw_err = run_cortana(["notifications", "read-all"], timeout=15.0)
        detail = strip_ansi(raw_err) or strip_ansi(raw_out)
        emit({"event": "actionResult", "ok": rc == 0, "action": "read_all_notifications", "message": detail})
        fetch_notifications_async(force=True)
        return

    if cmd == "ask":
        message = str(msg.get("message", "")).strip()
        if not message:
            return
        req_id = msg.get("id")
        notify = bool(msg.get("notify", False))
        try:
            proc = subprocess.Popen(
                [cortana_bin(), "ask", message],
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
            )
        except FileNotFoundError:
            emit({
                "event": "askResult",
                "id": req_id,
                "ok": False,
                "question": message,
                "reply": "",
                "error": "cortana command not found in PATH",
            })
            return
        except OSError as exc:
            emit({
                "event": "askResult",
                "id": req_id,
                "ok": False,
                "question": message,
                "reply": "",
                "error": str(exc),
            })
            return

        timed_out = threading.Event()

        def _kill_on_timeout() -> None:
            timed_out.set()
            try:
                proc.kill()
            except OSError:
                pass

        timer = threading.Timer(120.0, _kill_on_timeout)
        timer.daemon = True
        timer.start()

        decoder = codecs.getincrementaldecoder("utf-8")(errors="replace")
        chunks: list[str] = []
        stderr_bytes = b""
        rc = 1
        try:
            assert proc.stdout is not None
            fd = proc.stdout.fileno()
            while True:
                raw = os.read(fd, 4096)
                if not raw:
                    break
                piece = decoder.decode(raw)
                if piece:
                    chunks.append(piece)
                    preview = strip_ansi("".join(chunks))
                    if preview:
                        emit({"event": "askChunk", "id": req_id, "text": preview})
            tail = decoder.decode(b"", final=True)
            if tail:
                chunks.append(tail)
            stderr_bytes = proc.stderr.read() if proc.stderr is not None else b""
            rc = proc.wait(timeout=5.0)
        except (OSError, subprocess.TimeoutExpired) as exc:
            stderr_bytes = str(exc).encode("utf-8")
            rc = 1
        finally:
            timer.cancel()

        clean_out = strip_ansi("".join(chunks))
        clean_err = strip_ansi(stderr_bytes.decode("utf-8", errors="replace"))
        if timed_out.is_set():
            clean_err = "cortana ask timed out"
            rc = 124
        ok = rc == 0 and bool(clean_out)
        emit({
            "event": "askResult",
            "id": req_id,
            "ok": ok,
            "question": message,
            "reply": clean_out if ok else "",
            "error": "" if ok else (clean_err or clean_out or "Failed to get response from Cortana"),
        })
        if ok and notify:
            run_cortana(["notify", "-t", "Cortana"], stdin_text=clean_out, timeout=10.0)
        return

    if cmd == "notify":
        message = str(msg.get("message", "")).strip()
        title = str(msg.get("title", "Cortana")).strip() or "Cortana"
        if not message:
            return
        run_cortana(["notify", "-t", title], stdin_text=message, timeout=10.0)
        return


def stdin_loop() -> None:
    try:
        for line in sys.stdin:
            if STOP.is_set():
                break
            line = line.strip()
            if not line:
                continue
            try:
                msg = json.loads(line)
            except json.JSONDecodeError:
                continue
            if isinstance(msg, dict):
                threading.Thread(target=run_command, args=(msg,), daemon=True).start()
    finally:
        STOP.set()
        RECONNECT.set()
        terminate_events_proc()


def main() -> int:
    def handle_signal(_signum, _frame) -> None:
        STOP.set()
        RECONNECT.set()
        terminate_events_proc()
        raise SystemExit(0)

    signal.signal(signal.SIGTERM, handle_signal)
    signal.signal(signal.SIGINT, handle_signal)

    svc_thread = threading.Thread(target=service_monitor_loop, daemon=True)
    sse_thread = threading.Thread(target=events_loop, daemon=True)
    svc_thread.start()
    sse_thread.start()

    stdin_loop()
    return 0


if __name__ == "__main__":
    sys.exit(main())
