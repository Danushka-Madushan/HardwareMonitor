using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

internal class Program
{
  static void Main()
  {
    var cpuMonitor = new CpuMonitor();

    using var gpuMonitor = new GpuMonitor();

    // Allow the CPU and GPU counters to collect their first samples.
    Thread.Sleep(1000);

    Console.WriteLine("Mini System Monitor");
    Console.WriteLine("Press Ctrl+C to exit.\n");

    using var cts = new CancellationTokenSource();

    Console.CancelKeyPress += (_, e) =>
    {
      e.Cancel = true;
      cts.Cancel();
    };

    while (!cts.IsCancellationRequested)
    {
      try
      {
        double cpuUsage = cpuMonitor.ReadUsage();
        var gpu = gpuMonitor.Read();
        var ram = RamMonitor.Read();

        if (!Console.IsOutputRedirected)
          Console.Clear();

        Console.WriteLine("=================================");
        Console.WriteLine("       SYSTEM PERFORMANCE");
        Console.WriteLine("=================================\n");

        // CPU
        Console.WriteLine($"CPU Usage: {cpuUsage:F1}%");

        // GPU
        Console.WriteLine(
            $"GPU Usage: {FormatPercent(gpu.UsagePercent)}");

        // GPU Memory
        Console.WriteLine("\nGPU Memory:");

        Console.WriteLine(
            $"  Dedicated: {FormatMemory(gpu.DedicatedBytes)}");

        Console.WriteLine(
            $"  Shared:    {FormatMemory(gpu.SharedBytes)}");

        ulong? gpuTotal = gpu.DedicatedBytes.HasValue ||
                          gpu.SharedBytes.HasValue
            ? (gpu.DedicatedBytes ?? 0) +
              (gpu.SharedBytes ?? 0)
            : null;

        Console.WriteLine(
            $"  Combined:  {FormatMemory(gpuTotal)}");

        // RAM
        Console.WriteLine("\nRAM:");

        Console.WriteLine(
            $"  Usage: {ram.UsagePercent:F1}%");

        Console.WriteLine(
            $"  Used:  {FormatMemory(ram.UsedBytes)}");

        Console.WriteLine(
            $"  Total: {FormatMemory(ram.TotalBytes)}");

        Console.WriteLine("\n=================================");
        Console.WriteLine("Refreshing every second...");
      }
      catch (Exception ex)
      {
        Console.WriteLine($"Monitoring error: {ex.Message}");
      }

      cts.Token.WaitHandle.WaitOne(1000);
    }
  }

  private static string FormatPercent(double? value)
  {
    return value.HasValue ? $"{value.Value:F1}%" : "N/A";
  }

  private static string FormatMemory(ulong? bytes)
  {
    return bytes.HasValue
        ? $"{bytes.Value / 1024.0 / 1024.0 / 1024.0:F2} GiB"
        : "N/A";
  }
}

// =============================================
// CPU MONITOR
// =============================================

public sealed class CpuMonitor
{
  private CpuTimes _previous;

  public CpuMonitor()
  {
    _previous = GetTimes();
  }

  public double ReadUsage()
  {
    CpuTimes current = GetTimes();

    ulong idleDelta = current.Idle - _previous.Idle;

    ulong totalDelta =
        (current.Kernel - _previous.Kernel) +
        (current.User - _previous.User);

    _previous = current;

    if (totalDelta == 0 || idleDelta >= totalDelta)
      return 0;

    double busy = totalDelta - idleDelta;

    return Math.Clamp(busy / totalDelta * 100.0, 0.0, 100.0);
  }

  private static CpuTimes GetTimes()
  {
    if (!GetSystemTimes(
            out FILETIME idle,
            out FILETIME kernel,
            out FILETIME user))
    {
      throw new System.ComponentModel.Win32Exception(
          Marshal.GetLastWin32Error());
    }

    return new CpuTimes(
        ToUInt64(idle),
        ToUInt64(kernel),
        ToUInt64(user));
  }

  private static ulong ToUInt64(FILETIME time)
  {
    return ((ulong)time.dwHighDateTime << 32) |
           time.dwLowDateTime;
  }

  private readonly record struct CpuTimes(
      ulong Idle,
      ulong Kernel,
      ulong User);

  [StructLayout(LayoutKind.Sequential)]
  private struct FILETIME
  {
    public uint dwLowDateTime;
    public uint dwHighDateTime;
  }

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetSystemTimes(
      out FILETIME lpIdleTime,
      out FILETIME lpKernelTime,
      out FILETIME lpUserTime);
}

// =============================================
// RAM MONITOR
// =============================================

public static class RamMonitor
{
  public static RamSnapshot Read()
  {
    var memory = new MEMORYSTATUSEX
    {
      dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
    };

    if (!GlobalMemoryStatusEx(ref memory))
    {
      throw new System.ComponentModel.Win32Exception(
          Marshal.GetLastWin32Error());
    }

    ulong used = memory.ullTotalPhys - memory.ullAvailPhys;

    double percentage = memory.ullTotalPhys == 0
        ? 0
        : (double)used / memory.ullTotalPhys * 100.0;

    return new RamSnapshot(
        percentage,
        used,
        memory.ullTotalPhys);
  }

  public sealed record RamSnapshot(
      double UsagePercent,
      ulong UsedBytes,
      ulong TotalBytes);

  [StructLayout(LayoutKind.Sequential)]
  private struct MEMORYSTATUSEX
  {
    public uint dwLength;
    public uint dwMemoryLoad;

    public ulong ullTotalPhys;
    public ulong ullAvailPhys;

