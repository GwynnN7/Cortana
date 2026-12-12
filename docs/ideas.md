# Ideas

Unscheduled experiments. Nothing here is committed work: build an idea only when its **Gate** is met. Committed work is in the [roadmap](roadmap.md).

```mermaid
flowchart TD
    I["Ideas"] --> HW["New hardware"]
    I --> DK["Desktop"]
    I --> AT["Attention and context"]
    I --> EN["Environment"]
    I --> PL["Platform"]

    HW --> H1["Pi room terminal<br/>display + speaker + mic"]
    HW --> H2["ESP32 camera dial<br/>cam + encoder + OLED"]
    HW --> H3["Station LED / voice"]
    DK --> D1["Hotkeys + richer controls"]
    DK --> D2["Richer activity context"]
    AT --> A1["Proactive messaging"]
    EN --> E1["Ventilation + weather"]
    EN --> E2["Sleep prediction"]
    PL --> P1["Mobile push provider"]
    PL --> P2["Provisioned device identity"]
```

## New hardware

### 1. Pi room terminal: display + speaker + microphone

A screen, speaker and microphone on the Raspberry Pi that runs the Kernel. It shows live status, reads out notifications and talks to the assistant.

```mermaid
flowchart LR
    subgraph Pi["Raspberry Pi 4"]
        K["Kernel<br/>HTTP API, AI at /ai"]
        WEB["Web dashboard :5118"]
        T["CortanaTerminal<br/>(new client)"]
        KIOSK["Chromium kiosk"]
        K <--> WEB
        K <-->|"HTTP + SSE<br/>(CortanaClient)"| T
        WEB --> KIOSK
    end
    MIC["Microphone"] --> T
    T --> SPK["Speaker"]
    KIOSK --> DSP["Display"]
    BTN["Push-to-talk button<br/>(GPIO or touch)"] --> T
```

```mermaid
sequenceDiagram
    participant U as User
    participant T as CortanaTerminal
    participant K as Kernel /ai
    U->>T: press and hold, speak
    T->>T: capture audio, speech-to-text
    T->>K: text prompt
    K-->>T: reply (tools run in the Kernel)
    T->>U: text-to-speech on the speaker
    K-->>T: notification (SSE)
    T->>U: speak or show it
```

| Piece | Options | Notes |
|---|---|---|
| Display | Official Pi touch display or HDMI panel, running Chromium in kiosk mode | Add a compact "terminal" route to the dashboard. Presentation stays in Web. |
| Speaker | USB speaker, or I²S amp such as MAX98357A | Prefer USB first to avoid pin and overlay work. |
| Microphone | USB mic, or I²S MEMS mic such as INMP441 | A USB conference speakerphone covers both, with echo cancellation. |
| Speech to text | Cloud, or local `whisper.cpp` | Local models compete with the Kernel for the Pi 4's CPU. Measure first. |
| Text to speech | Cloud, or local Piper | Same constraint. Streaming sentence by sentence hides latency. |

**Fit with the architecture.** A new client process with its own systemd unit, built on `CortanaClient`. The Kernel gets no audio code. The terminal can be absent without affecting anything else. The AI module stays optional. If it is disabled, the terminal shows status only.

**Open decisions**

- Trust level of a voice in the room. Default to the read-only (untrusted) tool set unless the terminal is explicitly owner-paired.
- Whether the mic is physically switchable, and a visible state when listening.
- Where speech processing runs: cloud or the Pi.

| Step | Scope | Gate to continue |
|---|---|---|
| 1 | Kiosk dashboard only. No new code. | It gets looked at. |
| 2 | Speak selected notifications (Messages level). | Spoken alerts are useful and not annoying. |
| 3 | Push-to-talk to `/ai`. | One recurring voice request replaces opening the dashboard. |
| 4 | Wake word and a persistent listener. | Push-to-talk is used daily. |

### 2. ESP32 camera dial: camera + rotary encoder + OLED

