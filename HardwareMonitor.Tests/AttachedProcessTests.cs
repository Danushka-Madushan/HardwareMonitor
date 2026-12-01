using System.IO;
using System.Runtime.InteropServices;
using HardwareMonitor.Services;
using HardwareMonitor.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace HardwareMonitor.Tests;

public sealed class AttachedProcessTests(ITestOutputHelper output)
{
  [Fact]
  public void ComputeRamPercent_ClampsBoundsAndHandlesZeroTotal()
  {
    const ulong gb = 1024UL * 1024 * 1024;

    Assert.Equal(25.0, AttachedProcessMonitor.ComputeRamPercent(4 * gb, 16 * gb), precision: 4);
    Assert.Equal(100.0, AttachedProcessMonitor.ComputeRamPercent(32 * gb, 16 * gb), precision: 4);
    Assert.Equal(0.0, AttachedProcessMonitor.ComputeRamPercent(2 * gb, 0));
  }

  [Fact]
  public void ComputeCpuPercent_ComputesValidPercentageAndGuardsDiscontinuities()
  {
    // 4 logical processors over 1.0 second = 40,000,000 intervals of 100ns.
    // 10,000,000 intervals consumed -> 25% total CPU usage.
    double pct = AttachedProcessMonitor.ComputeCpuPercent(
        prevCpu100Ns: 1_000_000,
        currCpu100Ns: 11_000_000,
        prevTimestamp: 10_000_000,
        currTimestamp: 20_000_000,
        timestampFrequency: 10_000_000,
        processorCount: 4);

    Assert.Equal(25.0, pct, precision: 4);
    Assert.Equal(0.0, AttachedProcessMonitor.ComputeCpuPercent(500, 100, 0, 10, 10, 4));
    Assert.Equal(0.0, AttachedProcessMonitor.ComputeCpuPercent(-1, 500, 0, 10, 10, 4));
    Assert.Equal(0.0, AttachedProcessMonitor.ComputeCpuPercent(0, 500, 10, 10, 10, 4));
  }

  [Fact]
  public void ActiveWindowEnumerator_IsValidWindowCandidate_FiltersInvalidEmptySelfAndDuplicates()
  {
    var seen = new HashSet<int> { 42 };

    Assert.False(ActiveWindowEnumerator.IsValidWindowCandidate(0, "Title", seen, selfPid: 100));
    Assert.False(ActiveWindowEnumerator.IsValidWindowCandidate(100, "My Widget", seen, selfPid: 100));
    Assert.False(ActiveWindowEnumerator.IsValidWindowCandidate(42, "Duplicate", seen, selfPid: 100));
    Assert.False(ActiveWindowEnumerator.IsValidWindowCandidate(55, "   ", seen, selfPid: 100));
    Assert.True(ActiveWindowEnumerator.IsValidWindowCandidate(77, "Game Window", seen, selfPid: 100));
  }

  [Fact]
  public void ActiveWindowEnumerator_LiveEnumeration_ExcludesSelfAndFreezesIcons()
  {
    IReadOnlyList<AttachableWindowItem> windows = ActiveWindowEnumerator.EnumerateWindows();

    Assert.DoesNotContain(windows, w => w.ProcessId == Environment.ProcessId);
    foreach (AttachableWindowItem item in windows)
    {
      Assert.False(string.IsNullOrWhiteSpace(item.WindowTitle));
      if (item.Icon is not null)
        Assert.True(item.Icon.IsFrozen);
    }

    output.WriteLine($"Enumerated {windows.Count} active desktop windows.");
  }