    public ulong ullTotalPageFile;
    public ulong ullAvailPageFile;

    public ulong ullTotalVirtual;
    public ulong ullAvailVirtual;

    public ulong ullAvailExtendedVirtual;
  }

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GlobalMemoryStatusEx(
      ref MEMORYSTATUSEX lpBuffer);
}

// =============================================
// GPU MONITOR
// =============================================

public sealed class GpuMonitor : IDisposable
{
  private const string EngineCategory = "GPU Engine";
  private const string MemoryCategory = "GPU Adapter Memory";

  private const string EngineCounter = "Utilization Percentage";
  private const string DedicatedCounter = "Dedicated Usage";
  private const string SharedCounter = "Shared Usage";

  private readonly List<EngineEntry> _engines = new();
  private readonly List<MemoryEntry> _memory = new();

  private DateTime _lastRefresh;

  public GpuMonitor()
  {
    RefreshCounters();
  }

  public GpuSnapshot Read()
  {
    var engineGroups = new Dictionary<string, double>();

    // Aggregate utilization for each physical GPU engine.
    foreach (var entry in _engines)
    {
      try
      {
        double value = entry.Counter.NextValue();

        if (!double.IsFinite(value) || value < 0)
          continue;

        engineGroups.TryGetValue(
            entry.GroupKey,
            out double existing);

        engineGroups[entry.GroupKey] = existing + value;
      }
      catch
      {
        // An instance may disappear when a process exits.
      }
    }

    double? usage = engineGroups.Count > 0
        ? engineGroups.Values.Max(x => Math.Clamp(x, 0, 100))
        : null;

    // Read GPU memory.
    ulong dedicated = 0;
    ulong shared = 0;

    bool hasDedicated = false;
    bool hasShared = false;

    foreach (var entry in _memory)
    {
      if (entry.Dedicated != null)
      {
        ulong? value = TryReadRaw(entry.Dedicated);

        if (value.HasValue)
        {
          dedicated += value.Value;
          hasDedicated = true;
        }
      }

      if (entry.Shared != null)
      {
        ulong? value = TryReadRaw(entry.Shared);

        if (value.HasValue)
        {
          shared += value.Value;
          hasShared = true;
        }
      }
    }

    // Refresh instance lists occasionally to detect newly started
    // GPU processes and changing adapters.
    if (DateTime.UtcNow - _lastRefresh >
        TimeSpan.FromSeconds(15))
    {
      RefreshCounters();
    }

    return new GpuSnapshot(
        usage,
        hasDedicated ? dedicated : null,
        hasShared ? shared : null);
  }

  private static ulong? TryReadRaw(PerformanceCounter counter)
  {
    try
    {
      long value = counter.RawValue;
      return value >= 0 ? (ulong)value : 0;
    }
    catch
    {
      return null;
    }
  }

  private void RefreshCounters()
  {
    DisposeCounters();

    // GPU ENGINE COUNTERS
    try
    {
      if (PerformanceCounterCategory.Exists(EngineCategory))
      {
        var category =
            new PerformanceCounterCategory(EngineCategory);

        foreach (string instance in category.GetInstanceNames())
        {
          PerformanceCounter? counter = null;
          try
          {
            counter = new PerformanceCounter(
                EngineCategory,
                EngineCounter,
                instance,
                true);

            // Prime the counter for the next sample.
            _ = counter.NextValue();

            // Remove the PID so instances belonging to the
            // same physical engine can be aggregated.
            string groupKey = Regex.Replace(
                instance,
                @"^pid_\d+_",
                "",
                RegexOptions.IgnoreCase);

            _engines.Add(
                new EngineEntry(groupKey, counter));
          }
          catch
          {
            // Skip unavailable instances and avoid leaking the counter.
            counter?.Dispose();
          }
        }
      }
    }
    catch
    {
      // GPU engine counters are unavailable.
    }

    // GPU MEMORY COUNTERS
    try
    {
      if (PerformanceCounterCategory.Exists(MemoryCategory))
      {
        var category =
            new PerformanceCounterCategory(MemoryCategory);

        foreach (string instance in category.GetInstanceNames())
        {
          PerformanceCounter? dedicated = null;
          PerformanceCounter? shared = null;

          try
          {
            dedicated = new PerformanceCounter(
                MemoryCategory,
                DedicatedCounter,
                instance,
                true);
          }
          catch
          {
            // Dedicated counter unavailable.
          }

          try
          {
            shared = new PerformanceCounter(
                MemoryCategory,
                SharedCounter,
                instance,
                true);
          }
          catch
          {
            // Shared counter unavailable.
          }

          if (dedicated != null || shared != null)
          {
            _memory.Add(
                new MemoryEntry(dedicated, shared));
          }
        }
      }
    }
    catch
    {
      // GPU memory counters are unavailable.
    }

    _lastRefresh = DateTime.UtcNow;
  }

  private void DisposeCounters()
  {
    foreach (var entry in _engines)
      entry.Counter.Dispose();

    foreach (var entry in _memory)
    {
      entry.Dedicated?.Dispose();
      entry.Shared?.Dispose();
    }

    _engines.Clear();
    _memory.Clear();
  }

  public void Dispose()
  {
    DisposeCounters();
  }

  private sealed record EngineEntry(
      string GroupKey,
      PerformanceCounter Counter);

  private sealed record MemoryEntry(
      PerformanceCounter? Dedicated,
      PerformanceCounter? Shared);
}

public sealed record GpuSnapshot(
    double? UsagePercent,
    ulong? DedicatedBytes,
    ulong? SharedBytes);
