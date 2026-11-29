using System.Runtime.InteropServices;

namespace HardwareMonitor.Services;

/// <summary>
/// Reads gaming-focused CPU metrics: Task Manager-aligned Utility %,
/// per-thread peak saturation %, and live effective boost clock.
/// </summary>
public sealed class CpuMonitor : IDisposable
{
  private const string UtilityCounterPath = @"\Processor Information(_Total)\% Processor Utility";
  private const string PerformanceCounterPath = @"\Processor Information(_Total)\% Processor Performance";
  private const string AllUtilityCounterPath = @"\Processor Information(*)\% Processor Utility";
  private const ushort AllProcessorGroups = 0xFFFF;
  private const int SystemProcessorPerformanceInformationClass = 8;
  private const int RelationProcessorCore = 0;
  private const int PowerProcessorInformation = 11;

  private readonly PdhQuerySession _pdh = new();
  private readonly IntPtr _utilityCounter;
  private readonly IntPtr _performanceCounter;
  private readonly IntPtr _perThreadUtilityCounter;
  private readonly uint _baseMaxMhz;
  private readonly int _physicalCores;
  private readonly int _logicalProcessors;
  private readonly bool _hasHybridCores;

  private IntPtr _ntBuffer;
  private int _ntBufferBytes;
  private CpuThreadTimes[] _previousThreads = Array.Empty<CpuThreadTimes>();
  private CpuThreadTimes _previousSystemTimes;
  private bool _hasPreviousSystemTimes;
  private bool _disposed;

  public CpuMonitor()
  {
    (_physicalCores, _logicalProcessors, _hasHybridCores) = QueryTopology();
    _baseMaxMhz = QueryBaseMaxMhz();

    if (_pdh.Open())
    {
      _utilityCounter = _pdh.TryAddEnglishCounter(UtilityCounterPath);
      _performanceCounter = _pdh.TryAddEnglishCounter(PerformanceCounterPath);

      // NtQuerySystemInformation(8) covers a single processor group (<= 64 threads).
      // Use PDH per-instance counters only on >64-thread multi-group CPUs.
      if (_logicalProcessors > 64)
        _perThreadUtilityCounter = _pdh.TryAddEnglishCounter(AllUtilityCounterPath);

      if (_utilityCounter != IntPtr.Zero ||
          _performanceCounter != IntPtr.Zero ||
          _perThreadUtilityCounter != IntPtr.Zero)
      {
        _ = _pdh.Collect();
      }
    }

    int groupThreads = Math.Max(1, Environment.ProcessorCount);
    _ntBufferBytes = groupThreads * Marshal.SizeOf<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>();
    _ntBuffer = Marshal.AllocHGlobal(_ntBufferBytes);

    if (TryReadNtThreads(out CpuThreadTimes[]? initialThreads))
    {
      _previousThreads = initialThreads;
    }
    else if (TryGetSystemTimesSnapshot(out CpuThreadTimes initialSystem))
    {
      _previousSystemTimes = initialSystem;
      _hasPreviousSystemTimes = true;
    }
  }

  public CpuSnapshot Read()
  {
    ObjectDisposedException.ThrowIf(_disposed, this);

    double fallbackAvgPercent = 0;
    double peakThreadPercent = 0;

    if (TryReadNtThreads(out CpuThreadTimes[]? currentThreads))
    {
      if (_previousThreads.Length == currentThreads.Length && currentThreads.Length > 0)
      {
        (fallbackAvgPercent, peakThreadPercent) = ComputeThreadStats(_previousThreads, currentThreads);
      }
      _previousThreads = currentThreads;
    }
    else if (TryGetSystemTimesSnapshot(out CpuThreadTimes currentSystem))
    {
      if (_hasPreviousSystemTimes)
      {
        fallbackAvgPercent = ComputeBusyPercent(
            _previousSystemTimes.Idle,
            _previousSystemTimes.Kernel,
            _previousSystemTimes.User,
            currentSystem.Idle,
            currentSystem.Kernel,
            currentSystem.User);
        peakThreadPercent = fallbackAvgPercent;
      }

      _previousSystemTimes = currentSystem;
      _hasPreviousSystemTimes = true;
    }

    double usagePercent = fallbackAvgPercent;
    double? effectiveClockGhz = null;

    if (_pdh.IsOpen && _pdh.Collect())
    {
      if (_pdh.TryReadDouble(_utilityCounter, out double utilityRaw) && utilityRaw >= 0)
        usagePercent = Math.Clamp(utilityRaw, 0.0, 100.0);

      if (_baseMaxMhz > 0 &&
          _pdh.TryReadDouble(_performanceCounter, out double perfRaw) &&
          perfRaw > 0)
      {
        effectiveClockGhz = ComputeEffectiveClockGhz(_baseMaxMhz, perfRaw);
      }

      if (_logicalProcessors > 64 && _perThreadUtilityCounter != IntPtr.Zero)
      {
        double pdhPeak = ReadPdhPeakThreadPercent();
        if (pdhPeak > peakThreadPercent)
          peakThreadPercent = pdhPeak;
      }
    }

    return new CpuSnapshot(
        usagePercent,
        peakThreadPercent,
        effectiveClockGhz,
        _physicalCores,
        _logicalProcessors,
        _hasHybridCores);
  }