  [Fact]
  public void AttachedProcessMonitor_AttachingToCurrentProcess_ReadsWorkingSetAndTransitionsCleanly()
  {
    ulong totalRam = RamMonitor.Read().TotalBytes;
    using var monitor = new AttachedProcessMonitor(Environment.ProcessId);

    AttachedProcessSnapshot first = monitor.Read(totalRam);
    Assert.True(first.IsAlive);
    Assert.True(first.WorkingSetBytes > 0);
    Assert.InRange(first.RamUsagePercent, 0.0, 100.0);

    monitor.Prime();
    Thread.Sleep(50);
    AttachedProcessSnapshot second = monitor.Read(totalRam);
    Assert.True(second.IsAlive);
    Assert.True(second.WorkingSetBytes > 0);
    if (second.GpuUsagePercent.HasValue)
      Assert.InRange(second.GpuUsagePercent.Value, 0.0, 100.0);

    output.WriteLine(
        $"Self PID={Environment.ProcessId}, Group={second.ProcessCount}, RAM={first.WorkingSetBytes / (1024 * 1024)} MB, GPU={second.GpuUsagePercent?.ToString("F1") ?? "null"}%, CPU={second.CpuUsagePercent?.ToString("F1") ?? "null"}%");

    // Probe a running multi-process app (GameLoop/Discord) when present locally for diagnostic verification.
    foreach (string probeName in new[] { "GameLoopEmulator", "GameLoop", "Discord" })
    {
      System.Diagnostics.Process[] candidates = System.Diagnostics.Process.GetProcessesByName(probeName);
      if (candidates.Length == 0)
        continue;

      try
      {
        int probePid = candidates[0].Id;
        using var appMonitor = new AttachedProcessMonitor(probePid);
        AttachedProcessSnapshot appFirst = appMonitor.Read(totalRam);
        Thread.Sleep(250);
        AttachedProcessSnapshot appSecond = appMonitor.Read(totalRam);
        if (appSecond.IsAlive)
        {
          Assert.True(appSecond.WorkingSetBytes > 0);
          output.WriteLine(
              $"SampleApp={probeName} (PID={probePid}): Group={appSecond.ProcessCount} procs, RAM={appSecond.WorkingSetBytes / (1024.0 * 1024.0):F1} MB ({appSecond.RamUsagePercent:F1}%), GPU={appSecond.GpuUsagePercent?.ToString("F1") ?? "null"}%, VRAM={appSecond.DedicatedVramBytes?.ToString() ?? "null"}, CPU={appSecond.CpuUsagePercent?.ToString("F1") ?? "null"}%, Initial Alive={appFirst.IsAlive}");
        }
      }
      finally
      {
        foreach (System.Diagnostics.Process proc in candidates)
          proc.Dispose();
      }

      break;
    }
  }

  [Fact]
  public void TrySampleMemory_SamplesCurrentProcessAndRejectsInvalidPid()
  {
    ulong totalRam = RamMonitor.Read().TotalBytes;
    bool ok = AttachedProcessMonitor.TrySampleMemory(
        Environment.ProcessId,
        totalRam,
        out double ramPercent,
        out ulong workingSet,
        out _);

    Assert.True(ok);
    Assert.True(workingSet > 0);
    Assert.InRange(ramPercent, 0.0, 100.0);

    bool invalid = AttachedProcessMonitor.TrySampleMemory(0, totalRam, out _, out _, out _);
    Assert.False(invalid);
  }

  [Fact]
  public async Task ViewModel_AttachDetachCompactVisibilityAndAutoDetach_WorkCleanly()
  {
    string tempSettings = Path.Combine(
        Path.GetTempPath(),
        $"hm_attach_test_{Guid.NewGuid():N}.json");
    try
    {
      using var vm = new MainViewModel(tempSettings);
      var target = new AttachableWindowItem(
          Environment.ProcessId,
          IntPtr.Zero,
          "Test Game Window",
          "TestGame",
          null,
          null);

      Assert.False(vm.HasAttachedProcess);
      Assert.False(vm.IsCompactAttachedRowVisible);

      await vm.OpenAttachSectionAsync();
      Assert.True(vm.IsAttachOpen);

      vm.AttachToProcess(target);
      Assert.True(vm.HasAttachedProcess);
      Assert.False(vm.IsDrawerOpen);
      Assert.Equal("Test Game Window", vm.AttachedProcessTitle);
      Assert.Equal("TestGame", vm.AttachedCompactName);
      Assert.NotEqual("--", vm.AttachedRamText);

      // Compact toggle exposes Compact Row 2 only when attached.
      if (!vm.IsCompactMode)
        vm.ToggleDisplayMode();
      Assert.True(vm.IsCompactMode);
      Assert.True(vm.IsCompactAttachedRowVisible);

      // Group snapshot displays process count in tooltip when tracking multiple processes.
      vm.ApplyAttachedSnapshot(
          new AttachedProcessSnapshot(true, 10.0, 256 * 1024 * 1024, 512 * 1024 * 1024, 15.0, null, 20.0, ProcessCount: 7),
          target.ProcessId);
      Assert.Contains("(7 processes)", vm.AttachedTooltipText);

      // Exited process snapshot triggers clean automatic detach.
      vm.ApplyAttachedSnapshot(
          new AttachedProcessSnapshot(false, 0.0, 0, 0, null, null, null),
          target.ProcessId);
      Assert.False(vm.HasAttachedProcess);
      Assert.False(vm.IsCompactAttachedRowVisible);
      Assert.Equal(string.Empty, vm.AttachedProcessTitle);
      Assert.Equal("--", vm.AttachedRamText);
    }
    finally
    {
      if (File.Exists(tempSettings))
        File.Delete(tempSettings);
    }
  }

