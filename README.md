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

<img src="docs/screenshot.png" alt="HardwareMonitor widget screenshot" width="320" />

</div>

---

## Overview

HardwareMonitor is a small, borderless widget that sits on top of your desktop and shows live system usage, refreshed every second. There is no installer to run and nothing to configure: download it, launch it, and drag it wherever you like.

It is built entirely on .NET 10 WPF and native Windows APIs, with no third-party packages.

## Features

- **Live CPU, GPU, and RAM usage**, updated every second.
- **GPU memory tracking**, showing dedicated VRAM used out of total.
- **Readable units**: values below 1 GB are shown in MB, and larger values in GB.
- **Clean floating widget**: a dark, borderless card that you can drag anywhere on screen.
- **Always-on-top pin**, so the widget stays visible over games and full-screen apps.
- **Sharp on any display**, with per-monitor DPI awareness for high-resolution and multi-monitor setups.
- **Portable and dependency-free**: the standalone build is a single `.exe` that runs without installing anything.

### What it monitors

| Metric | What you see |
| --- | --- |
| **CPU** | System-wide processor utilization (%) |
| **GPU** | Combined utilization across GPU engines (%) and dedicated VRAM used / total |
| **RAM** | Physical memory utilization (%) and used / total |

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
3. Run `HardwareMonitor.exe` and approve the Windows permission (UAC) prompt.

> **Note:** HardwareMonitor requests administrator privileges at launch, so Windows will show a UAC prompt each time you start it.

### Requirements

- Windows 10 or Windows 11
- .NET 10 Desktop Runtime (**Lightweight** edition only; already bundled in the Standalone edition)

## Usage

| Action | How |
| --- | --- |
| **Move the widget** | Click and drag anywhere on it |
| **Keep it on top** | Click the pin icon in the title bar |
| **Minimize** | Click the minimize button in the title bar |
| **Close** | Click the close button in the title bar |

## FAQ

**Why does Windows ask for permission every time I launch it?**
The application manifest requests administrator privileges, which triggers the standard UAC prompt on launch.

**The GPU reading shows no data or stays at 0%. Why?**
GPU readings come from Windows' built-in GPU performance counters. These need a recent graphics driver that supports them, so make sure your GPU driver is up to date. If the problem persists, please [open an issue](https://github.com/Danushka-Madushan/HardwareMonitor/issues) with your GPU model and Windows version.

**Does it support multiple GPUs?**
GPU utilization is aggregated across physical GPU engines, and VRAM is read from the system's graphics adapters.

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
| `CpuMonitor` | CPU utilization | `kernel32.dll` (`GetSystemTimes`) |
| `GpuMonitor` | GPU engine usage and dedicated VRAM used / total | `pdh.dll` for usage counters (`\GPU Engine(*)\Utilization Percentage`, `\GPU Adapter Memory(*)\Dedicated Usage`) and `dxgi.dll` for total VRAM (`CreateDXGIFactory1`, `EnumAdapters1`, `GetDesc1`) |
| `RamMonitor` | Physical RAM used and total | `kernel32.dll` (`GlobalMemoryStatusEx`) |
| `MainViewModel` | 1-second sampling and UI binding | `PeriodicTimer`, WPF `Dispatcher`, `INotifyPropertyChanged` |

### Project structure

```text
HardwareMonitor/
├── .github/workflows/
│   └── release.yml          # Build and release workflow (6 packages)
├── docs/
│   ├── icon.svg             # Project logo
│   └── screenshot.png       # Application preview
├── Services/
│   └── SystemMonitors.cs    # CpuMonitor, GpuMonitor, RamMonitor
├── ViewModels/
│   └── MainViewModel.cs     # Polling loop, formatting, bindable properties
├── App.xaml                 # Theme brushes, button styles, ProgressBar template
├── App.xaml.cs
├── MainWindow.xaml          # Widget layout and vector icons
├── MainWindow.xaml.cs       # Drag, pin, minimize, and close handlers
├── HardwareMonitor.csproj   # .NET 10 WPF project configuration
├── app.manifest             # Administrator elevation and PerMonitorV2 DPI awareness
├── icon.ico                 # Application and taskbar icon
└── README.md
```

## Releases and CI

The workflow in [`.github/workflows/release.yml`](.github/workflows/release.yml) runs on `windows-latest` whenever a `v*` tag is pushed, or manually via `workflow_dispatch`. For each target (`win-x86`, `win-x64`, `win-arm64`) it builds a standalone single-file package and a framework-dependent package, then attaches all six archives to the GitHub Release.

## Feedback

Found a bug or have a suggestion? Please [open an issue](https://github.com/Danushka-Madushan/HardwareMonitor/issues).
