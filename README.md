# SensaDS5Direct

Dongle-free **USB Wired** and **PC Bluetooth** DualSense + Virtual **Xbox 360** control suite for the **Cosmic Byte Sensa (`PS5_JG11`)** and Sony DualSense controllers (`054C:0CE6` / `054C:0DF2`), built with **.NET 8 + Avalonia UI 11**.

> **Using a Raspberry Pi Pico 2 W wireless bridge?** See the dedicated Pico 2 W repository: **[Yamerooo-hd/SensaDS5Control](https://github.com/Yamerooo-hd/SensaDS5Control)**.

---

## Download & Installation

Grab the latest Windows build from **[GitHub Releases](https://github.com/Yamerooo-hd/SensaDS5Direct/releases/latest)**:

- **`SensaDS5Direct-Setup-win-x64.exe`** *(Recommended)* — Native Windows installer (`Program Files\SensaDS5Direct` with optional Start Menu and Desktop shortcuts).
- **`SensaDS5Direct-Portable-win-x64.zip`** — Standalone portable package (`SensaDS5Direct.exe`, `README.md`, `LICENSE`, `CREDITS.md`).
- **`SensaDS5Direct.exe`** — Single-file self-contained Windows x64 executable with built-in **Update from Latest Release** in **Profiles & System**.

### Virtual Xbox 360 Drivers (Optional, for Xbox 360 / Auto-Switch Mode)
- **[ViGEmBus](https://github.com/nefarius/ViGEmBus/releases)** *(Required for Virtual Xbox 360 mode)* — Emulates a native Xbox 360 controller for XInput-only PC games with full bidirectional rumble and optional `0x26` Impulse Triggers.
- **[HidHide](https://github.com/nefarius/HidHide/releases)** *(Recommended alongside ViGEmBus)* — Prevents double inputs by hiding the raw physical DualSense HID from games when Virtual Xbox 360 mode is active.

---

## Smart Auto-Switch & Priority Toggle

- **Output Modes (`Auto (Per Game)`, `DualSense (Native)`, `Xbox 360 (ViGEm)`):**
  - In **`Auto (Per Game)`** mode, `SensaDS5Direct` checks the focused game using a **2-stage inspector**:
    1. **Anti-cheat safe on-disk scan:** Reads the game's PE Import Table & folder/plugin DLLs (`libScePad*.dll`, `SDL2.dll`, `SDL3.dll`, `xinput*.dll`, `GameInput*.dll`).
    2. **Live loaded module snapshot (`CreateToolhelp32Snapshot`):** Inspects runtime-loaded input DLLs at launch and dynamically loaded plugins.
  - **When a game supports both Xbox & DualSense (`BothSupported`):** Use the 1-click **Priority Toggle** (`Prefer DualSense` ⇄ `Prefer Xbox 360`) in the sidebar or Overview tab.
  - **Per-Game Profile Overrides:** Lock any specific `.exe` to `Force DualSense` or `Force Xbox 360` under **Profiles & System**.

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
| **Overview** | Live DualSense / Xbox 360 SVG visualizer, **Auto / DualSense / Xbox 360** switcher, **If Game Supports Both** priority toggle, live game DLL detection readout, driver status (`ViGEmBus` / `HidHide`), and quick jumps. |
| **Sticks & Motion** | Software **Virtual Xbox 360** inner radial deadzone (`0–25%`), outer deadzone (`0–15%`), anti-deadzone (`0–20%`), response curves (**Linear**, **Precision**, **Aggressive**), 1-finger touchpad mouse + tap-to-click, and IMU gyro mouse aiming. |
| **Profiles & System** | Save, load, and delete game-specific profiles (`Output Override`, stick tuning, impulse triggers, LED, mouse), Minimize to System Tray, Launch at Windows Startup, and **Update from Latest Release**. |
| **Controller Tester** | Real-time sticks, L2/R2 (or LT/RT) bars, raw button bytes, 2-finger 1920×1080 touchpad monitor, IMU gyro/accel readouts, and **16-Sector Stick Circularity Error Test**. |
| **Rumble & Audio** | Controller speaker volume (`0–100%`) & preamp gain (`1–7`), Windows Sound Settings shortcut, and classic left/right rumble & impulse trigger test pulses. |
| **Adaptive Triggers** | Independent L2 & R2 presets (**Follow Game (Auto)**, **Off**, **Continuous Resistance**, **Section / Gun Breakpoint**, **Weapon (Gun Snap)**, **Vibration (Rapid Fire)**, **Bow (Progressive Tension)**) + **Impulse Triggers** (`Off`, `Always`, `Only While Trigger Pulled`). |
| **Lighting, Theme & Mic** | 4 live desktop UI themes (**Midnight Cobalt**, **Xbox Emerald**, **Cosmic Crimson**, **DualSense Frost**), RGB Lightbar picker + presets, and bidirectional Windows Mic Mute sync + Mic LED (`Off / Solid / Pulse`). |

---

## Building Locally

Requires **.NET 8 SDK** on Windows:
```powershell
dotnet build app/SensaDS5Control.sln -c Release
```