  [Fact]
  public void TryParseInstancePid_ExtractsValidPidWithoutAllocatingAndRejectsMalformedNames()
  {
    static bool Parse(string text, out int pid)
    {
      IntPtr ptr = Marshal.StringToHGlobalUni(text);
      try
      {
        return PdhQuerySession.TryParseInstancePid(ptr, out pid);
      }
      finally
      {
        Marshal.FreeHGlobal(ptr);
      }
    }

    Assert.True(Parse("pid_13756_luid_0x00000000_0x0000EE3B_phys_0_eng_0_engtype_3D", out int pid1));
    Assert.Equal(13756, pid1);

    Assert.True(Parse("PID_42_", out int pid2));
    Assert.Equal(42, pid2);

    Assert.False(Parse("pid_0_luid", out _));
    Assert.False(Parse("pid_abc_luid", out _));
    Assert.False(Parse("eng_0_pid_42", out _));
    Assert.False(Parse("pid_123", out _));
    Assert.False(PdhQuerySession.TryParseInstancePid(IntPtr.Zero, out _));
  }

  [Fact]
  public void ResolveAppGroupPids_ClimbsToAppRootAndExcludesBoundariesAndReusedPids()
  {
    var entries = new ProcessSystemEntry[]
    {
      new(4332, 4200, 1, 100, "explorer.exe", 50_000_000, 80_000_000, 60_000_000, 1000),
      // Code tree under explorer (4332): 9916 -> 13568 -> 12056 (language server)
      new(9916, 4332, 1, 200, "Code.exe", 40_000_000, 60_000_000, 50_000_000, 2000),
      new(13568, 9916, 1, 210, "Code.exe", 200_000_000, 250_000_000, 300_000_000, 5000),
      new(12056, 13568, 1, 220, "Microsoft.CodeAnalysis.LanguageServer.exe", 90_000_000, 100_000_000, 110_000_000, 3000),
      // Unrelated sibling spawned by explorer should NEVER be included.
      new(6000, 4332, 1, 250, "notepad.exe", 10_000_000, 15_000_000, 12_000_000, 100),
      // Recycled PID falsely pointing at 9916 but created earlier than 9916 must be ignored.
      new(7777, 9916, 1, 150, "old.exe", 10_000_000, 10_000_000, 10_000_000, 100),
    };

    var byPid = new Dictionary<int, ProcessSystemEntry>();
    var children = new Dictionary<int, List<int>>();
    var visited = new HashSet<int>();
    var queue = new List<int>();
    var group = new HashSet<int>();

    bool ok = ProcessTreeReader.ResolveAppGroupPids(
        anchorPid: 13568,
        expectedAnchorCreateTime: 210,
        entries,
        resolveExeMeta: null,
        byPid,
        children,
        visited,
        queue,
        group,
        out _);

    Assert.True(ok);
    Assert.Equal(new[] { 9916, 12056, 13568 }, group.OrderBy(x => x));
    Assert.DoesNotContain(4332, group);
    Assert.DoesNotContain(6000, group);
    Assert.DoesNotContain(7777, group);

    AttachedProcessMonitor.SumGroupMemory(group, byPid, out ulong privWsSum, out ulong commitSum);
    Assert.Equal(330_000_000UL, privWsSum);
    Assert.Equal(460_000_000UL, commitSum);
  }