A small desk or wall node. The OLED shows state, the encoder gives a physical control, the camera provides on-demand snapshots.

```mermaid
flowchart LR
    subgraph Node["ESP32 node (camera-capable board)"]
        CAM["Camera"]
        ENC["Rotary encoder<br/>A, B, press"]
        OLED["OLED (I²C)"]
        MCU(("ESP32"))
        CAM --> MCU
        ENC --> MCU
        MCU --> OLED
    end
    MCU <-->|"TCP :5116<br/>JSON lines"| K["Kernel / Fabric"]
    MCU -.->|"HTTP snapshot.jpg<br/>on demand"| K
    K --> AUTO["Automation binds"]
    K --> UI["Dashboard / bots / Android"]
```

| Part | First use | Maps to |
|---|---|---|
| Encoder press | Boolean sensor that toggles a bound device | Fabric sensor channel `dial_press` |
| Encoder rotation | Step count used as a selector in a bind | Fabric number channel `dial_position` |
| OLED | Local info first: link state, Kernel IP, sensor values | Firmware only, no contract change |
| OLED from the Kernel | Show device and notification text | **New** station output capability |
| Camera | Snapshot on request | Station announces a snapshot URL in its facts. Kernel fetches it on demand |
| Camera motion | On-device frame difference publishes a Boolean | Fabric sensor channel `camera_motion` |

**Constraints**

- Hardware outputs accept only On and Off. Text for the OLED needs a new, acknowledged output type. That changes a shared frame, so review Android, the Web UI and firmware before adding it.
- JPEG frames do not belong on the newline-delimited JSON link. Serve them over HTTP on the access point and keep the TCP protocol unchanged.
- Camera boards expose few free GPIOs. The encoder needs three and the OLED two. Check the exact board's pinout, and consider an ESP32-S3 camera board if it is too tight.
- A camera plus Wi-Fi needs a solid 5 V supply.
- Privacy: capture only on request, store nothing by default, and light an LED while capturing.

| Step | Scope | Gate to continue |
|---|---|---|
| 1 | Encoder and OLED with local-only display. Reuse the station protocol and channels. | Press or turn drives a real device. |
| 2 | Snapshot URL and an on-demand view in the dashboard. | Snapshots answer a recurring question. |
| 3 | Kernel-driven OLED text through an acknowledged output type. | Step 1 is used regularly. |
| 4 | On-device motion as a sensor. | The PIR is not enough for a specific case. |

### 3. Station LED and voice

| Idea | Smallest experiment | Gate |
|---|---|---|
| Station LED | Define an acknowledged station output first, then add LED control. | The output model is settled (shared with idea 2). |
| Station voice | Prove one useful push-to-talk action. | Push-to-talk is worth having. Overlaps with idea 1. |

## Software ideas

| Area | Idea | Smallest experiment | Gate |
|---|---|---|---|
| Desktop | Hotkeys and richer controls | Bind an existing CLI action to a local hotkey. Add volume, brightness or window actions for a recurring use. | A specific workflow needs it. |
| Desktop | Richer activity context | Try game or artist totals at the chosen detail level. Collect Discord voice duration, opt-in. | A concrete question needs it. |
| Attention | Proactive messaging and rhythm | Keep Off, timed Quiet, sleep suppression and the separate morning-greeting opt-in. Test message spacing and novelty. | The owner wants more unsolicited updates. |
| Environment | Ventilation | Compare equivalent CO₂ trends with annotated window openings. | The [eCO₂ label](roadmap.md#follow-up) is done. |
| Environment | Weather and sleep prediction | Prototype for one validated question. | A question that history can answer. |
| Platform | Mobile push provider | Only if [Android delivery measurements](roadmap.md#next) show a gap on the private stream. | Measured misses. |
| Platform | Provisioned device identity | Per-device credentials for stations and the desktop agent. | Access grows beyond the private network. |
