# ESP32-AirMouse — Project Guide

## Overview
Composite BLE HID Air Mouse (`ESP32-WROOM-32` + `MPU-6050` + 6 buttons) with NVS Config, 3D Grip-Zero calibration, Deep Sleep (`B3`/`GPIO 25` wake), Vendor HID (`0xFF00`) BLE OTA, and `.NET 10` WPF companion app (`AirMouseApp`).

## Hardware Pinout
- **MPU-6050**: `VCC=3V3`, `GND=GND`, `SDA=GPIO 21`, `SCL=GPIO 22`, `AD0=GND`
- **Buttons (`INPUT_PULLUP`)**: `B1=18`, `B2=23`, `B3=25` *(RTC wake)*, `B4=27` *(B3+B4 1.5s = sleep)*, `B5=19`, `B6=13`

## Build & Run
- **Firmware**: `arduino-cli compile --fqbn esp32:esp32:esp32 D:\Projects\ESP32-AirMouse\ESP32_AirMouse --build-path D:\Projects\ESP32-AirMouse\build`
- **App**: `dotnet build D:\Projects\ESP32-AirMouse\AirMouseApp\AirMouseApp.csproj -c Release` (launch via `run_app.cmd`)
