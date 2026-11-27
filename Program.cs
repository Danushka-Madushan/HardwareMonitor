using System;
using System.Collections.Generic;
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
  private const uint ErrorSuccess = 0x00000000;
  private const uint PdhMoreData = 0x800007D2;
  private const uint PdhFmtDouble = 0x00000200;
  private const uint PdhFmtLarge = 0x00000400;
  private const uint PdhCstatusValidData = 0x00000000;
  private const uint PdhCstatusNewData = 0x00000001;

  private const string EngineCounterPath = @"\GPU Engine(*)\Utilization Percentage";
  private const string DedicatedCounterPath = @"\GPU Adapter Memory(*)\Dedicated Usage";
  private const string SharedCounterPath = @"\GPU Adapter Memory(*)\Shared Usage";

  private static readonly Regex PidPrefixRegex =
      new(@"^pid_\d+_", RegexOptions.IgnoreCase | RegexOptions.Compiled);

  private IntPtr _query;
  private IntPtr _engineCounter;
  private IntPtr _dedicatedCounter;
  private IntPtr _sharedCounter;

  public GpuMonitor()
  {
    if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _query) != ErrorSuccess)
    {
      _query = IntPtr.Zero;
      return;
    }

    _engineCounter = TryAddCounter(EngineCounterPath);
    _dedicatedCounter = TryAddCounter(DedicatedCounterPath);
    _sharedCounter = TryAddCounter(SharedCounterPath);

    if (_engineCounter != IntPtr.Zero ||
        _dedicatedCounter != IntPtr.Zero ||
        _sharedCounter != IntPtr.Zero)
    {
      // Prime rate counters (Utilization Percentage) for the next sample.
      _ = PdhCollectQueryData(_query);
    }
  }

  public GpuSnapshot Read()
  {
    if (_query == IntPtr.Zero ||
        PdhCollectQueryData(_query) != ErrorSuccess)
    {
      return new GpuSnapshot(null, null, null);
    }

    double? usage = ReadEngineUsage();
    ulong? dedicated = ReadMemoryTotal(_dedicatedCounter);
    ulong? shared = ReadMemoryTotal(_sharedCounter);

    return new GpuSnapshot(usage, dedicated, shared);
  }

  private IntPtr TryAddCounter(string path)
  {
    return PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out IntPtr counter) == ErrorSuccess
        ? counter
        : IntPtr.Zero;
  }

  private double? ReadEngineUsage()
  {
    var samples = ReadCounterArray(_engineCounter, PdhFmtDouble);
    if (samples.Count == 0)
      return null;

    var engineGroups = new Dictionary<string, double>();

    foreach (var sample in samples)
    {
      double value = sample.Value.doubleValue;
      if (!double.IsFinite(value) || value < 0)
        continue;

      // Strip the PID prefix so instances on the same physical engine aggregate together.
      string groupKey = PidPrefixRegex.Replace(sample.InstanceName, "");
      engineGroups.TryGetValue(groupKey, out double existing);
      engineGroups[groupKey] = existing + value;
    }

    return engineGroups.Count > 0
        ? engineGroups.Values.Max(x => Math.Clamp(x, 0, 100))
        : null;
  }

  private static ulong? ReadMemoryTotal(IntPtr counter)
  {
    var samples = ReadCounterArray(counter, PdhFmtLarge);
    if (samples.Count == 0)
      return null;

    ulong total = 0;
    foreach (var sample in samples)
    {
      long value = sample.Value.largeValue;
      if (value > 0)
        total += (ulong)value;
    }

    return total;
  }

  private static List<CounterSample> ReadCounterArray(IntPtr counter, uint format)
  {
    var results = new List<CounterSample>();
    if (counter == IntPtr.Zero)
      return results;

    uint bufferSize = 0;
    uint status = PdhGetFormattedCounterArrayW(
        counter,
        format,
        ref bufferSize,
        out uint itemCount,
        IntPtr.Zero);

    if (status != PdhMoreData || bufferSize == 0 || itemCount == 0)
      return results;

    IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
    try
    {
      status = PdhGetFormattedCounterArrayW(
          counter,
          format,
          ref bufferSize,
          out itemCount,
          buffer);

      if (status != ErrorSuccess || itemCount == 0)
        return results;

      int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
      for (int i = 0; i < itemCount; i++)
      {
        IntPtr itemPtr = IntPtr.Add(buffer, i * itemSize);
        var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);

        if (item.FmtValue.CStatus != PdhCstatusValidData &&
            item.FmtValue.CStatus != PdhCstatusNewData)
        {
          continue;
        }

        string name = Marshal.PtrToStringUni(item.szName) ?? string.Empty;
        results.Add(new CounterSample(name, item.FmtValue));
      }
    }
    finally
    {
      Marshal.FreeHGlobal(buffer);
    }

    return results;
  }

  public void Dispose()
  {
    if (_query != IntPtr.Zero)
    {
      _ = PdhCloseQuery(_query);
      _query = IntPtr.Zero;
      _engineCounter = IntPtr.Zero;
      _dedicatedCounter = IntPtr.Zero;
      _sharedCounter = IntPtr.Zero;
    }
  }

  private readonly record struct CounterSample(
      string InstanceName,
      PDH_FMT_COUNTERVALUE Value);

  [StructLayout(LayoutKind.Explicit, Size = 16)]
  private struct PDH_FMT_COUNTERVALUE
  {
    [FieldOffset(0)]
    public uint CStatus;

    [FieldOffset(8)]
    public long largeValue;

    [FieldOffset(8)]
    public double doubleValue;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct PDH_FMT_COUNTERVALUE_ITEM
  {
    public IntPtr szName;
    public PDH_FMT_COUNTERVALUE FmtValue;
  }

  [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
  private static extern uint PdhOpenQueryW(
      IntPtr szDataSource,
      IntPtr dwUserData,
      out IntPtr phQuery);

  [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
  private static extern uint PdhAddEnglishCounterW(
      IntPtr hQuery,
      string szFullCounterPath,
      IntPtr dwUserData,
      out IntPtr phCounter);

  [DllImport("pdh.dll")]
  private static extern uint PdhCollectQueryData(IntPtr hQuery);

  [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
  private static extern uint PdhGetFormattedCounterArrayW(
      IntPtr hCounter,
      uint dwFormat,
      ref uint lpdwBufferSize,
      out uint lpdwItemCount,
      IntPtr itemBuffer);

  [DllImport("pdh.dll")]
  private static extern uint PdhCloseQuery(IntPtr hQuery);
}

public sealed record GpuSnapshot(
    double? UsagePercent,
    ulong? DedicatedBytes,
    ulong? SharedBytes);
