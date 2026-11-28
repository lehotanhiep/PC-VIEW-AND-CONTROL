# VIEW & CONTROL

<img width="1291" height="140" alt="image" src="https://github.com/user-attachments/assets/28c27a09-4a52-4940-8a24-7527d8a68e68" />
<img width="1887" height="708" alt="image" src="https://github.com/user-attachments/assets/f757597d-6749-4b47-8ddd-b07f3ab0ae79" />
<img width="1560" height="462" alt="image" src="https://github.com/user-attachments/assets/f447a0f2-b599-44f6-81f4-115b6084cecc" />
<img width="1339" height="369" alt="image" src="https://github.com/user-attachments/assets/391de001-4a7d-4377-a910-8917959e36db" />
<img width="1419" height="862" alt="image" src="https://github.com/user-attachments/assets/882ed8dd-ddcc-4533-84d6-e8d1abb3e338" />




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