  private double ReadPdhPeakThreadPercent()
  {
    double maxPercent = 0;
    _pdh.ReadArray(_perThreadUtilityCounter, PdhQuerySession.PdhFmtDouble, (name, val) =>
    {
      if (name.Contains("_Total", StringComparison.OrdinalIgnoreCase))
        return;

      if (double.IsFinite(val.doubleValue) && val.doubleValue >= 0)
      {
        double clamped = Math.Clamp(val.doubleValue, 0.0, 100.0);
        if (clamped > maxPercent)
          maxPercent = clamped;
      }
    });

    return maxPercent;
  }

  private bool TryReadNtThreads(out CpuThreadTimes[] threads)
  {
    threads = Array.Empty<CpuThreadTimes>();
    if (_ntBuffer == IntPtr.Zero)
      return false;

    int status = NtQuerySystemInformation(
        SystemProcessorPerformanceInformationClass,
        _ntBuffer,
        _ntBufferBytes,
        out int returnLength);

    if (status != 0 || returnLength <= 0)
      return false;

    int itemSize = Marshal.SizeOf<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>();
    int count = returnLength / itemSize;
    if (count <= 0)
      return false;

    threads = new CpuThreadTimes[count];
    for (int i = 0; i < count; i++)
    {
      var info = Marshal.PtrToStructure<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>(
          IntPtr.Add(_ntBuffer, i * itemSize));
      threads[i] = new CpuThreadTimes(info.IdleTime, info.KernelTime, info.UserTime);
    }

    return true;
  }

  internal static (double AveragePercent, double PeakThreadPercent) ComputeThreadStats(
      ReadOnlySpan<CpuThreadTimes> previous,
      ReadOnlySpan<CpuThreadTimes> current)
  {
    int count = Math.Min(previous.Length, current.Length);
    if (count == 0)
      return (0.0, 0.0);

    double sum = 0.0;
    double peak = 0.0;

    for (int i = 0; i < count; i++)
    {
      double pct = ComputeBusyPercent(
          previous[i].Idle,
          previous[i].Kernel,
          previous[i].User,
          current[i].Idle,
          current[i].Kernel,
          current[i].User);

      sum += pct;
      if (pct > peak)
        peak = pct;
    }

    return (sum / count, peak);
  }

  internal static double ComputeBusyPercent(
      long prevIdle,
      long prevKernel,
      long prevUser,
      long currIdle,
      long currKernel,
      long currUser)
  {
    // Guard against sleep/resume or counter discontinuities wrapping unsigned deltas.
    if (currIdle < prevIdle || currKernel < prevKernel || currUser < prevUser)
      return 0.0;

    ulong idleDelta = (ulong)(currIdle - prevIdle);
    ulong totalDelta = (ulong)(currKernel - prevKernel) + (ulong)(currUser - prevUser);

    if (totalDelta == 0 || idleDelta >= totalDelta)
      return 0.0;

    return Math.Clamp((totalDelta - idleDelta) / (double)totalDelta * 100.0, 0.0, 100.0);
  }

  internal static double? ComputeEffectiveClockGhz(uint baseMaxMhz, double performancePercent)
  {
    if (baseMaxMhz == 0 || !double.IsFinite(performancePercent) || performancePercent <= 0)
      return null;

    return baseMaxMhz * (performancePercent / 100.0) / 1000.0;
  }

