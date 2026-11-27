<div align="center">

<img src="docs/icon.svg" alt="HardwareMonitor icon" width="84" height="84" />

# HardwareMonitor

**A minimalistic, lightweight floating Windows desktop widget for real-time CPU, GPU, and RAM monitoring.**

[![Build and Release](https://github.com/Danushka-Madushan/HardwareMonitor/actions/workflows/release.yml/badge.svg)](https://github.com/Danushka-Madushan/HardwareMonitor/actions/workflows/release.yml)
[![Latest Release](https://img.shields.io/github/v/release/Danushka-Madushan/HardwareMonitor?display_name=tag)](https://github.com/Danushka-Madushan/HardwareMonitor/releases)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4)
![Framework](https://img.shields.io/badge/.NET-10%20WPF-512BD4)

<br />

<img src="docs/screenshot.png" alt="HardwareMonitor WPF widget screenshot" width="320" />

</div>

---

## Features

- **Real-Time Telemetry (1-Second Refresh)**
  - **CPU Usage** — System-wide processor utilization via Win32 `GetSystemTimes` (`kernel32.dll`).
  - **GPU Usage & Dedicated Memory** — Aggregated physical GPU engine utilization (`\GPU Engine(*)\Utilization Percentage`) and live dedicated VRAM usage (`\GPU Adapter Memory(*)\Dedicated Usage`) via Windows PDH (`pdh.dll`), paired with total hardware VRAM via DXGI (`dxgi.dll`).
  - **RAM Usage** — Physical memory percentage and `Used / Total` readout via `GlobalMemoryStatusEx` (`kernel32.dll`).
  - **Smart Unit Scaling** — Automatically formats values under `1 GB` in `MB` and `1 GB+` in `GB`.
- **Minimalistic Floating Widget UI**
  - Borderless dark WPF card with custom title bar, drag-to-move anywhere on screen, **Always-on-Top Pin** toggle, **Minimize**, and **Close** controls.
  - `PerMonitorV2` DPI awareness for sharp typography and vector icons across high-DPI displays.
- **Zero Third-Party Dependencies**
  - Built purely on **.NET 10 WPF** and native Windows APIs — no external NuGet packages required.

## Download

Pre-built archives for `x64`, `x86`, and `ARM64` are available on the [Releases](https://github.com/Danushka-Madushan/HardwareMonitor/releases) page in two editions:

- **Self-Contained (Single File)** — Standalone `HardwareMonitor.exe` with the .NET runtime bundled inside. Extract and run with no prerequisites.
- **Framework-Dependent (App Files Only)** — Lightweight archive containing only the application files (requires the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) installed on Windows).

| Architecture | Self-Contained (Single `.exe`) | Framework-Dependent (Without Runtime) |
| --- | --- | --- |
| Windows 64-bit (`x64`) | [`HardwareMonitor-win-x64-self-contained.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x64-self-contained.zip) | [`HardwareMonitor-win-x64-framework-dependent.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x64-framework-dependent.zip) |
| Windows 32-bit (`x86`) | [`HardwareMonitor-win-x86-self-contained.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x86-self-contained.zip) | [`HardwareMonitor-win-x86-framework-dependent.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x86-framework-dependent.zip) |
| Windows ARM64 | [`HardwareMonitor-win-arm64-self-contained.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-arm64-self-contained.zip) | [`HardwareMonitor-win-arm64-framework-dependent.zip`](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-arm64-framework-dependent.zip) |

> **Note:** [app.manifest](app.manifest) specifies `requestedExecutionLevel="requireAdministrator"`, so Windows will prompt for UAC elevation on launch.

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

### Publish Commands

**Self-contained single executable:**

```powershell
dotnet publish HardwareMonitor.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none `
  -p:DebugSymbols=false `
  -o publish/win-x64-sc
```

**Framework-dependent (without runtime):**

```powershell
dotnet publish HardwareMonitor.csproj `
  -c Release `
  -r win-x64 `
  --self-contained false `
  -p:DebugType=none `
  -p:DebugSymbols=false `
  -o publish/win-x64-fd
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
│   └── release.yml          # GitHub Actions 6-package build & release workflow
├── docs/
│   ├── icon.svg             # Project logo
│   └── screenshot.png       # Application UI preview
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
├── icon.ico                 # Application & taskbar icon
└── README.md
```

## CI / Automated Releases

The workflow at [.github/workflows/release.yml](.github/workflows/release.yml) runs on `windows-latest` whenever a `v*` tag is pushed (or via manual `workflow_dispatch`). For each target (`win-x86`, `win-x64`, `win-arm64`), it builds both a self-contained single-file `.zip` and a framework-dependent `.zip` (6 archives total) and attaches all 6 packages to the GitHub Release.
