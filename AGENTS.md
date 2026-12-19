# ESP32-AirMouse — Project Guide

## Overview
Composite BLE HID Air Mouse & 6-Key Macro Pad (`ESP32-WROOM-32` + `MPU-6050` + 6 buttons) with NVS Config, 2-step 3D Grip-Zero + Tilt-Up calibration, Gravity-Yaw projection, Click-Guard Backtrack & Dwell Auto-Click Assist, Deep Sleep (`B4`/`GPIO 25` wake), Vendor HID (`0xFF00`) BLE OTA, and `.NET 10` WPF companion app (`AirMouseApp`).

## Hardware Pinout
- **MPU-6050**: `VCC=3V3`, `GND=GND`, `SDA=GPIO 21`, `SCL=GPIO 22`, `AD0=GND` *(no `INT` required)*
- **Buttons (`INPUT_PULLUP`)**: `B1=13`, `B2=19`, `B3=27`, `B4=25` *(RTC wake; B3+B4 1.5s = sleep)*, `B5=23`, `B6=18` *(B5+B6 1.0s = Air Mouse <-> Macro Pad)*

## Build & Run
- **Firmware**: `arduino-cli compile --fqbn esp32:esp32:esp32 D:\Projects\ESP32-AirMouse\ESP32_AirMouse --build-path D:\Projects\ESP32-AirMouse\build`
- **App**: `dotnet build D:\Projects\ESP32-AirMouse\AirMouseApp\AirMouseApp.csproj -c Release` (launch via `run_app.cmd`)