  private static (int PhysicalCores, int LogicalProcessors, bool HasHybridCores) QueryTopology()
  {
    int logical = (int)GetActiveProcessorCount(AllProcessorGroups);
    if (logical <= 0)
      logical = Environment.ProcessorCount;

    uint length = 0;
    _ = GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref length);
    if (length == 0)
      return (logical, logical, false);

    IntPtr buffer = Marshal.AllocHGlobal((int)length);
    try
    {
      if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
        return (logical, logical, false);

      int physicalCores = 0;
      byte? firstEfficiencyClass = null;
      bool hasHybrid = false;
      int offset = 0;

      while (offset + 10 <= length)
      {
        int relationship = Marshal.ReadInt32(buffer, offset);
        int size = Marshal.ReadInt32(buffer, offset + 4);
        if (size <= 0 || offset + size > length)
          break;

        if (relationship == RelationProcessorCore)
        {
          physicalCores++;
          byte effClass = Marshal.ReadByte(buffer, offset + 9);
          if (firstEfficiencyClass is null)
            firstEfficiencyClass = effClass;
          else if (firstEfficiencyClass.Value != effClass)
            hasHybrid = true;
        }

        offset += size;
      }

      return (physicalCores > 0 ? physicalCores : logical, logical, hasHybrid);
    }
    finally
    {
      Marshal.FreeHGlobal(buffer);
    }
  }

  private static uint QueryBaseMaxMhz()
  {
    int count = Math.Max(1, Environment.ProcessorCount);
    int itemSize = Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>();
    int totalBytes = count * itemSize;
    IntPtr buffer = Marshal.AllocHGlobal(totalBytes);

    try
    {
      if (CallNtPowerInformation(PowerProcessorInformation, IntPtr.Zero, 0, buffer, totalBytes) != 0)
        return 0;

      uint maxMhz = 0;
      for (int i = 0; i < count; i++)
      {
        var info = Marshal.PtrToStructure<PROCESSOR_POWER_INFORMATION>(
            IntPtr.Add(buffer, i * itemSize));
        if (info.MaxMhz > maxMhz)
          maxMhz = info.MaxMhz;
      }

      return maxMhz;
    }
    finally
    {
      Marshal.FreeHGlobal(buffer);
    }
  }

  private static bool TryGetSystemTimesSnapshot(out CpuThreadTimes times)
  {
    if (!GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user))
    {
      times = default;
      return false;
    }

    times = new CpuThreadTimes(
        ToInt64(idle),
        ToInt64(kernel),
        ToInt64(user));
    return true;
  }

  private static long ToInt64(FILETIME ft)
  {
    return (long)(((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime);
  }

  public void Dispose()
  {
    if (_disposed)
      return;

    _disposed = true;
    _pdh.Dispose();

    if (_ntBuffer != IntPtr.Zero)
    {
      Marshal.FreeHGlobal(_ntBuffer);
      _ntBuffer = IntPtr.Zero;
    }
  }

  internal readonly record struct CpuThreadTimes(long Idle, long Kernel, long User);

  [StructLayout(LayoutKind.Sequential)]
  private struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
  {
    public long IdleTime;
    public long KernelTime;
    public long UserTime;
    public long DpcTime;
    public long InterruptTime;
    public uint InterruptCount;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct PROCESSOR_POWER_INFORMATION
  {
    public uint Number;
    public uint MaxMhz;
    public uint CurrentMhz;
    public uint MhzLimit;
    public uint MaxIdleState;
    public uint CurrentIdleState;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct FILETIME
  {
    public uint dwLowDateTime;
    public uint dwHighDateTime;
  }

  [DllImport("ntdll.dll")]
  private static extern int NtQuerySystemInformation(
      int systemInformationClass,
      IntPtr systemInformation,
      int systemInformationLength,
      out int returnLength);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool GetLogicalProcessorInformationEx(
      int relationshipType,
      IntPtr buffer,
      ref uint returnedLength);

  [DllImport("kernel32.dll")]
  private static extern uint GetActiveProcessorCount(ushort groupNumber);

  [DllImport("powrprof.dll")]
  private static extern int CallNtPowerInformation(
      int informationLevel,
      IntPtr inputBuffer,
      int inputBufferLength,
      IntPtr outputBuffer,
      int outputBufferLength);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetSystemTimes(
      out FILETIME lpIdleTime,
      out FILETIME lpKernelTime,
      out FILETIME lpUserTime);
}
