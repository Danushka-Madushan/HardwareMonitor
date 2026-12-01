using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HardwareMonitor.Services;

public sealed record AttachedProcessSnapshot(
    bool IsAlive,
    double RamUsagePercent,
    ulong WorkingSetBytes,
    ulong PrivateCommitBytes,
    double? GpuUsagePercent,
    ulong? DedicatedVramBytes,
    double? CpuUsagePercent);

/// <summary>
/// Tracks RAM, GPU utilization/VRAM, and optional CPU % for a single attached PID
/// using a cached limited-rights process handle and PID-filtered native PDH counters.
/// </summary>
public sealed class AttachedProcessMonitor : IDisposable
{
  private const uint ProcessQueryLimitedInformation = 0x1000;
  private const uint Synchronize = 0x00100000;
  private const uint WaitTimeout = 0x00000102;
  private const uint StillActive = 259;
  private const int EmptyGpuTicksBeforeRefresh = 3;
  private const int MaxGpuRefreshAttempts = 2;
  private static readonly TimeSpan GpuCounterRefreshCooldown = TimeSpan.FromSeconds(15);

  private readonly int _processId;
  private readonly int _processorCount = Math.Max(1, Environment.ProcessorCount);
  private readonly PdhQuerySession _pdh = new();
  private readonly List<(string InstanceName, double Value)> _engineScratch = new();
  private readonly Dictionary<string, double> _primaryGroups = new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<string, double> _fallbackGroups = new(StringComparer.OrdinalIgnoreCase);

  private IntPtr _processHandle;
  private bool _hasSynchronizeAccess;
  private IntPtr _gpuEngineCounter;
  private IntPtr _gpuMemoryCounter;
  private long _prevCpuTime100Ns = -1;
  private long _prevTimestamp;
  private int _emptyGpuTicks;
  private int _gpuRefreshAttempts;
  private DateTime _lastGpuCounterRefreshUtc = DateTime.MinValue;
  private bool _disposed;

  public int ProcessId => _processId;

  public AttachedProcessMonitor(int processId)
  {
    _processId = processId;

    _processHandle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, (uint)processId);
    if (_processHandle != IntPtr.Zero)
    {
      _hasSynchronizeAccess = true;
    }
    else
    {
      _processHandle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
    }

