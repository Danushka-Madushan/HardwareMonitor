using System.Runtime.InteropServices;

namespace HardwareMonitor.Services;

/// <summary>
/// Reads physical RAM utilization along with Windows commit charge and system cache metrics
/// to surface pagefile thrashing and OOM risks before games stutter or crash.
/// </summary>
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

    ulong? perfCommitUsed = null;
    ulong? perfCommitLimit = null;
    ulong? perfSystemCache = null;

    uint cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>();
    if (K32GetPerformanceInfo(out PERFORMANCE_INFORMATION perfInfo, cb))
    {
      ulong pageSize = perfInfo.PageSize;
      if (pageSize > 0)
      {
        perfCommitUsed = checked(perfInfo.CommitTotal * pageSize);
        perfCommitLimit = checked(perfInfo.CommitLimit * pageSize);
        perfSystemCache = checked(perfInfo.SystemCache * pageSize);
      }
    }

    return CreateSnapshot(
        memory.ullTotalPhys,
        memory.ullAvailPhys,
        memory.ullTotalPageFile,
        memory.ullAvailPageFile,
        perfCommitUsed,
        perfCommitLimit,
        perfSystemCache);
  }

  internal static RamSnapshot CreateSnapshot(
      ulong totalPhys,
      ulong availPhys,
      ulong totalPageFile,
      ulong availPageFile,
      ulong? perfCommitUsedBytes,
      ulong? perfCommitLimitBytes,
      ulong? perfSystemCacheBytes)
  {
    ulong clampedAvailPhys = Math.Min(availPhys, totalPhys);
    ulong usedPhys = totalPhys - clampedAvailPhys;
    double physPercent = totalPhys == 0
        ? 0.0
        : Math.Clamp((double)usedPhys / totalPhys * 100.0, 0.0, 100.0);

    ulong commitUsed = perfCommitUsedBytes ??
        (totalPageFile >= availPageFile ? totalPageFile - availPageFile : 0);
    ulong commitLimit = perfCommitLimitBytes ?? totalPageFile;
    double commitPercent = commitLimit == 0
        ? 0.0
        : Math.Clamp((double)commitUsed / commitLimit * 100.0, 0.0, 100.0);

    return new RamSnapshot(
        physPercent,
        usedPhys,
        totalPhys,
        clampedAvailPhys,
        commitUsed,
        commitLimit,
        commitPercent,
        perfSystemCacheBytes ?? 0);
  }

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

  [StructLayout(LayoutKind.Sequential)]
  private struct PERFORMANCE_INFORMATION
  {
    public uint cb;
    public nuint CommitTotal;
    public nuint CommitLimit;
    public nuint CommitPeak;
    public nuint PhysicalTotal;
    public nuint PhysicalAvailable;
    public nuint SystemCache;
    public nuint KernelTotal;
    public nuint KernelPaged;
    public nuint KernelNonpaged;
    public nuint PageSize;
    public uint HandleCount;
    public uint ProcessCount;
    public uint ThreadCount;
  }

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool K32GetPerformanceInfo(
      out PERFORMANCE_INFORMATION pPerformanceInformation,
      uint cb);
}
