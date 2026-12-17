# ESP32 + MPU-6050 BLE Air Mouse & Studio App

Wireless **ESP32-WROOM-32 + MPU-6050** Composite BLE HID Air Mouse with **6 configurable switches**, arbitrary **3D Grip-Zero calibration**, **deep-sleep auto/manual power management**, wireless **BLE OTA updates**, and a native Windows 11 **.NET 10 WPF** companion app (`AirMouseStudio`).

---

## 1. Hardware Pin Connections

- **MPU-6050 (GY-521):** `VCC → 3V3`, `GND → GND`, `SCL → GPIO 22`, `SDA → GPIO 21`, `AD0 → GND`
- **6 Tactile Buttons (`INPUT_PULLUP`, active-LOW to `GND`):**
  - `B1` (`GPIO 18`) — Left Click *(default)*
  - `B2` (`GPIO 23`) — Right Click *(default)*
  - `B3` (`GPIO 25`) — Clutch / Pause Cursor *(default; also wakes from Deep Sleep)*
  - `B4` (`GPIO 27`) — Cycle DPI *(default; hold `B3 + B4` for 1.5 s to sleep immediately)*
  - `B5` (`GPIO 19`) — Mouse Back *(default)*
  - `B6` (`GPIO 13`) — Mouse Forward *(default)*

---

## 2. Firmware (`ESP32_AirMouse` v2.3)

- **Sketch:** [ESP32_AirMouse.ino](ESP32_AirMouse/ESP32_AirMouse.ino)
- **Composite BLE HID (`ESP32 Air Mouse`, `0x1812`):**
  - Report ID `1`: 5-button + Wheel Mouse
  - Report ID `2`: Standard Keyboard (slides & shortcuts)
  - Report ID `3`: Consumer Media Control (Volume, Mute, Play/Pause, Next/Prev Track)
  - Report ID `4`: Vendor Input (`10B`, 30 Hz 3D Telemetry & OTA Status)
  - Report ID `5`: Vendor Feature (`20B`, NVS-backed Config)
  - Report ID `6`: Vendor Output (`64B`, BLE OTA & Grip-Zero / Sleep Commands)
- **Sleep & Wake (No Power Switch Needed):**
  - **Auto-Sleep:** Configurable inactivity timeout (`3 min` default, `0` = Off) puts MPU-6050 and ESP32 into deep sleep.
  - **Manual Sleep:** Hold **`B3 + B4`** for `1.5 s`, click **Sleep Now** in `AirMouseStudio`, or assign any button to Sleep.
  - **Wake:** Press **`B3` (`GPIO 25`)**.

---

## 3. Windows Companion App (`AirMouseStudio`)

- **Project:** [AirMouseApp.csproj](AirMouseApp/AirMouseApp.csproj) (`.NET 10`, WPF, WinRT BLE + Win32 Vendor HID)
- **Launch:** Run [run_app.cmd](run_app.cmd)
- **Features:**
  - Scan, Pair, Re-Pair, Connect & Disconnect over BLE
  - Live **3D Gyro Pointer & Tilt Visualizer** + 1-click **Set Current Grip = Zero (0°)** & **Mount Twist** angle
  - Remap all **6 buttons** and adjust sensitivity, deadzone, roll compensation, acceleration, and auto-sleep timeout
  - Wireless **BLE OTA** firmware flashing
