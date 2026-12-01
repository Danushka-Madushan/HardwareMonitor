using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace HardwareMonitor.Services;

internal readonly record struct ProcessSystemEntry(
    int ProcessId,
    int ParentProcessId,
    uint SessionId,
    long CreateTime100Ns,
    string ImageName,
    ulong PrivateWorkingSetBytes,
    ulong WorkingSetBytes,
    ulong PrivateCommitBytes,
    long CpuTime100Ns);

internal readonly record struct ProcessExeMeta(
    string? ExecutablePath,
    string? InstallDirectory,
    string? ProductName,
    string ImageName);

/// <summary>
/// Captures Task Manager-aligned per-process resource snapshots in one native
/// NtQuerySystemInformation(5) syscall and resolves related app subprocesses/siblings
/// (trees plus same-install-folder service-launched peers like GameLoop/emulators).
/// </summary>
internal sealed class ProcessTreeReader : IDisposable
{
  private const int SystemProcessInformationClass = 5;
  private const uint StatusInfoLengthMismatch = 0xC0000004;
  private const uint ProcessQueryLimitedInformation = 0x1000;

  // Parent processes where climbing up to find the "App Root" must stop
  // unless the child uses the exact same executable image (e.g., Code.exe -> Code.exe).
  private static readonly HashSet<string> BoundaryParentNames = new(StringComparer.OrdinalIgnoreCase)
  {
    "System",
    "Idle",
    "smss.exe",
    "csrss.exe",
    "wininit.exe",
    "winlogon.exe",
    "services.exe",
    "svchost.exe",
    "lsass.exe",
    "lsm.exe",
    "userinit.exe",
    "explorer.exe",
    "sihost.exe",
    "taskhostw.exe",
    "RuntimeBroker.exe",
    "ApplicationFrameHost.exe",
    "dwm.exe",
    "fontdrvhost.exe",
    "WmiPrvSE.exe",
    "dllhost.exe",
    "mmc.exe",
    "Taskmgr.exe",
    "SearchHost.exe",
    "StartMenuExperienceHost.exe",
    "ShellExperienceHost.exe",
    "conhost.exe",
    "OpenConsole.exe",
    "WindowsTerminal.exe",
    "cmd.exe",
    "powershell.exe",
    "pwsh.exe",
    "bash.exe",
    "sh.exe",
    "wsl.exe",
    "mintty.exe",
    "dotnet.exe",
    "python.exe",
    "pythonw.exe",
    "py.exe",
    "node.exe",
    "java.exe",
    "javaw.exe",
    "devenv.exe",
    "Code.exe",
    "rider64.exe",
    "idea64.exe",
    "clion64.exe",
    "pycharm64.exe",
    "steam.exe",
    "steamwebhelper.exe",
    "steamservice.exe",
    "EpicGamesLauncher.exe",
    "EpicWebHelper.exe",
    "Battle.net.exe",
    "EADesktop.exe",
    "Origin.exe",
    "upc.exe",
    "UbisoftConnect.exe",
    "GalaxyClient.exe",
    "RiotClientServices.exe",
    "RiotClientUx.exe",
    "XboxPcApp.exe",
    "gamingservices.exe"
  };