    if (_processHandle != IntPtr.Zero && IsProcessAliveCore())
    {
      PrimeCpuBaseline();
      InitializeGpuCounters();
    }
  }

  public void Prime()
  {
    ObjectDisposedException.ThrowIf(_disposed, this);

    if (_processHandle == IntPtr.Zero || !IsProcessAliveCore())
      return;

    PrimeCpuBaseline();
    if (_pdh.IsOpen && (_gpuEngineCounter != IntPtr.Zero || _gpuMemoryCounter != IntPtr.Zero))
      _ = _pdh.Collect();
  }

  public AttachedProcessSnapshot Read(ulong totalSystemRamBytes)
  {
    ObjectDisposedException.ThrowIf(_disposed, this);

    if (_processHandle == IntPtr.Zero || !IsProcessAliveCore())
      return new AttachedProcessSnapshot(false, 0.0, 0, 0, null, null, null);

    ulong workingSet = 0;
    ulong privateCommit = 0;
    _ = TryReadMemory(_processHandle, out workingSet, out privateCommit);

    double ramPercent = ComputeRamPercent(workingSet, totalSystemRamBytes);
    double? cpuPercent = SampleCpuPercent();

    double? gpuPercent = null;
    ulong? dedicatedVram = null;

    if (_pdh.IsOpen &&
        (_gpuEngineCounter != IntPtr.Zero || _gpuMemoryCounter != IntPtr.Zero) &&
        _pdh.Collect())
    {
      gpuPercent = ReadProcessGpuUsage();
      if (_gpuMemoryCounter != IntPtr.Zero &&
          _pdh.TrySumLargeArray(_gpuMemoryCounter, out ulong vramSum))
      {
        dedicatedVram = vramSum;
      }
    }

    if (gpuPercent is null)
    {
      HandleEmptyGpuSample();
    }
    else
    {
      _emptyGpuTicks = 0;
      _gpuRefreshAttempts = 0;
    }

    return new AttachedProcessSnapshot(
        IsAlive: true,
        ramPercent,
        workingSet,
        privateCommit,
        gpuPercent,
        dedicatedVram,
        cpuPercent);
  }

  /// <summary>
  /// Samples just process aliveness and memory immediately using a short-lived handle,
  /// avoiding PDH initialization or queries on the UI thread when attaching.
  /// </summary>
  public static bool TrySampleMemory(
      int processId,
      ulong totalSystemRamBytes,
      out double ramPercent,
      out ulong workingSet,
      out ulong privateCommit)
  {
    ramPercent = 0.0;
    workingSet = 0;
    privateCommit = 0;

    if (processId <= 0)
      return false;

    IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
    if (handle == IntPtr.Zero)
      return false;

    try
    {
      if (!GetExitCodeProcess(handle, out uint exitCode) || exitCode != StillActive)
        return false;

      _ = TryReadMemory(handle, out workingSet, out privateCommit);
      ramPercent = ComputeRamPercent(workingSet, totalSystemRamBytes);
      return true;
    }
    finally
    {
      _ = CloseHandle(handle);
    }
  }

  private static bool TryReadMemory(IntPtr processHandle, out ulong workingSet, out ulong privateCommit)
  {
    workingSet = 0;
    privateCommit = 0;
    var memCounters = new PROCESS_MEMORY_COUNTERS_EX
    {
      cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>()
    };

    if (!K32GetProcessMemoryInfo(processHandle, ref memCounters, memCounters.cb))
      return false;

    workingSet = (ulong)memCounters.WorkingSetSize;
    privateCommit = (ulong)memCounters.PrivateUsage;
    return true;
  }

  internal static double ComputeRamPercent(ulong workingSetBytes, ulong totalSystemRamBytes)
  {
    if (totalSystemRamBytes == 0)
      return 0.0;

    return Math.Clamp((double)workingSetBytes / totalSystemRamBytes * 100.0, 0.0, 100.0);
  }

  internal static double ComputeCpuPercent(
      long prevCpu100Ns,
      long currCpu100Ns,
      long prevTimestamp,
      long currTimestamp,
      long timestampFrequency,
      int processorCount)
  {
    if (prevCpu100Ns < 0 || currCpu100Ns < prevCpu100Ns || timestampFrequency <= 0 || processorCount <= 0)
      return 0.0;

    long elapsedTicks = currTimestamp - prevTimestamp;
    if (elapsedTicks <= 0)
      return 0.0;

    double elapsedSeconds = (double)elapsedTicks / timestampFrequency;
    double totalCapacity100Ns = elapsedSeconds * 10_000_000.0 * processorCount;
    if (totalCapacity100Ns <= 0)
      return 0.0;

    long deltaCpu = currCpu100Ns - prevCpu100Ns;
    return Math.Clamp(deltaCpu / totalCapacity100Ns * 100.0, 0.0, 100.0);
  }

  private void InitializeGpuCounters()
  {
    _lastGpuCounterRefreshUtc = DateTime.UtcNow;
    _emptyGpuTicks = 0;

    _pdh.Reset();
    _gpuEngineCounter = IntPtr.Zero;
    _gpuMemoryCounter = IntPtr.Zero;

    if (!_pdh.Open())
      return;

    // Filter strictly in PDH native code to the single attached PID.
    _gpuEngineCounter = _pdh.TryAddEnglishCounter($@"\GPU Engine(pid_{_processId}_*)\Utilization Percentage");
    _gpuMemoryCounter = _pdh.TryAddEnglishCounter($@"\GPU Process Memory(pid_{_processId}_*)\Dedicated Usage");

    if (_gpuEngineCounter != IntPtr.Zero || _gpuMemoryCounter != IntPtr.Zero)
      _ = _pdh.Collect();
  }

  private void HandleEmptyGpuSample()
  {
    if (_gpuRefreshAttempts >= MaxGpuRefreshAttempts)
      return;

    _emptyGpuTicks++;
    if (_emptyGpuTicks >= EmptyGpuTicksBeforeRefresh &&
        DateTime.UtcNow - _lastGpuCounterRefreshUtc >= GpuCounterRefreshCooldown)
    {
      _gpuRefreshAttempts++;
      InitializeGpuCounters();
    }
  }

  private double? ReadProcessGpuUsage()
  {
    if (_gpuEngineCounter == IntPtr.Zero)
      return null;

    _engineScratch.Clear();
    bool hasSample = _pdh.ReadArray(
        _gpuEngineCounter,
        PdhQuerySession.PdhFmtDouble,
        (name, value) => _engineScratch.Add((name, value.doubleValue)),
        skipNonPositiveDoubleNames: true);

    if (!hasSample)
      return null;

    if (_engineScratch.Count == 0)
      return 0.0;

    return GpuMonitor.AggregateGamingEngineUsage(_engineScratch, _primaryGroups, _fallbackGroups) ?? 0.0;
  }

  private bool IsProcessAliveCore()
  {
    if (_processHandle == IntPtr.Zero)
      return false;

    if (_hasSynchronizeAccess)
      return WaitForSingleObject(_processHandle, 0) == WaitTimeout;

    return GetExitCodeProcess(_processHandle, out uint exitCode) && exitCode == StillActive;
  }

  private void PrimeCpuBaseline()
  {
    if (GetProcessTimes(_processHandle, out _, out _, out long kernelTime, out long userTime))
    {
      _prevCpuTime100Ns = kernelTime + userTime;
      _prevTimestamp = Stopwatch.GetTimestamp();
    }
  }

  private double? SampleCpuPercent()
  {
    if (!GetProcessTimes(_processHandle, out _, out _, out long kernelTime, out long userTime))
      return null;

    long currCpu = kernelTime + userTime;
    long currTimestamp = Stopwatch.GetTimestamp();

    double? result = _prevCpuTime100Ns >= 0
        ? ComputeCpuPercent(
            _prevCpuTime100Ns,
            currCpu,
            _prevTimestamp,
            currTimestamp,
            Stopwatch.Frequency,
            _processorCount)
        : null;

    _prevCpuTime100Ns = currCpu;
    _prevTimestamp = currTimestamp;
    return result;
  }

  public void Dispose()
  {
    if (_disposed)
      return;

    _disposed = true;
    _pdh.Dispose();

    if (_processHandle != IntPtr.Zero)
    {
      _ = CloseHandle(_processHandle);
      _processHandle = IntPtr.Zero;
    }
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct PROCESS_MEMORY_COUNTERS_EX
  {
    public uint cb;
    public uint PageFaultCount;
    public UIntPtr PeakWorkingSetSize;
    public UIntPtr WorkingSetSize;
    public UIntPtr QuotaPeakPagedPoolUsage;
    public UIntPtr QuotaPagedPoolUsage;
    public UIntPtr QuotaPeakNonPagedPoolUsage;
    public UIntPtr QuotaNonPagedPoolUsage;
    public UIntPtr PagefileUsage;
    public UIntPtr PeakPagefileUsage;
    public UIntPtr PrivateUsage;
  }

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern IntPtr OpenProcess(
      uint desiredAccess,
      [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
      uint processId);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetExitCodeProcess(IntPtr processHandle, out uint exitCode);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetProcessTimes(
      IntPtr processHandle,
      out long creationTime,
      out long exitTime,
      out long kernelTime,
      out long userTime);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool K32GetProcessMemoryInfo(
      IntPtr processHandle,
      ref PROCESS_MEMORY_COUNTERS_EX counters,
      uint cb);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CloseHandle(IntPtr handle);
}
