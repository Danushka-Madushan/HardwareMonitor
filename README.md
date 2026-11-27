# HardwareMonitor

[![Build and Release](https://github.com/Danushka-Madushan/HardwareMonitor/actions/workflows/release.yml/badge.svg)](https://github.com/Danushka-Madushan/HardwareMonitor/actions/workflows/release.yml)

A lightweight, minimalistic floating Windows desktop widget for real-time **CPU**, **GPU**, and **RAM** monitoring. Built with **.NET 10** and **WPF** using native Windows APIs (`kernel32.dll`, `pdh.dll`, and `dxgi.dll`) with zero third-party NuGet dependencies.

## Features

- **Real-Time Telemetry (1s Interval)**:
  - **CPU Usage** — Overall processor utilization via Win32 `GetSystemTimes`.
  - **GPU Usage & Dedicated Memory** — Aggregated physical GPU engine utilization (`\GPU Engine(*)\Utilization Percentage`) and dedicated VRAM usage (`\GPU Adapter Memory(*)\Dedicated Usage`) via Windows PDH (`pdh.dll`), paired with total hardware VRAM via DXGI (`dxgi.dll`).
  - **RAM Usage** — Live memory percentage and `Used / Total` breakdown via `GlobalMemoryStatusEx`.
  - **Adaptive Unit Formatting** — Automatically displays values below `1 GB` in `MB` and `1 GB+` in `GB`.
- **Minimalistic Floating Widget UI**:
  - Borderless dark WPF card with custom title bar, click-and-drag repositioning, **Always-on-Top Pin** toggle, **Minimize**, and **Close** buttons.
  - `PerMonitorV2` DPI awareness for sharp text and vector icons across displays.
- **Standalone & Self-Contained Releases**:
  - Pre-built single-file Windows executables packaged per architecture (`x64`, `x86`, `ARM64`) via GitHub Actions — no separate .NET runtime installation required.

## Download

Download the latest archive for your Windows architecture from the [Releases](https://github.com/Danushka-Madushan/HardwareMonitor/releases) page:

| Architecture | Package |
| --- | --- |
| Windows 64-bit (`x64`) | [`HardwareMonitor-win-x64.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x64.zip) |
| Windows 32-bit (`x86`) | [`HardwareMonitor-win-x86.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x86.zip) |
| Windows ARM64 | [`HardwareMonitor-win-arm64.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-arm64.zip) |

Extract `HardwareMonitor.exe` from the zip archive and run it.

> **Note:** The application manifest (`app.manifest`) sets `requestedExecutionLevel` to `requireAdministrator`, so Windows will display a UAC elevation prompt when launching the executable.

## Building from Source

### Prerequisites

- Windows 10 or Windows 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Build & Run

```powershell
git clone https://github.com/Danushka-Madushan/HardwareMonitor.git
cd HardwareMonitor

dotnet build -c Release
dotnet run -c Release
```

### Publish a Self-Contained Single Executable

```powershell
dotnet publish HardwareMonitor.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none `
  -p:DebugSymbols=false `
  -o publish/win-x64
```

Replace `win-x64` with `win-x86` or `win-arm64` to target other Windows architectures.

## Architecture & Native APIs

| Component | Responsibility | Native / .NET Mechanism |
| --- | --- | --- |
| `CpuMonitor` | CPU utilization percentage | `kernel32.dll` (`GetSystemTimes`) |
| `GpuMonitor` | GPU engine usage & dedicated VRAM used/total | `pdh.dll` (`PdhOpenQueryW`, `PdhAddEnglishCounterW`, `PdhCollectQueryData`, `PdhGetFormattedCounterArrayW`) + `dxgi.dll` (`CreateDXGIFactory1`, `EnumAdapters1`, `GetDesc1`) |
| `RamMonitor` | Physical RAM used & total | `kernel32.dll` (`GlobalMemoryStatusEx`) |
| `MainViewModel` | Background 1s sampling & UI binding | `PeriodicTimer` + WPF `Dispatcher` + `INotifyPropertyChanged` |

## Project Structure

```text
HardwareMonitor/
├── .github/workflows/
│   └── release.yml          # GitHub Actions multi-arch build & release workflow
├── Services/
│   └── SystemMonitors.cs    # CpuMonitor, GpuMonitor, and RamMonitor
├── ViewModels/
│   └── MainViewModel.cs     # Polling loop, formatting, and bindable properties
├── App.xaml                 # Theme brushes, button styles, and ProgressBar template
├── App.xaml.cs
├── MainWindow.xaml          # Floating widget layout & vector icons
├── MainWindow.xaml.cs       # Drag, pin, minimize, and close handlers
├── HardwareMonitor.csproj   # .NET 10 WPF project configuration
├── app.manifest             # requireAdministrator & PerMonitorV2 DPI awareness
└── icon.ico                 # Application & taskbar icon
```

## CI / Automated Releases

The workflow at [.github/workflows/release.yml](.github/workflows/release.yml) runs on `windows-latest` whenever a tag matching `v*` is pushed (or via manual `workflow_dispatch`). It builds self-contained single-file executables for `win-x86`, `win-x64`, and `win-arm64`, compresses each into a `.zip` archive, and attaches all three archives to the corresponding GitHub Release.
