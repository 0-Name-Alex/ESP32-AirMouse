# ESP32 + MPU-6050 BLE Air Mouse, Macro Pad & Studio App

Wireless **ESP32-WROOM-32 + MPU-6050** Composite BLE HID Air Mouse and **6-Key Macro Pad** with **2-step 3D Grip/Tilt calibration**, **3D room-gravity yaw projection**, **Click-Guard Jolt Backtrack & Dwell Auto-Click Assist**, **deep-sleep auto/manual power management**, wireless **BLE OTA updates**, and a dark-themed Windows 11 **.NET 10 WPF** companion app (`AirMouseStudio`).

---

## 1. Hardware Pin Connections

- **MPU-6050 (GY-521):** `VCC → 3V3`, `GND → GND`, `SCL → GPIO 22`, `SDA → GPIO 21`, `AD0 → GND` *(no `INT` pin required)*
- **6 Tactile Buttons (`INPUT_PULLUP`, active-LOW to `GND`):**
  - `B1` (`GPIO 13` — Top) — Left Click *(Macro default: Copy `Ctrl+C`)*
  - `B2` (`GPIO 19`) — Right Click *(Macro default: Paste `Ctrl+V`)*
  - `B3` (`GPIO 27`) — Clutch / Pause Cursor *(Macro default: Undo `Ctrl+Z`)*
  - `B4` (`GPIO 25`) — Cycle DPI *(also **Deep Sleep Wakeup**; hold `B3 + B4` for `1.5 s` to sleep; Macro default: Save `Ctrl+S`)*
  - `B5` (`GPIO 23`) — Mouse Back *(Macro default: Play/Pause)*
  - `B6` (`GPIO 18` — Bottom) — Mouse Forward *(hold `B5 + B6` for `1.0 s` to toggle Air Mouse ⇄ Macro Pad; Macro default: Screenshot `Win+Shift+S`)*

---

## 2. Firmware (`ESP32_AirMouse` v2.7)

- **Sketch:** [ESP32_AirMouse.ino](ESP32_AirMouse/ESP32_AirMouse.ino)
- **Composite BLE HID (`ESP32 Air Mouse`, `0x1812`):**
  - Report ID `1`: 5-button + Wheel Mouse
  - Report ID `2`: Standard Keyboard (shortcuts, slides, macros)
  - Report ID `3`: Consumer Media Control (Volume, Mute, Play/Pause, Next/Prev Track)
  - Report ID `4`: Vendor Input (`10B`, 30 Hz 3D Telemetry, live physical `B1..B6` mask, Macro layer sync, Axis Cal & OTA Status)
  - Report ID `5`: Vendor Feature (`20B`, NVS-backed Config)
  - Report ID `6`: Vendor Output (`64B`, BLE OTA, Grip-Zero, Tilt-Up Align, Mode/Macro/Dwell & Sleep Commands)
- **3D Calibration & Room-Gravity Tracking:**
  - `Zero Grip (0°)` saves `mountUp` in NVS; `Align Tilt Up` measures a single upward wrist stroke to save `mountFwd` in NVS.
  - Fused gyro + accelerometer gravity vector keeps horizontal cursor rotation at full speed even when pointing steep upward.
- **Click Assist:** Asymmetric instant-press debounce, `40 ms` pre-click thumb-jolt backtrack + click freeze, 1-press Double-Click action, and hands-free Dwell Auto-Click (`0.6 s`–`1.5 s`).
- **Sleep & Wake:** Auto-sleep (`3 min` default, `0` = Off) or hold `B3 + B4` (`1.5 s`) puts both MPU-6050 (`0x6B = 0x40`) and ESP32 into deep sleep; press `B4` (`GPIO 25`) to wake.

---

## 3. Windows Companion App (`AirMouseStudio`)

- **Project:** [AirMouseApp.csproj](AirMouseApp/AirMouseApp.csproj) (`.NET 10`, WPF, WinRT BLE + Win32 Vendor HID)
- **Launch:** Run [run_app.cmd](run_app.cmd)
- **Features:**
  - Auto-connect, Scan, Pair, Re-Pair, & Disconnect over BLE with dark title bar and custom app icon
  - Live **3D Gyro Pointer & Tilt Visualizer**, `1. Zero Grip (0°)`, `2. Align Tilt Up`, quick **Dwell Click** toggle, and **Sleep Now**
  - Dual layers (**Air Mouse Keys** + **Macro Pad Keys**) with live **B1–B6 button highlight** strip & row indicators
  - Sensitivity profiles, deadzone, mount twist, roll compensation, acceleration, click assist, and wireless **BLE OTA** flashing
