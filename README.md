# MuteMaster

> A lightweight Windows utility for instant, system-wide microphone and speaker mute control with a customizable overlay, real-time mic level visualization, and fully configurable hotkeys.

![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-blue)
![.NET](https://img.shields.io/badge/.NET-9.0-512BD4)
![License](https://img.shields.io/badge/license-MIT-green)
![Version](https://img.shields.io/github/v/release/mmatul06/MuteMaster)
![Downloads](https://img.shields.io/github/downloads/mmatul06/MuteMaster/total)

---

## Screenshots

![Overlay](Screenshots/overlay.png)

Six overlay icon styles, each shown live and muted. The level ring carries the
mic level in its own thickness; every other style keeps the level bars.

![Overlay icon styles](Screenshots/overlay-styles.png)

![Settings](Screenshots/settings.png)

![About](Screenshots/about.png)

---

## Overview

MuteMaster gives you instant, OS-level control over your microphone and speakers from anywhere on your system, no matter which app is in focus. A minimal always-on-top overlay shows your current mute status at a glance, with real-time mic level bars and fully customizable hotkeys supporting single keys, modifier combos and mouse side buttons.

Built with .NET 9 and WPF for native Windows performance, MuteMaster runs quietly in your system tray and uses minimal CPU and memory at idle.

---

## Download

**[⬇ Download MuteMaster v1.1.0](https://github.com/mmatul06/MuteMaster/releases/latest)**

Run `MuteMaster-1.1.0-Setup.exe`. It installs for the current user only, so
Windows will not ask for administrator rights.

---

## Features

- **System-wide mute** for microphone and speakers through Windows Core Audio,
  whatever app has focus
- **Hotkeys that need not steal your keys**: single keys, modifier combos, or
  mouse buttons 4, 5 and middle click
- **Push to talk** and **push to mute**, the cough button for when you need it
- **An overlay you can read at a glance**, in six icon styles, with a live mic
  level and a position you can drag
- **Optional red screen border** while muted, on every monitor, and hidden from
  screen shares and recordings
- **See which apps are holding your mic open**, without opening anything
- **Switch the default microphone or speakers** straight from the tray

<details>
<summary><b>Full feature list</b></summary>

### Audio Control
- Global microphone mute/unmute: Affects all apps system-wide via Windows Core Audio (WASAPI)
- Global speaker/output device mute/unmute
- Mute state stays in sync when the mic is muted from Windows or another app
- Choose specific input and output devices independently, or use Windows Default
- Switch the Windows default microphone or speakers straight from the tray menu
- Push to talk mode: Hold a key to unmute, release to remute
- Push to mute (cough button): Hold a key to mute, release to restore
- Separate custom sounds for mute and unmute, with built-in default beep

### Overlay
- Minimal, always-on-top semi-transparent overlay showing mic mute status
- Real-time microphone level bars with live pulsing visualization (toggleable)
- Six overlay icon styles to choose from, including a ring that pulses with your voice
- Push to talk indicator badge on overlay
- Fully adjustable size and transparency
- Drag the overlay anywhere on screen, or snap to a corner (TL, TR, BL, BR) with X/Y offset fine-tuning
- Click-through mode: Overlay never intercepts mouse clicks
- Auto-hide mode: Fades when mic is active, briefly appears on toggle
- Optional red screen border while muted, on every monitor, hidden from screen shares and recordings
- Optional row showing which apps are currently using your microphone, with names on hover
- Multi-monitor support. Overlay follows cursor to active monitor

### Hotkeys
- Fully customizable hotkeys for mic mute, speaker mute, overlay toggle, push to talk, and push to mute
- Supports single keys (e.g. `F8`), modifier combos (e.g. `Ctrl+Shift+M`), and mouse buttons (middle, side buttons 4 and 5)
- The mic mute hotkey can optionally pass through to other applications, so binding a key there need not stop it working elsewhere
- All other hotkeys are exclusive, so a held push-to-talk or cough key never types into whatever has focus
- Clear button to remove any hotkey instantly
- All hotkeys work globally regardless of which application is in focus

### Settings
- Clean single-page settings window, light and dark theme
- Refresh button to detect newly connected audio devices
- Import and export full settings as a JSON config file
- Minimize to system tray on close
- Autostart with Windows
- High process priority mode
- Double-click tray icon to open settings

</details>

---

## Default Hotkeys

| Action | Default |
|---|---|
| Mute / unmute microphone | `Ctrl+Shift+M` |
| Mute / unmute speakers | `Ctrl+Shift+S` |
| Toggle overlay visibility | `Ctrl+Shift+O` |
| Push to talk | Unset |
| Push to mute | Unset |

All hotkeys are fully remappable in Settings.

---

## Installation

1. Go to [Releases](https://github.com/mmatul06/MuteMaster/releases)
2. Download `MuteMaster-1.1.0-Setup.exe`
3. Run it. Windows SmartScreen may warn that the publisher is unrecognized,
   because the installer is not code signed. Choose **More info**, then
   **Run anyway**
4. MuteMaster appears in your system tray. Right-click for options, or
   double-click to open Settings

The app installs to `%LocalAppData%\Programs\MuteMaster` and adds a Start
Menu entry. Settings are saved separately to
`%AppData%\MuteMaster\settings.json`.

### Updating

Run the new installer over the top. It closes MuteMaster if it is running,
replaces the old version in place, and keeps your settings.

### Uninstalling

Use **Apps & features**, or the Start Menu shortcut. The uninstaller asks
whether to delete your settings, so answer **No** if you plan to reinstall.

---

## Requirements

| Component | Requirement |
|---|---|
| Operating System | Windows 10 or Windows 11 (64-bit) |
| Architecture | x64 |
| Runtime | None. Self-contained |
| RAM | ~10 MB at idle |
| Disk Space | ~180 MB (includes bundled runtime) |

---

## Building from Source

### Prerequisites
- Visual Studio 2022 or later
- .NET 9 SDK

### Steps

```bash
git clone https://github.com/mmatul06/MuteMaster.git
cd MuteMaster
dotnet build
dotnet run --project MuteMaster
```

### Building the installer

Requires [Inno Setup 6](https://jrsoftware.org/isinfo.php)
(`winget install JRSoftware.InnoSetup`).

```powershell
.\Installeruild-release.ps1
```

This publishes a self-contained x64 build and compiles
`dist\MuteMaster-<version>-Setup.exe`. The version comes from
`MuteMaster.csproj`, so that is the only place a release number is set.

### NuGet Dependencies

| Package | Purpose |
|---|---|
| NAudio | WASAPI audio control, mic level monitoring |
| Hardcodet.NotifyIcon.Wpf | System tray icon |

---

## Open Source Acknowledgements

| Library | License |
|---|---|
| [NAudio](https://github.com/naudio/NAudio) | MIT License |
| [Hardcodet.NotifyIcon.Wpf](https://github.com/hardcodet/wpf-notifyicon) | CPOL License |

---

## License

This project is licensed under the [MIT License](LICENSE).

© 2026 Muhtasim Mahbub. All rights reserved.

---

## Author

**Muhtasim Mahbub**  
3M Design Solutions  
🌐 [3mdesignsolutions.com](https://3mdesignsolutions.com)  
📧 [3mdsolutions25@gmail.com](mailto:3mdsolutions25@gmail.com)

---

*If MuteMaster is useful to you, consider giving it a ⭐ on GitHub!*
