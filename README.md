# SensaDS5Direct

Dongle-free **USB Wired** and **PC Bluetooth** control suite for the **Cosmic Byte Sensa (`PS5_JG11`)** and DualSense controllers (`054C:0CE6` / `054C:0DF2`), built with **.NET 8 + Avalonia UI 11**.

> **Using a Raspberry Pi Pico 2 W wireless bridge?** See the dedicated Pico 2 W repository: **[Yamerooo-hd/SensaDS5Control](https://github.com/Yamerooo-hd/SensaDS5Control)** (for Pico firmware `SensaBridge.uf2`, Xbox 360 `1209:DB05` USB emulation, hardware `0x36` audio-haptics DSP, and standalone flash storage).

---

## Download & Installation

Grab the latest Windows build from **[GitHub Releases](https://github.com/Yamerooo-hd/SensaDS5Direct/releases/latest)**:

- **`SensaDS5Direct-Setup-win-x64.exe`** *(Recommended)* — Native Windows installer (`Program Files\SensaDS5Direct` with optional Start Menu and Desktop shortcuts).
- **`SensaDS5Direct-Portable-win-x64.zip`** — Standalone portable package (`SensaDS5Direct.exe`, `README.md`, `LICENSE`, `CREDITS.md`).
- **`SensaDS5Direct.exe`** — Single-file self-contained Windows x64 executable with built-in **Update from Latest Release** in **Profiles & System**.

Releases are published automatically from the `release` branch in incremental versions (`v1.0` → `v1.1` → … → `v1.9` → `v2.0`).

---

## Connection Modes

Select your preferred link anytime in the sidebar dropdown (or click **BT** to open Windows Bluetooth Settings):

| Mode | Behavior |
| :--- | :--- |
| **`Auto (USB / BT)`** | Prefers **USB Wired** when plugged in and automatically connects over **PC Bluetooth** (`BTHENUM` `054C:0CE6`) when wireless. |
| **`USB Wired Only`** | Connects directly over USB-C HID. |
| **`PC Bluetooth Only`** | Connects directly over Windows PC Bluetooth and automatically unlocks full `0x31` HID reports (gyro, accelerometer, touchpad, battery, triggers & RGB LED). |

---

## Control Center Workspace

| Tab | Features |
| :--- | :--- |
| **Overview** | Live SVG controller telemetry visualizer, link rate, battery status (`0x31`), quick Windows Bluetooth & Sound Settings shortcuts, and profile jumps. |
| **Touchpad & Gyro** | 1-finger touchpad mouse + 2-finger scroll + tap-to-click, IMU gyro mouse aiming (`Hold L2 to Aim`, `Hold L1 to Aim`, `Always Active`, Invert Y, Calibrate Zero). |
| **Profiles & System** | Save, load, and delete game-specific profiles (`Auto-Switch on Focus` by `.exe`), Minimize to System Tray (single-instance relaunch restores cleanly), Launch at Windows Startup, and **Update from Latest Release**. |
| **Controller Tester** | Real-time sticks, L2/R2 analog bars, raw button bytes, 2-finger 1920×1080 touchpad monitor, IMU gyro/accel readouts, and **16-Sector Stick Circularity Error Test**. |
| **Rumble & Audio** | Controller speaker volume (`0–100%`) & preamp gain (`1–7`), Windows Sound Settings shortcut, and classic left/right rumble & impulse trigger test pulses. |
| **Adaptive Triggers** | Independent L2 & R2 presets (**Follow Game (Auto)**, **Off**, **Continuous Resistance**, **Section / Gun Breakpoint**, **Weapon (Gun Snap)**, **Vibration (Rapid Fire)**, **Bow (Progressive Tension)**). |
| **Lighting, Theme & Mic** | 4 live desktop UI themes (**Midnight Cobalt**, **Xbox Emerald**, **Cosmic Crimson**, **DualSense Frost**), RGB Lightbar picker + presets, and bidirectional Windows Mic Mute sync + Mic LED (`Off / Solid / Pulse`). |

---

## Branches & Building

- **`main`** — Active development branch.
- **`release`** — Release branch; pushing triggers [`.github/workflows/build-suite.yml`](.github/workflows/build-suite.yml) to build `SensaDS5Direct.exe`, `SensaDS5Direct-Portable-win-x64.zip`, and `SensaDS5Direct-Setup-win-x64.exe` and publish the next incremental tag (`v1.0` → `v1.1` → …).

To build locally on Windows (requires **.NET 8 SDK**):
```powershell
dotnet build app/SensaDS5Control.sln -c Release
```
