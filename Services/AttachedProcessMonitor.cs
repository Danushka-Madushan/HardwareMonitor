using System.Diagnostics;

namespace HardwareMonitor.Services;

public sealed record AttachedProcessSnapshot(
    bool IsAlive,
    double RamUsagePercent,
    ulong WorkingSetBytes,
    ulong PrivateCommitBytes,
    double? GpuUsagePercent,
    ulong? DedicatedVramBytes,
    double? CpuUsagePercent,
    int ProcessCount = 1);

/// <summary>
/// Tracks aggregate RAM, GPU utilization/VRAM, and optional CPU % for an attached
/// application's full process group (tree + same-install service-launched peers)
/// using a single native NtQuerySystemInformation(5) snapshot and PID-filtered PDH counters.
/// </summary>
public sealed class AttachedProcessMonitor : IDisposable
{
  private const int EmptyGpuTicksBeforeRefresh = 3;
  private const int MaxGpuRefreshAttempts = 2;
  private static readonly TimeSpan GpuCounterRefreshCooldown = TimeSpan.FromSeconds(15);

  private readonly int _processId;
  private readonly int _processorCount = Math.Max(1, Environment.ProcessorCount);
  private readonly ProcessTreeReader _treeReader = new();
  private readonly PdhQuerySession _pdh = new();

  private readonly List<ProcessSystemEntry> _entriesScratch = new(256);
  private readonly Dictionary<int, ProcessSystemEntry> _byPidScratch = new(256);
  private readonly Dictionary<int, List<int>> _childrenScratch = new(64);
  private readonly HashSet<int> _visitedRootsScratch = new(16);
  private readonly List<int> _queueScratch = new(32);
  private readonly HashSet<int> _groupPids = new(32);

  private readonly List<(string InstanceName, double Value)> _engineScratch = new();
  private readonly Dictionary<string, double> _primaryGroups = new(StringComparer.OrdinalIgnoreCase);
  private readonly Dictionary<string, double> _fallbackGroups = new(StringComparer.OrdinalIgnoreCase);

  private Dictionary<(int Pid, long CreateTime), long> _prevCpuByPid = new();
  private Dictionary<(int Pid, long CreateTime), long> _currCpuByPid = new();

  private long _anchorCreateTime;
  private bool _anchorFoundAtInit;
  private IntPtr _gpuEngineCounter;
  private IntPtr _gpuMemoryCounter;
  private long _prevTimestamp;
  private int _emptyGpuTicks;
  private int _gpuRefreshAttempts;
  private DateTime _lastGpuCounterRefreshUtc = DateTime.MinValue;
  private bool _disposed;

  public int ProcessId => _processId;

  public AttachedProcessMonitor(int processId)
  {
    _processId = processId;

    if (processId > 0 && TryResolveCurrentGroup(expectedCreateTime: 0, out ProcessSystemEntry anchor))
    {
      _anchorCreateTime = anchor.CreateTime100Ns;
      _anchorFoundAtInit = true;
      CaptureCpuBaselines();
      InitializeGpuCounters();
    }
  }

  public void Prime()
  {
    ObjectDisposedException.ThrowIf(_disposed, this);

    if (!_anchorFoundAtInit)
      return;

    if (TryResolveCurrentGroup(_anchorCreateTime, out _))
      CaptureCpuBaselines();

    if (_pdh.IsOpen && (_gpuEngineCounter != IntPtr.Zero || _gpuMemoryCounter != IntPtr.Zero))
      _ = _pdh.Collect();
  }

  public AttachedProcessSnapshot Read(ulong totalSystemRamBytes)
  {
    ObjectDisposedException.ThrowIf(_disposed, this);

    if (!_anchorFoundAtInit || !TryResolveCurrentGroup(_anchorCreateTime, out _))
      return new AttachedProcessSnapshot(false, 0.0, 0, 0, null, null, null, 0);

    SumGroupMemory(_groupPids, _byPidScratch, out ulong workingSet, out ulong privateCommit);
    double ramPercent = ComputeRamPercent(workingSet, totalSystemRamBytes);
    double? cpuPercent = SampleGroupCpuPercent();

    double? gpuPercent = null;
    ulong? dedicatedVram = null;

    if (_pdh.IsOpen &&
        (_gpuEngineCounter != IntPtr.Zero || _gpuMemoryCounter != IntPtr.Zero) &&
        _pdh.Collect())
    {
      gpuPercent = ReadProcessGroupGpuUsage();
      if (_gpuMemoryCounter != IntPtr.Zero &&
          _pdh.TrySumMatchingPidLargeArray(_gpuMemoryCounter, _groupPids, out ulong vramSum, out bool matchedVram) &&
          matchedVram)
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
        cpuPercent,
        ProcessCount: _groupPids.Count);
  }

  /// <summary>
  /// Samples process aliveness and process-tree memory immediately using one fast
  /// NtQuerySystemInformation(5) pass, avoiding PDH or disk metadata latency on the UI thread.
  /// </summary>
  public static bool TrySampleMemory(
      int processId,
      ulong totalSystemRamBytes,
      out double ramPercent,
      out ulong workingSet,
      out ulong privateCommit)
  {
    return TrySampleMemory(
        processId,
        totalSystemRamBytes,
        out ramPercent,
        out workingSet,
        out privateCommit,
        out _);
  }

