<div align="center">

<img src="AirMouseApp/Assets/logo.png" alt="AirMouse Studio Logo" width="104" height="104" />

# ESP32 Air Mouse & Studio

**Wireless 6-Button BLE Air Mouse, Macro Pad & Dark-Themed `.NET 10` Companion Studio**

[![Release](https://img.shields.io/github/v/release/0-Name-Alex/ESP32-AirMouse?style=for-the-badge&color=38BDF8&labelColor=131823)](https://github.com/0-Name-Alex/ESP32-AirMouse/releases)
[![Firmware](https://img.shields.io/badge/Firmware-v2.7-4F8CFF?style=for-the-badge&labelColor=131823)](ESP32_AirMouse/ESP32_AirMouse.ino)
[![Platform](https://img.shields.io/badge/MCU-ESP32%20%2B%20MPU--6050-2ECC71?style=for-the-badge&labelColor=131823)](#hardware-pinout)
[![Studio](https://img.shields.io/badge/App-.NET%2010%20WPF-C084FC?style=for-the-badge&labelColor=131823)](AirMouseApp/AirMouseApp.csproj)

[Download Latest (`v2.7.0`)](https://github.com/0-Name-Alex/ESP32-AirMouse/releases/tag/v2.7.0) •
[Features](#what-it-does) •
[Hardware Pinout](#hardware-pinout) •
[Quick Start](#quick-start) •
[Architecture](#architecture)

</div>

---

## What It Does

Built for real-world **glued handheld enclosures** — where the MPU-6050 may be mounted at an arbitrary 3D angle and there is no physical power switch on the battery.

<table>
  <tr>
    <td width="50%" valign="top">
      <h3>Pointer & 3D Calibration</h3>
      <ul>
        <li><b>2-Step Calibration in Flash:</b> Capture any resting grip as <code>0° Pitch / 0° Roll</code> (<code>Zero Grip</code>), then pitch up once to lock your exact forward axis (<code>Align Tilt Up</code>).</li>
        <li><b>Room-Gravity Yaw:</b> Fused gyro + accelerometer gravity vector keeps horizontal cursor speed at <b>100%</b> even when pointing steep upward.</li>
        <li><b>Live 3D Preview:</b> Real-time 30 Hz pitch/roll/yaw drone visualizer in <b>AirMouse Studio</b>.</li>
        <li><b>Smart Click Assist:</b> Instant-press debounce, <code>40 ms</code> thumb-jolt backtrack + click freeze, 1-press <b>Double-Click</b>, and hands-free <b>Dwell Auto-Click</b> (<code>0.6 s</code>–<code>1.5 s</code>).</li>
      </ul>
    </td>
    <td width="50%" valign="top">
      <h3>Macro Pad, Power & OTA</h3>
      <ul>
        <li><b>Dual-Layer Controls:</b> Switch between <b>Air Mouse Keys</b> and a dedicated <b>6-Key Macro Pad</b> anytime via <kbd>B5</kbd>+<kbd>B6</kbd> (<code>1 s</code> hold) or in-app toggle.</li>
        <li><b>Live Button Highlighting:</b> Pressing any switch illuminates <kbd>B1</kbd>–<kbd>B6</kbd> live in the studio UI.</li>
        <li><b>Deep Sleep (No Off Switch):</b> Configurable auto-sleep (<code>3 min</code> default) or <kbd>B3</kbd>+<kbd>B4</kbd> (<code>1.5 s</code>) sleeps both ESP32 & MPU-6050; press <kbd>B4</kbd> to wake.</li>
        <li><b>Wireless BLE OTA:</b> Flash compiled <code>.bin</code> firmware directly over Bluetooth inside <b>AirMouse Studio</b>.</li>
      </ul>
    </td>
  </tr>
</table>

---

## Architecture

```mermaid
flowchart LR
    MPU["MPU-6050 IMU<br/>(I2C GPIO 21/22)"] --> ESP["ESP32-WROOM-32<br/>Gravity Yaw • Click-Guard Backtrack<br/>Dual Layers • NVS • Sleep"]
    BTNS["6 Tactile Switches<br/>(B1..B6 Active-LOW)"] --> ESP
    ESP -->|"BLE Composite HID (0x1812)"| HID["Windows Mouse / Keyboard / Media"]
    ESP <-->|"Vendor HID (0xFF00)<br/>30Hz Telemetry • NVS • BLE OTA"| APP["AirMouse Studio<br/>(.NET 10 Dark WPF)"]
```

---

## Hardware Pinout

### MPU-6050 (GY-521) Wiring

| MPU-6050 | ESP32 Pin | Function |
| :---: | :---: | :--- |
| `VCC` | `3V3` | 3.3 V regulated power |
| `GND` | `GND` | Common ground |
| `SCL` | `GPIO 22` | I2C clock (`100 kHz`) |
| `SDA` | `GPIO 21` | I2C data (`0x68` / `0x69`) |
| `AD0` | `GND` | Sets I2C address `0x68` |
| `INT` | — | Not required (`I2C` polling + `GPIO 25` wake) |

### 6-Button Matrix & Default Layers

All switches use internal `INPUT_PULLUP` and connect to `GND` when pressed.

| Button | GPIO | Air Mouse Layer | Macro Pad Layer | Hold Combo / Power |
| :---: | :---: | :--- | :--- | :--- |
| <kbd>B1</kbd> Top | `GPIO 13` | Left Click | <kbd>Ctrl</kbd>+<kbd>C</kbd> Copy | — |
| <kbd>B2</kbd> | `GPIO 19` | Right Click | <kbd>Ctrl</kbd>+<kbd>V</kbd> Paste | — |
| <kbd>B3</kbd> | `GPIO 27` | Clutch / Pause Cursor | <kbd>Ctrl</kbd>+<kbd>Z</kbd> Undo | <kbd>B3</kbd>+<kbd>B4</kbd> (`1.5 s`) → Deep Sleep |
| <kbd>B4</kbd> | `GPIO 25` | Cycle DPI (`Normal / Fine / Fast`) | <kbd>Ctrl</kbd>+<kbd>S</kbd> Save | **Wake from Deep Sleep** (`ext0` LOW) |
| <kbd>B5</kbd> | `GPIO 23` | Mouse Back | Play / Pause | <kbd>B5</kbd>+<kbd>B6</kbd> (`1.0 s`) → Toggle Layer |
| <kbd>B6</kbd> Bottom | `GPIO 18` | Mouse Forward | <kbd>Win</kbd>+<kbd>Shift</kbd>+<kbd>S</kbd> Screenshot | <kbd>B5</kbd>+<kbd>B6</kbd> (`1.0 s`) → Toggle Layer |

> [!TIP]
> **Hard to click small targets while aiming in mid-air?** Both **Click Anti-Shake (`40 ms` pre-click jolt backtrack + freeze)** and 1-click **Dwell Auto-Click (`0.8 s` hold-to-click)** are built in and toggleable from **AirMouse Studio**.

---

## Quick Start

1. **Download from [Releases (`v2.7.0`)](https://github.com/0-Name-Alex/ESP32-AirMouse/releases/tag/v2.7.0)**
   - Extract `AirMouseStudio-v2.7.0-win-x64.zip` and run `AirMouseStudio.exe` *(self-contained — no separate `.NET` install needed)*.
   - Flash [ESP32_AirMouse.ino](ESP32_AirMouse/ESP32_AirMouse.ino) over USB once (or use `ESP32_AirMouse_v2.7.0.bin` wirelessly over **BLE OTA** if updating from `v2.2+`).
2. **Connect Automatically**
   - Launch **AirMouse Studio** — it automatically scans and pairs with **`ESP32 Air Mouse`**.
3. **2-Step Grip Calibration**
   - Hold the mouse naturally pointing at your screen and click **`1. Zero Grip (0°)`**.
   - Click **`2. Align Tilt Up`**, then smoothly pitch the nose up once within `3 s` — pitch, roll, up/down, and left/right now track your grip cleanly across sleeps and reboots.

> [!IMPORTANT]
> The breakout board power LEDs remain wired to `3.3 V` even during ESP32 deep sleep. If the mouse disconnects after the `3 min` idle timer, press <kbd>B4</kbd> (`GPIO 25`) to wake it before clicking **Connect**.

---

<details>
<summary><b>Protocol Details: Composite BLE HID Report Map (IDs 1–6)</b></summary>

<br />

| Report ID | Type | Size | Usage |
| :---: | :--- | :---: | :--- |
| `1` | Input (Mouse) | `4 B` | 5 Mouse buttons + relative `X`, `Y`, `Wheel` |
| `2` | Input (Keyboard) | `8 B` | Macros & shortcuts (`Ctrl`, `Alt`, `Shift`, `Win` combos) |
| `3` | Input (Consumer) | `1 B` | Media keys (`Vol+`, `Vol-`, `Mute`, `Play/Pause`, `Next/Prev`) |
| `4` | Input (Vendor `0xFF00`) | `10 B` | 30 Hz Pitch/Roll/Yaw, physical `B1..B6` press mask, Macro layer sync, Cal & OTA status |
| `5` | Feature (Vendor `0xFF00`) | `20 B` | Packed NVS configuration struct (`Sens`, `Deadzone`, `Flags`, `Buttons`, `Twist`, `Sleep`, `Dwell`) |
| `6` | Output (Vendor `0xFF00`) | `64 B` | BLE OTA chunks & commands (`0x10` Bias, `0x11` Grip-Zero, `0x12` Sleep, `0x13–0x17` Mode/Macro/Axis/Dwell) |

</details>

<details>
<summary><b>Build from Source & Repository Layout</b></summary>

<br />

```powershell
# 1. Compile ESP32 firmware (outputs .\build\ESP32_AirMouse.ino.bin for BLE OTA)
arduino-cli compile --fqbn esp32:esp32:esp32 --build-path .\build .\ESP32_AirMouse\ESP32_AirMouse.ino

# 2. Build & run Windows companion app (.NET 10 SDK)
dotnet build .\AirMouseApp\AirMouseApp.csproj -c Release
.\run_app.cmd
```

```text
ESP32-AirMouse/
├── ESP32_AirMouse/
│   └── ESP32_AirMouse.ino          # ESP32 BLE HID + 3D IMU + Click Assist + BLE OTA firmware (v2.7)
├── AirMouseApp/                    # .NET 10 WPF Companion App (AirMouseStudio)
│   ├── Assets/                     # Custom dark icon (app.ico & logo.png)
│   ├── Controls/Mouse3DView.*      # Live 3D IMU orientation visualizer
│   ├── Models/AirMouseConfig.cs    # 20-byte packed NVS config & button/macro actions
│   ├── Services/                   # WinRT BLE pairing + Win32 Vendor HID (0xFF00) transport
│   └── MainWindow.*                # Dark studio UI, Macro Pad, live highlights & BLE OTA
├── run_app.cmd                     # Release launcher script
├── AGENTS.md                       # Quick pinout & build summary
└── README.md
```

</details>
