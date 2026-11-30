<div align="center">

<img src="docs/icon.svg" alt="HardwareMonitor icon" width="84" height="84" />

# HardwareMonitor

**A lightweight floating widget for Windows that keeps your CPU, GPU, and RAM usage in view at all times.**

[![Build and Release](https://github.com/Danushka-Madushan/HardwareMonitor/actions/workflows/release.yml/badge.svg)](https://github.com/Danushka-Madushan/HardwareMonitor/actions/workflows/release.yml)
[![Latest Release](https://img.shields.io/github/v/release/Danushka-Madushan/HardwareMonitor?display_name=tag)](https://github.com/Danushka-Madushan/HardwareMonitor/releases)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4)
![Framework](https://img.shields.io/badge/.NET-10%20WPF-512BD4)

[Download](#download) · [Features](#features) · [Usage](#usage) · [FAQ](#faq) · [Build from Source](#building-from-source)

<br />

<img src="docs/normal.png" alt="HardwareMonitor Normal Mode widget displaying CPU, GPU temperature badge and VRAM, and RAM metrics" width="324" />
<br /><br />
<img src="docs/compact.png" alt="HardwareMonitor Compact Mode single-row bar displaying CPU, GPU temperature and load, and RAM usage" width="480" />

</div>

---

## Overview

HardwareMonitor is a small, borderless widget that sits on top of your desktop and shows live system usage, refreshed every second. There is no installer to run and nothing to configure: download it, launch it, and drag it wherever you like.

It is built entirely on .NET 10 WPF and native Windows APIs, with no third-party packages.

## Features

- **Live CPU, GPU, and RAM telemetry**, updated every second with hover tooltips for deep diagnostics.
- **NVIDIA GPU temperature badge**, queried optionally via runtime `nvapi64.dll` / `nvapi.dll` with green/amber/red thermal thresholds (auto-hidden on non-NVIDIA systems).
- **GPU memory tracking**, showing dedicated VRAM and shared system memory strictly on your primary gaming GPU.
- **Silent & manual self-updating**, checking GitHub Releases in the background on launch with inline confirmation and a miniature download progress bar.
- **Clean floating widget**: a dark, borderless card that you can drag anywhere on screen, with a switchable **Compact Mode** single-row bar and an expandable title-bar menu.
- **Always-on-top pin**, so the widget stays visible over games and full-screen apps.
- **Sharp on any display**, with per-monitor DPI awareness for high-resolution and multi-monitor setups.
- **Portable and dependency-free**: the standalone build is a single `.exe` with zero third-party packages.

### What it monitors

| Metric | What you see |
| --- | --- |
| **CPU** | Windows Task Manager-aligned processor utility (%), hottest single-thread bottleneck saturation (%), and live effective boost clock (GHz) |
| **GPU** | Primary high-performance GPU 3D/Compute/VR utilization (%), thermal-coded temperature badge (°C on supported NVIDIA GPUs), dedicated VRAM used / total, and shared GPU memory usage |
| **RAM** | Physical memory utilization (%), used / total, and Windows commit charge (%) |

## Download

Get the latest build from the [Releases](https://github.com/Danushka-Madushan/HardwareMonitor/releases) page, or use the direct links below.

**Which one should I choose?**

- **Architecture:** most PCs are **x64**. To check yours, open *Settings → System → About* and look at **System type**.
- **Edition:** choose **Standalone** unless you already have the .NET 10 Desktop Runtime installed and want a smaller download.

| Your PC | Standalone (recommended) | Lightweight (requires [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)) |
| --- | --- | --- |
| Windows 64-bit (x64) | [Download](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x64-self-contained.zip) | [Download](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x64-framework-dependent.zip) |
| Windows 32-bit (x86) | [Download](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x86-self-contained.zip) | [Download](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-x86-framework-dependent.zip) |
| Windows on ARM (ARM64) | [Download](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-arm64-self-contained.zip) | [Download](https://github.com/Danushka-Madushan/HardwareMonitor/releases/latest/download/HardwareMonitor-win-arm64-framework-dependent.zip) |

### Quick start

1. Download the `.zip` for your PC from the table above.
2. Extract it to any folder.
3. Run `HardwareMonitor.exe` (runs cleanly under standard user privileges with no UAC prompt).

### Requirements

- Windows 10 or Windows 11
- .NET 10 Desktop Runtime (**Lightweight** edition only; already bundled in the Standalone edition)

## Usage

| Action | How |
| --- | --- |
| **Move the widget** | Click and drag anywhere on it |
| **Switch Compact / Normal view** | Click the dropdown chevron (`▾`) and choose **Compact Mode** / **Normal Mode** (remembered on next launch) |
| **Menu & About / Updates** | Click the dropdown chevron (`▾`) next to the pin icon |
| **Keep it on top** | Click the pin icon in the title bar |
| **Minimize** | Click the minimize button in the title bar (automatically pauses polling until restored) |
| **Close** | Click the close button in the title bar |

## FAQ

**Does it require administrator privileges or affect game anti-cheat?**
No. HardwareMonitor runs as a standard user (`asInvoker`) using read-only Windows performance APIs and optional vendor user-mode telemetry (`nvapi`), with no kernel drivers, DLL injection, or graphics hooks.

**The GPU reading shows no data or stays at 0%. Why?**
GPU readings come from Windows' built-in GPU performance counters. These need a recent graphics driver that supports them, so make sure your GPU driver is up to date. If the problem persists, please [open an issue](https://github.com/Danushka-Madushan/HardwareMonitor/issues) with your GPU model and Windows version.

**Does it support multiple GPUs?**
On systems with both an integrated GPU and a discrete GPU, HardwareMonitor strictly selects and tracks the primary high-performance discrete GPU by adapter LUID (falling back to the integrated GPU if no discrete GPU is present), preventing cross-GPU VRAM summing or media-decode interference.

**Do I need to install anything?**
No. The Standalone edition runs on its own. Only the Lightweight edition needs the .NET 10 Desktop Runtime.

## Building from Source

### Prerequisites

- Windows 10 or Windows 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Build and run

```powershell
git clone https://github.com/Danushka-Madushan/HardwareMonitor.git
cd HardwareMonitor

dotnet build -c Release
dotnet run -c Release
```

### Publish

Replace `win-x64` with `win-x86` or `win-arm64` to target another architecture.

<details>
<summary><strong>Standalone single-file executable</strong></summary>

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

</details>

<details>
<summary><strong>Framework-dependent (lightweight)</strong></summary>

```powershell
dotnet publish HardwareMonitor.csproj `
  -c Release `
  -r win-x64 `
  --self-contained false `
  -p:DebugType=none `
  -p:DebugSymbols=false `
  -o publish/win-x64-fd
```

</details>

## How It Works

Each monitor reads directly from Windows, and a background timer samples all three once per second and updates the UI.

| Component | Responsibility | Native / .NET mechanism |
| --- | --- | --- |
| `CpuMonitor` | Task Manager CPU utility %, peak thread bottleneck %, live clock | `pdh.dll` (`\Processor Information(_Total)\% Processor Utility` & `% Processor Performance`), `ntdll.dll` (`NtQuerySystemInformation`), `kernel32.dll` (`GetLogicalProcessorInformationEx`), `powrprof.dll` (`CallNtPowerInformation`) |
| `GpuMonitor` | Primary gaming GPU 3D/Compute load, temperature (°C), dedicated & shared VRAM | `dxgi.dll` (`IDXGIFactory6::EnumAdapterByGpuPreference`), `gdi32.dll` (`D3DKMTQueryAdapterInfo`), optional runtime `nvapi64.dll` / `nvapi.dll` (`NvApiGpuTelemetry`), LUID-filtered `pdh.dll` (`\GPU Engine`, `\GPU Adapter Memory`) |
| `RamMonitor` | Physical RAM used/total, available RAM, cache & commit charge | `kernel32.dll` (`GlobalMemoryStatusEx`, `K32GetPerformanceInfo`) |
| `AppSettingsService` | Saves Normal / Compact view mode across launches and self-updates | `System.Text.Json` in `%LocalAppData%\HardwareMonitor\settings.json` |
| `UpdateService` | Silent & manual GitHub Releases check, SHA-256 verification & self-swap | `HttpClient`, `System.Text.Json`, `ZipFile`, detached PowerShell updater |
| `MainViewModel` | Resilient 1-second sampling, Compact/Normal toggle, drawer & update state | `PeriodicTimer`, WPF `Dispatcher`, `INotifyPropertyChanged` |

### Project structure

```text
HardwareMonitor/
├── .github/workflows/
│   └── release.yml                  # Build and release workflow (6 packages)
├── docs/
│   ├── app.js                       # GitHub Releases version & size hydration
│   ├── compact.png                  # Compact Mode horizontal bar preview
│   ├── icon.svg                     # Project logo
│   ├── index.html                   # GitHub Pages landing & download site
│   ├── normal.png                   # Normal Mode widget preview
│   └── styles.css                   # Flat dark theme matching widget colors
├── HardwareMonitor.Tests/
│   ├── AppSettingsAndCompactModeTests.cs # Mode persistence & compact GPU name tests
│   ├── MonitorLogicTests.cs         # CPU/GPU/RAM parsing, selection & formatting tests
│   ├── NvApiTests.cs                # NVAPI layout, thermal tier & fallback tests
│   └── UpdateServiceTests.cs        # Versioning, JSON parsing & SHA-256 update tests
├── Services/
│   ├── AppSettingsService.cs        # Persistent display mode JSON settings reader/writer
│   ├── CpuMonitor.cs                # CPU utility, peak thread, and boost clock monitor
│   ├── GpuMonitor.cs                # Primary GPU selection, load, temp, and VRAM monitor
│   ├── HardwareSnapshots.cs         # Immutable snapshot records
│   ├── NvApiGpuTelemetry.cs         # Optional runtime-loaded NVIDIA NVAPI reader
│   ├── PdhQuerySession.cs           # Reusable PDH query and unmanaged buffer helper
│   ├── RamMonitor.cs                # Physical RAM and commit charge monitor
│   └── UpdateService.cs             # GitHub Releases self-updater service
├── ViewModels/
│   └── MainViewModel.cs             # Polling loop, drawer/update state, bindable properties
├── App.xaml                         # Theme brushes, button styles, ProgressBar template
├── App.xaml.cs
├── MainWindow.xaml                  # Normal & Compact layouts, tooltips, drawer, icons
├── MainWindow.xaml.cs               # Drag, view sizing/clamping, update actions, controls
├── HardwareMonitor.csproj           # .NET 10 WPF project configuration
├── app.manifest                     # Standard-user (asInvoker) and PerMonitorV2 DPI awareness
├── icon.ico                         # Application and taskbar icon
└── README.md
```

## Releases and CI

The workflow in [`.github/workflows/release.yml`](.github/workflows/release.yml) runs on `windows-latest` whenever a `v*` tag is pushed, or manually via `workflow_dispatch`. For each target (`win-x86`, `win-x64`, `win-arm64`) it builds a standalone single-file package and a framework-dependent package, then attaches all six archives to the GitHub Release.

## Feedback

Found a bug or have a suggestion? Please [open an issue](https://github.com/Danushka-Madushan/HardwareMonitor/issues).