  [Fact]
  public void ResolveAppGroupPids_LinksGameLoopServiceSpawnedPeersWithoutMergingSeparateApps()
  {
    const string gameLoopDir = @"C:\Program Files\Tencent\GameLoop\Application\7.0.176.0";
    const string gameLoopBoxDir = @"C:\Program Files\Tencent\GameLoop\Application\7.0.176.0\GameLoopBox";
    const string systemDir = @"C:\Windows\System32";

    var entries = new ProcessSystemEntry[]
    {
      new(4332, 4000, 1, 100, "explorer.exe", 50_000_000, 80_000_000, 60_000_000, 1000),
      new(11304, 712, 0, 120, "GameLoopService.exe", 2_000_000, 5_000_000, 10_000_000, 300),
      // GameLoop UI + child CefRenderer
      new(13836, 16032, 1, 200, "GameLoop.exe", 16_000_000, 33_000_000, 71_000_000, 700),
      new(12416, 13836, 1, 205, "CefRendererProcess.exe", 3_000_000, 4_000_000, 20_000_000, 200),
      // GameLoopEmulator spawned by Session-0 GameLoopService (11304) -> GLABoxSVC -> GLABoxHeadless
      new(13060, 11304, 1, 300, "GameLoopEmulator.exe", 17_000_000, 36_000_000, 77_000_000, 8000),
      new(15240, 13060, 1, 305, "GLABoxSVC.exe", 2_000_000, 4_000_000, 9_000_000, 500),
      new(13756, 15240, 1, 310, "GLABoxHeadless.exe", 126_000_000, 141_000_000, 1_160_000_000, 95000),
      // Separate Windows Notepad instances in System32 must NOT merge.
      new(8001, 4332, 1, 400, "notepad.exe", 5_000_000, 8_000_000, 6_000_000, 10),
      new(8002, 4332, 1, 410, "notepad.exe", 6_000_000, 9_000_000, 7_000_000, 10),
    };

    static ProcessExeMeta ResolveMeta(ProcessSystemEntry e) => e.ProcessId switch
    {
      13836 => new($@"{gameLoopDir}\GameLoop.exe", gameLoopDir, "GameLoop", e.ImageName),
      12416 => new($@"{gameLoopDir}\CefRendererProcess.exe", gameLoopDir, null, e.ImageName),
      13060 => new($@"{gameLoopDir}\GameLoopEmulator.exe", gameLoopDir, "GameLoop", e.ImageName),
      15240 => new($@"{gameLoopBoxDir}\GLABoxSVC.exe", gameLoopBoxDir, "Oracle VM VirtualBox", e.ImageName),
      13756 => new($@"{gameLoopBoxDir}\GLABoxHeadless.exe", gameLoopBoxDir, "Oracle VM VirtualBox", e.ImageName),
      8001 or 8002 => new($@"{systemDir}\notepad.exe", systemDir, "Microsoft® Windows® Operating System", e.ImageName),
      _ => new(null, null, null, e.ImageName)
    };

    var byPid = new Dictionary<int, ProcessSystemEntry>();
    var children = new Dictionary<int, List<int>>();
    var visited = new HashSet<int>();
    var queue = new List<int>();
    var group = new HashSet<int>();

    // Attaching to GameLoop.exe (13836) pulls in GameLoopEmulator (13060) + GLABoxHeadless (13756) + CefRenderer (12416).
    Assert.True(ProcessTreeReader.ResolveAppGroupPids(
        13836, 0, entries, ResolveMeta, byPid, children, visited, queue, group, out _));
    Assert.Equal(new[] { 12416, 13060, 13756, 13836, 15240 }, group.OrderBy(x => x));
    Assert.DoesNotContain(11304, group);

    // Attaching from the emulator window (13060) resolves the exact same group symmetrically.
    Assert.True(ProcessTreeReader.ResolveAppGroupPids(
        13060, 0, entries, ResolveMeta, byPid, children, visited, queue, group, out _));
    Assert.Equal(new[] { 12416, 13060, 13756, 13836, 15240 }, group.OrderBy(x => x));

    // Separate Notepad instances stay independent.
    Assert.True(ProcessTreeReader.ResolveAppGroupPids(
        8001, 0, entries, ResolveMeta, byPid, children, visited, queue, group, out _));
    Assert.Equal(new[] { 8001 }, group.OrderBy(x => x));
  }
}