  public static bool TrySampleMemory(
      int processId,
      ulong totalSystemRamBytes,
      out double ramPercent,
      out ulong workingSet,
      out ulong privateCommit,
      out int processCount)
  {
    ramPercent = 0.0;
    workingSet = 0;
    privateCommit = 0;
    processCount = 0;

    if (processId <= 0)
      return false;

    using var reader = new ProcessTreeReader();
    var entries = new List<ProcessSystemEntry>(256);
    if (!reader.TryReadProcesses(entries))
      return false;

    var byPid = new Dictionary<int, ProcessSystemEntry>(entries.Count);
    var children = new Dictionary<int, List<int>>(64);
    var visited = new HashSet<int>(16);
    var queue = new List<int>(32);
    var groupPids = new HashSet<int>(32);

    if (!ProcessTreeReader.ResolveAppGroupPids(
            processId,
            expectedAnchorCreateTime: 0,
            entries,
            resolveExeMeta: null,
            byPid,
            children,
            visited,
            queue,
            groupPids,
            out _))
    {
      return false;
    }

    SumGroupMemory(groupPids, byPid, out workingSet, out privateCommit);
    ramPercent = ComputeRamPercent(workingSet, totalSystemRamBytes);
    processCount = groupPids.Count;
    return true;
  }

  internal static void SumGroupMemory(
      IReadOnlySet<int> groupPids,
      IReadOnlyDictionary<int, ProcessSystemEntry> byPid,
      out ulong workingSetBytes,
      out ulong privateCommitBytes)
  {
    workingSetBytes = 0;
    privateCommitBytes = 0;

    foreach (int pid in groupPids)
    {
      if (!byPid.TryGetValue(pid, out ProcessSystemEntry entry))
        continue;

      ulong mem = entry.PrivateWorkingSetBytes > 0
          ? entry.PrivateWorkingSetBytes
          : entry.WorkingSetBytes;
      workingSetBytes += mem;
      privateCommitBytes += entry.PrivateCommitBytes;
    }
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

  private bool TryResolveCurrentGroup(long expectedCreateTime, out ProcessSystemEntry anchorEntry)
  {
    anchorEntry = default;
    if (!_treeReader.TryReadProcesses(_entriesScratch))
      return false;

    return ProcessTreeReader.ResolveAppGroupPids(
        _processId,
        expectedCreateTime,
        _entriesScratch,
        _treeReader.GetOrResolveExeMeta,
        _byPidScratch,
        _childrenScratch,
        _visitedRootsScratch,
        _queueScratch,
        _groupPids,
        out anchorEntry);
  }

  private void CaptureCpuBaselines()
  {
    _prevCpuByPid.Clear();
    foreach (int pid in _groupPids)
    {
      if (_byPidScratch.TryGetValue(pid, out ProcessSystemEntry entry))
        _prevCpuByPid[(entry.ProcessId, entry.CreateTime100Ns)] = entry.CpuTime100Ns;
    }

    _prevTimestamp = Stopwatch.GetTimestamp();
  }

  private double? SampleGroupCpuPercent()
  {
    long currTimestamp = Stopwatch.GetTimestamp();
    long deltaCpu100Ns = 0;
    bool hasAnyPrevCpu = false;

    _currCpuByPid.Clear();
    foreach (int pid in _groupPids)
    {
      if (!_byPidScratch.TryGetValue(pid, out ProcessSystemEntry entry))
        continue;

      var key = (entry.ProcessId, entry.CreateTime100Ns);
      _currCpuByPid[key] = entry.CpuTime100Ns;

      if (_prevCpuByPid.TryGetValue(key, out long prevCpu))
      {
        hasAnyPrevCpu = true;
        if (entry.CpuTime100Ns >= prevCpu)
          deltaCpu100Ns += entry.CpuTime100Ns - prevCpu;
      }
    }

    double? result = hasAnyPrevCpu
        ? ComputeCpuPercent(
            0,
            deltaCpu100Ns,
            _prevTimestamp,
            currTimestamp,
            Stopwatch.Frequency,
            _processorCount)
        : null;

    (_prevCpuByPid, _currCpuByPid) = (_currCpuByPid, _prevCpuByPid);
    _prevTimestamp = currTimestamp;
    return result;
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

    // Query wildcard counters once so dynamically spawned/exited subprocesses track automatically without query rebuilds.
    _gpuEngineCounter = _pdh.TryAddEnglishCounter(@"\GPU Engine(*)\Utilization Percentage");
    _gpuMemoryCounter = _pdh.TryAddEnglishCounter(@"\GPU Process Memory(*)\Dedicated Usage");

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

  private double? ReadProcessGroupGpuUsage()
  {
    if (_gpuEngineCounter == IntPtr.Zero)
      return null;

    _engineScratch.Clear();
    if (!_pdh.ReadMatchingPidDoubles(_gpuEngineCounter, _groupPids, _engineScratch))
      return null;

    if (_engineScratch.Count == 0)
      return 0.0;

    return GpuMonitor.AggregateGamingEngineUsage(_engineScratch, _primaryGroups, _fallbackGroups) ?? 0.0;
  }

  public void Dispose()
  {
    if (_disposed)
      return;

    _disposed = true;
    _pdh.Dispose();
    _treeReader.Dispose();
  }
}
