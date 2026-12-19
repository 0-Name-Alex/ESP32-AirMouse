# ESP32 Air Mouse & Studio

Wireless **ESP32-WROOM-32 + MPU-6050** Composite BLE HID **Air Mouse & 6-Key Macro Pad** with a native dark-themed **Windows 10/11 (.NET 10 WPF)** companion app (**AirMouse Studio**).

Built for glued/handheld enclosures where the IMU can sit at any arbitrary 3D angle and no physical power switch is wired.

> **Latest Release (`v2.7.0`):** Download the standalone Windows app (`AirMouseStudio-v2.7.0-win-x64.zip`) and prebuilt firmware (`ESP32_AirMouse_v2.7.0.bin`) from [**GitHub Releases**](https://github.com/0-Name-Alex/ESP32-AirMouse/releases).

---

## Features

- **Composite BLE HID (`0x1812`)** — Mouse (5 buttons + wheel), Standard Keyboard (macros/shortcuts), Consumer Media Control, and a `0xFF00` Vendor HID channel (Windows-compatible without blocked GATT characteristics).
- **2-Step 3D Orientation Calibration** — Saved to ESP32 NVS flash:
  1. **Zero Grip (`0°`)** — Hold comfortably and capture any arbitrary mounting angle as `Pitch = 0°, Roll = 0°`.
  2. **Align Tilt Up** — Smoothly pitch the nose up once (`< 3 s`) to auto-align Up/Down and Left/Right to your wrist (`mountFwd`), plus optional `15°` **Mount Twist** fine-tuning.
- **Room-Gravity Horizontal Tracking** — Fused gyro + accelerometer gravity vector keeps horizontal cursor speed at 100% even when pointing steep upward.
- **Dual Layer: Air Mouse + 6-Key Macro Pad** — Switch anytime via **`B5 + B6` (`1.0 s` hold)**, a single-button toggle, or inside **AirMouse Studio** (with automatic cursor pause in Macro mode).
- **Live Button Highlighting** — Pressing any switch (`B1`–`B6`) lights up its indicator chip and mapping card in real time at 30 Hz.
- **Smart Click Assist** — Asymmetric instant-press debounce, `40 ms` pre-click thumb-jolt backtrack + click freeze, 1-press **Double-Click**, low-speed tremor damping, and optional hands-free **Dwell Auto-Click** (`0.6 s`–`1.5 s`).
- **Deep Sleep Power Management** — Auto-sleep timeout (`3 min` default) or **`B3 + B4` (`1.5 s` hold)** puts both the MPU-6050 (`0x6B = 0x40`) and ESP32 into hardware sleep; press **`B4` (`GPIO 25`)** to wake.
- **Wireless BLE OTA Updates** — Flash compiled `.bin` firmware directly over Bluetooth from **AirMouse Studio** (`Update.h` + Vendor Report `6`).

---

## Hardware Pinout

### MPU-6050 (GY-521) → ESP32
| MPU-6050 Pin | ESP32 Pin | Notes |
| --- | --- | --- |
| `VCC` | `3V3` | Regulated 3.3 V |
| `GND` | `GND` | Common ground |
| `SCL` | `GPIO 22` | I2C Clock (`100 kHz`) |
| `SDA` | `GPIO 21` | I2C Data (`0x68` / `0x69`) |
| `AD0` | `GND` | Selects I2C address `0x68` |
| `INT` | *Not connected* | Sleep/wake works over I2C + `GPIO 25` |

### Tactile Switches (`INPUT_PULLUP`, active-LOW to `GND`)
| Button | ESP32 GPIO | Air Mouse Default | Macro Pad Default | Special Shortcut |
| --- | --- | --- | --- | --- |
| `B1` (Top) | `GPIO 13` | Left Click | Copy (`Ctrl + C`) | — |
| `B2` | `GPIO 19` | Right Click | Paste (`Ctrl + V`) | — |
| `B3` | `GPIO 27` | Clutch / Pause | Undo (`Ctrl + Z`) | Hold `B3 + B4` (`1.5 s`) → Deep Sleep |
| `B4` | `GPIO 25` | Cycle DPI | Save (`Ctrl + S`) | **Wake from Deep Sleep** (`ext0` LOW) |
| `B5` | `GPIO 23` | Mouse Back | Play / Pause | Hold `B5 + B6` (`1.0 s`) → Toggle Mode |
| `B6` (Bottom) | `GPIO 18` | Mouse Forward | Screenshot (`Win + Shift + S`) | Hold `B5 + B6` (`1.0 s`) → Toggle Mode |

---

## Quick Start

1. **Flash ESP32 Firmware (USB once, then wireless BLE OTA for future updates):**
   - Flash [ESP32_AirMouse.ino](ESP32_AirMouse/ESP32_AirMouse.ino) (`v2.7`) via Arduino IDE / `arduino-cli`, or upload `ESP32_AirMouse_v2.7.0.bin` over BLE OTA from an existing `v2.2+` build.
2. **Launch AirMouse Studio:**
   - Download and unzip `AirMouseStudio-v2.7.0-win-x64.zip` from [**Releases**](https://github.com/0-Name-Alex/ESP32-AirMouse/releases) and run `AirMouseStudio.exe` (or run [run_app.cmd](run_app.cmd) locally).
3. **Connect & Calibrate:**
   - The app scans and pairs automatically with **`ESP32 Air Mouse`**.
   - Hold the mouse naturally at your comfortable angle and click **`1. Zero Grip (0°)`**.
   - Click **`2. Align Tilt Up`**, then smoothly tilt the nose up once within `3 s`.

---

## Build from Source

### ESP32 Firmware
```powershell
arduino-cli compile --fqbn esp32:esp32:esp32 --build-path .\build .\ESP32_AirMouse\ESP32_AirMouse.ino
```
Output binary for BLE OTA: `.\build\ESP32_AirMouse.ino.bin`.

### Windows App (`AirMouseStudio` — .NET 10 SDK)
```powershell
dotnet build .\AirMouseApp\AirMouseApp.csproj -c Release
.\run_app.cmd
```

---

## Repository Structure

```text
ESP32-AirMouse/
├── ESP32_AirMouse/
│   └── ESP32_AirMouse.ino          # ESP32 BLE HID + IMU + Click Assist + BLE OTA firmware (v2.7)
├── AirMouseApp/                    # .NET 10 WPF Companion App (AirMouseStudio)
│   ├── Assets/app.ico              # Multi-resolution dark app icon
│   ├── Controls/Mouse3DView.*      # Live 3D IMU orientation visualizer
│   ├── Models/AirMouseConfig.cs    # 20-byte packed NVS config & button/macro actions
│   ├── Services/                   # WinRT BLE pairing + Win32 Vendor HID (0xFF00) transport
│   └── MainWindow.*                # Main studio UI, Macro Pad, live button highlights & OTA
├── run_app.cmd                     # Build-output launcher for Windows
└── README.md
```
