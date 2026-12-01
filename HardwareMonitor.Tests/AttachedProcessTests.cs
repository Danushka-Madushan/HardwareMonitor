using System.IO;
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
        $"Self PID={Environment.ProcessId}, RAM={first.WorkingSetBytes / (1024 * 1024)} MB, GPU={second.GpuUsagePercent?.ToString("F1") ?? "null"}%, CPU={second.CpuUsagePercent?.ToString("F1") ?? "null"}%");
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
}