  private static readonly string WindowsDirPrefix = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
  private static readonly string ProgramFilesDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
  private static readonly string ProgramFilesX86Dir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
  private static readonly string CommonProgramFilesDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles));
  private static readonly string UserProfileDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
  private static readonly string LocalAppDataDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
  private static readonly string AppDataDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
  private static readonly string DesktopDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
  private static readonly string DocumentsDir = NormalizeDir(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
  private static readonly string TempDir = NormalizeDir(Path.GetTempPath());
  private static readonly string DownloadsDir = string.IsNullOrEmpty(UserProfileDir) ? string.Empty : Path.Combine(UserProfileDir, "Downloads");

  private readonly Dictionary<(int Pid, long CreateTime), string> _imageNameCache = new();
  private readonly Dictionary<(int Pid, long CreateTime), ProcessExeMeta> _exeMetaCache = new();
  private readonly Dictionary<string, string?> _productNameByPath = new(StringComparer.OrdinalIgnoreCase);
  private readonly HashSet<(int Pid, long CreateTime)> _liveKeysScratch = new();
  private readonly List<(int Pid, long CreateTime)> _pruneKeysScratch = new();

  private IntPtr _buffer;
  private int _bufferSize;
  private bool _disposed;

  public bool TryReadProcesses(List<ProcessSystemEntry> destination)
  {
    ObjectDisposedException.ThrowIf(_disposed, this);

    destination.Clear();
    _liveKeysScratch.Clear();

    if (_buffer == IntPtr.Zero)
    {
      _bufferSize = 512 * 1024;
      _buffer = Marshal.AllocHGlobal(_bufferSize);
      if (_buffer == IntPtr.Zero)
        return false;
    }

    uint status;
    while (true)
    {
      status = unchecked((uint)NtQuerySystemInformation(
          SystemProcessInformationClass,
          _buffer,
          _bufferSize,
          out int requiredSize));

      if (status == 0)
        break;

      if (status != StatusInfoLengthMismatch)
        return false;

      int nextSize = Math.Max(requiredSize + 65536, _bufferSize * 2);
      IntPtr nextBuffer = Marshal.ReAllocHGlobal(_buffer, (IntPtr)nextSize);
      if (nextBuffer == IntPtr.Zero)
        return false;

      _buffer = nextBuffer;
      _bufferSize = nextSize;
    }

    IntPtr ptr = _buffer;
    while (true)
    {
      var info = Marshal.PtrToStructure<SYSTEM_PROCESS_INFORMATION>(ptr);
      int pid = unchecked((int)info.UniqueProcessId.ToInt64());
      int ppid = unchecked((int)info.InheritedFromUniqueProcessId.ToInt64());
      var key = (pid, info.CreateTime);
      _liveKeysScratch.Add(key);

      if (!_imageNameCache.TryGetValue(key, out string? imageName))
      {
        imageName = info.ImageName.Buffer != IntPtr.Zero && info.ImageName.Length > 0
            ? Marshal.PtrToStringUni(info.ImageName.Buffer, info.ImageName.Length / 2) ?? string.Empty
            : string.Empty;
        _imageNameCache[key] = imageName;
      }

      ulong privateWs = info.WorkingSetPrivateSize > 0 ? (ulong)info.WorkingSetPrivateSize : 0;
      ulong workingSet = (ulong)info.WorkingSetSize;
      ulong commit = (ulong)info.PrivatePageCount;
      long cpu100Ns = info.KernelTime + info.UserTime;

      destination.Add(new ProcessSystemEntry(
          pid,
          ppid,
          info.SessionId,
          info.CreateTime,
          imageName,
          privateWs,
          workingSet,
          commit,
          cpu100Ns));

      if (info.NextEntryOffset == 0)
        break;

      ptr = IntPtr.Add(ptr, checked((int)info.NextEntryOffset));
    }

    PruneDeadCacheEntries(_imageNameCache);
    PruneDeadCacheEntries(_exeMetaCache);
    return true;
  }

  public ProcessExeMeta GetOrResolveExeMeta(ProcessSystemEntry entry)
  {
    var key = (entry.ProcessId, entry.CreateTime100Ns);
    if (_exeMetaCache.TryGetValue(key, out ProcessExeMeta cached))
      return cached;

    string? exePath = TryQueryProcessExePath(entry.ProcessId);
    string? installDir = !string.IsNullOrWhiteSpace(exePath)
        ? NormalizeDir(Path.GetDirectoryName(exePath))
        : null;

    string? productName = null;
    if (!string.IsNullOrWhiteSpace(exePath))
    {
      if (!_productNameByPath.TryGetValue(exePath, out productName))
      {
        try
        {
          productName = FileVersionInfo.GetVersionInfo(exePath).ProductName?.Trim();
          if (string.IsNullOrWhiteSpace(productName))
            productName = null;
        }
        catch
        {
          productName = null;
        }

        if (_productNameByPath.Count >= 256)
          _productNameByPath.Clear();

        _productNameByPath[exePath] = productName;
      }
    }

    var meta = new ProcessExeMeta(exePath, installDir, productName, entry.ImageName);
    _exeMetaCache[key] = meta;
    return meta;
  }

  /// <summary>
  /// Resolves the anchor process's full application group into <paramref name="groupPids"/>:
  /// climbs to the app root (stopping before shells/OS/launchers unless same EXE), checks
  /// dedicated same-app-folder peer processes (e.g., Windows service-launched emulators like GameLoop),
  /// and walks all live descendants with PID-reuse protection via creation timestamps.
  /// </summary>
  internal static bool ResolveAppGroupPids(
      int anchorPid,
      long expectedAnchorCreateTime,
      IReadOnlyList<ProcessSystemEntry> entries,
      Func<ProcessSystemEntry, ProcessExeMeta>? resolveExeMeta,
      Dictionary<int, ProcessSystemEntry> byPidScratch,
      Dictionary<int, List<int>> childrenScratch,
      HashSet<int> visitedRootsScratch,
      List<int> queueScratch,
      HashSet<int> groupPids,
      out ProcessSystemEntry anchorEntry)
  {
    anchorEntry = default;
    byPidScratch.Clear();
    childrenScratch.Clear();
    visitedRootsScratch.Clear();
    queueScratch.Clear();
    groupPids.Clear();

    for (int i = 0; i < entries.Count; i++)
    {
      ProcessSystemEntry entry = entries[i];
      if (entry.ProcessId > 0)
        byPidScratch[entry.ProcessId] = entry;
    }

    if (!byPidScratch.TryGetValue(anchorPid, out anchorEntry))
      return false;

    if (expectedAnchorCreateTime > 0 && anchorEntry.CreateTime100Ns != expectedAnchorCreateTime)
      return false;

    uint anchorSessionId = anchorEntry.SessionId;

    // Build parent -> valid same-session children adjacency list once per snapshot.
    for (int i = 0; i < entries.Count; i++)
    {
      ProcessSystemEntry entry = entries[i];
      if (entry.ProcessId <= 0 || entry.ParentProcessId <= 4 || entry.SessionId != anchorSessionId)
        continue;

      if (!byPidScratch.TryGetValue(entry.ParentProcessId, out ProcessSystemEntry parent))
        continue;

      if (parent.SessionId != anchorSessionId || entry.CreateTime100Ns < parent.CreateTime100Ns)
        continue;

      if (!childrenScratch.TryGetValue(parent.ProcessId, out List<int>? childList))
      {
        childList = new List<int>(4);
        childrenScratch[parent.ProcessId] = childList;
      }

      childList.Add(entry.ProcessId);
    }

    // Step 1: Climb from the selected window PID to its top-level App Root.
    int rootPid = FindAppRootPid(anchorEntry, byPidScratch, visitedRootsScratch);
    ProcessSystemEntry rootEntry = byPidScratch[rootPid];

    queueScratch.Add(rootPid);
    groupPids.Add(rootPid);

    // Step 2: Optionally link dedicated same-app-folder peer roots (handles apps whose main UI
    // communicates over IPC with a Windows service that spawns the emulator/game engine, e.g., GameLoop).
    if (resolveExeMeta is not null && !IsBoundaryProcess(rootEntry.ImageName))
    {
      ProcessExeMeta rootMeta = resolveExeMeta(rootEntry);
      if (IsDedicatedAppDirectory(rootMeta.InstallDirectory))
      {
        for (int i = 0; i < entries.Count; i++)
        {
          ProcessSystemEntry candidate = entries[i];
          if (candidate.ProcessId <= 0 ||
              candidate.ProcessId == rootPid ||
              candidate.SessionId != anchorSessionId ||
              groupPids.Contains(candidate.ProcessId) ||
              IsBoundaryProcess(candidate.ImageName))
          {
            continue;
          }

          int candidateRootPid = FindAppRootPid(candidate, byPidScratch, visitedRootsScratch);
          ProcessSystemEntry candidateRoot = byPidScratch[candidateRootPid];
          if (candidateRoot.ProcessId == rootPid ||
              groupPids.Contains(candidateRoot.ProcessId) ||
              IsBoundaryProcess(candidateRoot.ImageName))
          {
            continue;
          }

          ProcessExeMeta candidateMeta = resolveExeMeta(candidateRoot);
          if (!string.Equals(candidateMeta.InstallDirectory, rootMeta.InstallDirectory, StringComparison.OrdinalIgnoreCase))
            continue;

          bool differentExecutable = !string.Equals(candidateRoot.ImageName, rootEntry.ImageName, StringComparison.OrdinalIgnoreCase);
          bool sameProduct = !string.IsNullOrWhiteSpace(rootMeta.ProductName) &&
                             rootMeta.ProductName.Length >= 3 &&
                             string.Equals(rootMeta.ProductName, candidateMeta.ProductName, StringComparison.OrdinalIgnoreCase);
          bool orphanedOrServiceParent = !IsSameSessionLiveParent(candidateRoot, byPidScratch);

          if ((sameProduct && (differentExecutable || orphanedOrServiceParent)) ||
              (differentExecutable && orphanedOrServiceParent))
          {
            groupPids.Add(candidateRoot.ProcessId);
            queueScratch.Add(candidateRoot.ProcessId);
          }
        }
      }
    }

    // Step 3: BFS down from all roots to capture renderers, GPU workers, headless VMs, helpers, etc.
    for (int i = 0; i < queueScratch.Count; i++)
    {
      int currentPid = queueScratch[i];
      if (!childrenScratch.TryGetValue(currentPid, out List<int>? children))
        continue;

      for (int c = 0; c < children.Count; c++)
      {
        int childPid = children[c];
        if (groupPids.Add(childPid))
          queueScratch.Add(childPid);
      }
    }

    return true;
  }

  private static int FindAppRootPid(
      ProcessSystemEntry startEntry,
      Dictionary<int, ProcessSystemEntry> byPid,
      HashSet<int> visited)
  {
    visited.Clear();
    ProcessSystemEntry current = startEntry;
    visited.Add(current.ProcessId);

    for (int depth = 0; depth < 32; depth++)
    {
      int ppid = current.ParentProcessId;
      if (ppid <= 4 || visited.Contains(ppid))
        break;

      if (!byPid.TryGetValue(ppid, out ProcessSystemEntry parent))
        break;

      if (parent.SessionId != current.SessionId || parent.CreateTime100Ns > current.CreateTime100Ns)
        break;

      // Climb through same-EXE brokers (e.g., Code.exe -> Code.exe, WindowsTerminal.exe -> WindowsTerminal.exe),
      // but stop before climbing into OS/shell/terminal/IDE/launcher hosts from a different app.
      bool sameImage = string.Equals(parent.ImageName, current.ImageName, StringComparison.OrdinalIgnoreCase);
      if (!sameImage && IsBoundaryProcess(parent.ImageName))
        break;

      visited.Add(ppid);
      current = parent;
    }

    return current.ProcessId;
  }

  private static bool IsSameSessionLiveParent(
      ProcessSystemEntry entry,
      Dictionary<int, ProcessSystemEntry> byPid)
  {
    return entry.ParentProcessId > 4 &&
           byPid.TryGetValue(entry.ParentProcessId, out ProcessSystemEntry parent) &&
           parent.SessionId == entry.SessionId &&
           parent.CreateTime100Ns <= entry.CreateTime100Ns;
  }

  internal static bool IsBoundaryProcess(string? imageName)
  {
    if (string.IsNullOrWhiteSpace(imageName))
      return false;

    return BoundaryParentNames.Contains(imageName);
  }

  internal static bool IsDedicatedAppDirectory(string? dir)
  {
    if (string.IsNullOrWhiteSpace(dir))
      return false;

    string normalized = NormalizeDir(dir);
    if (string.IsNullOrEmpty(normalized))
      return false;

    if (!string.IsNullOrEmpty(WindowsDirPrefix) &&
        normalized.StartsWith(WindowsDirPrefix, StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    if (IsExactDir(normalized, ProgramFilesDir) ||
        IsExactDir(normalized, ProgramFilesX86Dir) ||
        IsExactDir(normalized, CommonProgramFilesDir) ||
        IsExactDir(normalized, UserProfileDir) ||
        IsExactDir(normalized, LocalAppDataDir) ||
        IsExactDir(normalized, AppDataDir) ||
        IsExactDir(normalized, DesktopDir) ||
        IsExactDir(normalized, DocumentsDir) ||
        IsExactDir(normalized, DownloadsDir) ||
        (!string.IsNullOrEmpty(TempDir) && normalized.StartsWith(TempDir, StringComparison.OrdinalIgnoreCase)))
    {
      return false;
    }

    if (normalized.Contains(@"\WindowsApps", StringComparison.OrdinalIgnoreCase))
      return false;

    // Require at least two directory segments beneath drive root (e.g., C:\Vendor\App or Program Files\App).
    int slashCount = 0;
    for (int i = 0; i < normalized.Length; i++)
    {
      if (normalized[i] == Path.DirectorySeparatorChar)
        slashCount++;
    }

    return slashCount >= 2;
  }

  private static bool IsExactDir(string a, string b)
  {
    return !string.IsNullOrEmpty(b) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
  }

  private static string NormalizeDir(string? path)
  {
    if (string.IsNullOrWhiteSpace(path))
      return string.Empty;

    try
    {
      return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    catch
    {
      return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
  }

  private void PruneDeadCacheEntries<T>(Dictionary<(int Pid, long CreateTime), T> cache)
  {
    if (cache.Count <= _liveKeysScratch.Count + 16)
      return;

    _pruneKeysScratch.Clear();
    foreach ((int Pid, long CreateTime) key in cache.Keys)
    {
      if (!_liveKeysScratch.Contains(key))
        _pruneKeysScratch.Add(key);
    }

    for (int i = 0; i < _pruneKeysScratch.Count; i++)
      cache.Remove(_pruneKeysScratch[i]);
  }

  private static string? TryQueryProcessExePath(int pid)
  {
    IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
    if (handle == IntPtr.Zero)
      return null;

    char[] buffer = System.Buffers.ArrayPool<char>.Shared.Rent(1024);
    try
    {
      uint size = (uint)buffer.Length;
      return QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0
          ? new string(buffer, 0, (int)size)
          : null;
    }
    finally
    {
      System.Buffers.ArrayPool<char>.Shared.Return(buffer);
      _ = CloseHandle(handle);
    }
  }

  public void Dispose()
  {
    if (_disposed)
      return;

    _disposed = true;
    if (_buffer != IntPtr.Zero)
    {
      Marshal.FreeHGlobal(_buffer);
      _buffer = IntPtr.Zero;
      _bufferSize = 0;
    }
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct UNICODE_STRING
  {
    public ushort Length;
    public ushort MaximumLength;
    public IntPtr Buffer;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct SYSTEM_PROCESS_INFORMATION
  {
    public uint NextEntryOffset;
    public uint NumberOfThreads;
    public long WorkingSetPrivateSize;
    public uint HardFaultCount;
    public uint NumberOfThreadsHighWatermark;
    public ulong CycleTime;
    public long CreateTime;
    public long UserTime;
    public long KernelTime;
    public UNICODE_STRING ImageName;
    public int BasePriority;
    public IntPtr UniqueProcessId;
    public IntPtr InheritedFromUniqueProcessId;
    public uint HandleCount;
    public uint SessionId;
    public UIntPtr UniqueProcessKey;
    public UIntPtr PeakVirtualSize;
    public UIntPtr VirtualSize;
    public uint PageFaultCount;
    public UIntPtr PeakWorkingSetSize;
    public UIntPtr WorkingSetSize;
    public UIntPtr QuotaPeakPagedPoolUsage;
    public UIntPtr QuotaPagedPoolUsage;
    public UIntPtr QuotaPeakNonPagedPoolUsage;
    public UIntPtr QuotaNonPagedPoolUsage;
    public UIntPtr PagefileUsage;
    public UIntPtr PeakPagefileUsage;
    public UIntPtr PrivatePageCount;
  }

  [DllImport("ntdll.dll")]
  private static extern int NtQuerySystemInformation(
      int systemInformationClass,
      IntPtr systemInformation,
      int systemInformationLength,
      out int returnLength);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern IntPtr OpenProcess(
      uint desiredAccess,
      [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
      uint processId);

  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool QueryFullProcessImageNameW(
      IntPtr processHandle,
      uint flags,
      [Out] char[] exeName,
      ref uint size);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CloseHandle(IntPtr handle);
}
