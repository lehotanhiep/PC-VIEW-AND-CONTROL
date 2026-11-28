# VIEW & CONTROL

Live Windows hardware monitor, custom fan curve controller, and floating desktop HUD powered by **LibreHardwareMonitor**, **PawnIO**, and **WebView2** (.NET 8 Windows).

## Features

- **Real-Time Telemetry & Floating HUD:** Monitors CPU, GPU, RAM, Network, and Storage metrics with live sparklines and an expandable hover detail drawer.
- **Custom Fan Curves:** Create and edit temperature-to-PWM curves with real-time hardware feedback.
- **Administrator Auto-Start (Default OFF):** Opt-in startup toggle that registers a `HighestAvailable` Scheduled Task and creates a single `VIEW & CONTROL.lnk` shortcut in the Windows Startup folder when enabled.
- **EN / VI Language Switcher:** Defaults to English (`en`) with one-click switching to Vietnamese (`vi`).

## Requirements

- Windows 10 / 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (to build from source)
- Microsoft Edge WebView2 Runtime
- [PawnIO](https://pawnio.eu/) driver (can also be installed from the top bar badge)
- Administrator privileges for hardware sensor and fan control access

## Build

Run `build_exe.bat` to publish `dist\VIEW & CONTROL.exe`.
