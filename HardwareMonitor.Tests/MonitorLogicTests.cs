using HardwareMonitor.Services;
using HardwareMonitor.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace HardwareMonitor.Tests;

public sealed class MonitorLogicTests(ITestOutputHelper output)
{
  [Fact]
  public void CpuComputeBusyPercent_ValidDeltas_ComputesExpectedPercentage()
  {
    // totalDelta = (1500 - 1000) + (500 - 200) = 800; idleDelta = 1200 - 1000 = 200; busy = 600 -> 75%
    double pct = CpuMonitor.ComputeBusyPercent(
        prevIdle: 1000, prevKernel: 1000, prevUser: 200,
        currIdle: 1200, currKernel: 1500, currUser: 500);

    Assert.Equal(75.0, pct, precision: 4);
  }

  [Fact]
  public void CpuComputeBusyPercent_CounterUnderflowOnSleepResume_ReturnsZeroInsteadOfSpike()
  {
    double pct = CpuMonitor.ComputeBusyPercent(
        prevIdle: 5000, prevKernel: 9000, prevUser: 2000,
        currIdle: 1000, currKernel: 2000, currUser: 500);

    Assert.Equal(0.0, pct);
  }

  [Fact]
  public void CpuComputeThreadStats_DetectsSingleThreadBottleneckWhileAverageIsLow()
  {
    CpuMonitor.CpuThreadTimes[] prev =
    [
      new(1000, 1000, 0),
      new(1000, 1000, 0),
      new(1000, 1000, 0),
      new(1000, 1000, 0),
    ];

    CpuMonitor.CpuThreadTimes[] curr =
    [
      new(1000, 1500, 500), // 100% busy
      new(2000, 2000, 0),   // 0% busy
      new(2000, 2000, 0),   // 0% busy
      new(2000, 2000, 0),   // 0% busy
    ];

    (double avg, double peak) = CpuMonitor.ComputeThreadStats(prev, curr);

    Assert.Equal(25.0, avg, precision: 4);
    Assert.Equal(100.0, peak, precision: 4);
  }

  [Fact]
  public void CpuComputeEffectiveClockGhz_AppliesTurboPerformanceScaling()
  {
    double? ghz = CpuMonitor.ComputeEffectiveClockGhz(baseMaxMhz: 3101, performancePercent: 117.65);

    Assert.NotNull(ghz);
    Assert.Equal(3.6483, ghz.Value, precision: 3);
    Assert.Null(CpuMonitor.ComputeEffectiveClockGhz(0, 100.0));
    Assert.Null(CpuMonitor.ComputeEffectiveClockGhz(3100, -5.0));
  }

  [Fact]
  public void GpuFormatLuidToken_FormatsLowercaseHexMatchingPdhInstances()
  {
    string token = GpuMonitor.FormatLuidToken(0, 0x0000F2CC);
    Assert.Equal("luid_0x00000000_0x0000f2cc", token);
  }

  [Theory]
  [InlineData("pid_1276_luid_0x00000000_0x0000f2cc_phys_0_eng_0_engtype_3d", "luid_0x00000000_0x0000f2cc_phys_0_eng_0_engtype_3d", "3d", true)]
  [InlineData("pid_1276_luid_0x00000000_0x0000f2cc_phys_0_eng_1_engtype_compute_0", "luid_0x00000000_0x0000f2cc_phys_0_eng_1_engtype_compute_0", "compute_0", true)]
  [InlineData("pid_1276_luid_0x00000000_0x0000f2cc_phys_0_eng_9_engtype_vr", "luid_0x00000000_0x0000f2cc_phys_0_eng_9_engtype_vr", "vr", true)]
  [InlineData("pid_1276_luid_0x00000000_0x0000f2cc_phys_0_eng_3_engtype_videodecode", "luid_0x00000000_0x0000f2cc_phys_0_eng_3_engtype_videodecode", "videodecode", false)]
  [InlineData("pid_1276_luid_0x00000000_0x0000fe35_phys_0_eng_5_engtype_", "luid_0x00000000_0x0000fe35_phys_0_eng_5_engtype_", "", false)]
  public void GpuInstanceParsing_ExtractsGroupKeyAndClassifiesEngine(
      string instanceName,
      string expectedGroupKey,
      string expectedEngineType,
      bool expectedIsGaming)
  {
    ReadOnlySpan<char> stripped = GpuMonitor.StripPidPrefix(instanceName.AsSpan());
    ReadOnlySpan<char> engineType = GpuMonitor.ExtractEngineType(stripped);

    Assert.Equal(expectedGroupKey, stripped.ToString());
    Assert.Equal(expectedEngineType, engineType.ToString());
    Assert.Equal(expectedIsGaming, GpuMonitor.IsGamingEngineType(engineType));
  }

  [Fact]
  public void GpuAggregateGamingEngineUsage_IgnoresVideoDecodeEncodeAndCopyNoise()
  {
    var samples = new List<(string InstanceName, double Value)>
    {
      ("pid_100_luid_0x00000000_0x0000f2cc_phys_0_eng_0_engtype_3D", 32.5),
      ("pid_200_luid_0x00000000_0x0000f2cc_phys_0_eng_0_engtype_3D", 12.5),
      ("pid_300_luid_0x00000000_0x0000f2cc_phys_0_eng_1_engtype_Compute_0", 28.0),
      ("pid_400_luid_0x00000000_0x0000f2cc_phys_0_eng_3_engtype_VideoDecode", 94.0),
      ("pid_400_luid_0x00000000_0x0000f2cc_phys_0_eng_7_engtype_VideoEncode", 88.0),
      ("pid_500_luid_0x00000000_0x0000f2cc_phys_0_eng_6_engtype_Copy", 77.0),
    };

    double? usage = GpuMonitor.AggregateGamingEngineUsage(samples);

    Assert.NotNull(usage);
    Assert.Equal(45.0, usage.Value, precision: 4);
  }

  [Fact]
  public void GpuAggregateGamingEngineUsage_ClampsOver100AndIgnoresInvalidSamples()
  {
    var samples = new List<(string InstanceName, double Value)>
    {
      ("pid_100_luid_0x00000000_0x0000f2cc_phys_0_eng_0_engtype_3D", 65.0),
      ("pid_200_luid_0x00000000_0x0000f2cc_phys_0_eng_0_engtype_3D", 45.0),
      ("pid_300_luid_0x00000000_0x0000f2cc_phys_0_eng_1_engtype_Compute_0", double.NaN),
      ("pid_400_luid_0x00000000_0x0000f2cc_phys_0_eng_1_engtype_Compute_0", -1.0),
    };

    double? usage = GpuMonitor.AggregateGamingEngineUsage(samples);

    Assert.Equal(100.0, usage);
  }

  [Fact]
  public void GpuSelectBestGamingAdapter_StrictlyPrefersDiscreteOverIntegratedAndSkipsSoftware()
  {
    var candidates = new List<GpuMonitor.GpuAdapterInfo>
    {
      new("Microsoft Basic Render Driver", 0, 0xFD94, 0, 12_000_000_000, IsIntegrated: false, IsSoftware: true, IsComputeOnly: false),
      new("Intel(R) HD Graphics 4600", 0, 0xFE35, 117_964_800, 2_147_483_648, IsIntegrated: true, IsSoftware: false, IsComputeOnly: false),
      new("NVIDIA GeForce GTX 660", 0, 0xF2CC, 2_095_448_064, 12_817_764_352, IsIntegrated: false, IsSoftware: false, IsComputeOnly: false),
    };

    var selectedPref = GpuMonitor.SelectBestGamingAdapter(candidates, orderedByPreference: true);
    var selectedLegacy = GpuMonitor.SelectBestGamingAdapter(candidates, orderedByPreference: false);

    Assert.NotNull(selectedPref);
    Assert.NotNull(selectedLegacy);
    Assert.Equal("NVIDIA GeForce GTX 660", selectedPref.Name);
    Assert.Equal("NVIDIA GeForce GTX 660", selectedLegacy.Name);
  }

  [Fact]
  public void GpuSelectBestGamingAdapter_FallsBackToIntegratedWhenNoDiscreteExists()
  {
    var candidates = new List<GpuMonitor.GpuAdapterInfo>
    {
      new("AMD Radeon(TM) Graphics", 0, 0x1111, 536_870_912, 16_000_000_000, IsIntegrated: true, IsSoftware: false, IsComputeOnly: false),
      new("Microsoft Basic Render Driver", 0, 0x2222, 0, 16_000_000_000, IsIntegrated: false, IsSoftware: true, IsComputeOnly: false),
    };

    var selected = GpuMonitor.SelectBestGamingAdapter(candidates, orderedByPreference: true);

    Assert.NotNull(selected);
    Assert.True(selected.IsIntegrated);
    Assert.Equal("AMD Radeon(TM) Graphics", selected.Name);
  }

  [Fact]
  public void RamCreateSnapshot_ComputesPhysicalAndCommitMetricsAccurately()
  {
    const ulong gb = 1024UL * 1024 * 1024;
    RamSnapshot snap = RamMonitor.CreateSnapshot(
        totalPhys: 16 * gb,
        availPhys: 6 * gb,
        totalPageFile: 24 * gb,
        availPageFile: 12 * gb,
        perfCommitUsedBytes: 12 * gb,
        perfCommitLimitBytes: 24 * gb,
        perfSystemCacheBytes: 3 * gb);

    Assert.Equal(10 * gb, snap.UsedBytes);
    Assert.Equal(62.5, snap.UsagePercent, precision: 4);
    Assert.Equal(50.0, snap.CommitPercent, precision: 4);
    Assert.Equal(3 * gb, snap.SystemCacheBytes);
  }

  [Theory]
  [InlineData("NVIDIA GeForce GTX 660", "NVIDIA GeForce GTX 660")]
  [InlineData("NVIDIA GeForce RTX 4070 SUPER", "NVIDIA GeForce RTX 4070 SUPER")]
  [InlineData("AMD Radeon(TM) RX 7800 XT", "AMD Radeon RX 7800 XT")]
  [InlineData("Intel(R) Arc(TM) A770 Graphics", "Intel Arc A770 Graphics")]
  [InlineData(null, "GPU USAGE")]
  public void ViewModelFormatGpuHeaderName_PreservesBrandAndCleansTrademarks(string? raw, string expected)
  {
    Assert.Equal(expected, MainViewModel.FormatGpuHeaderName(raw));
  }

  [Fact]
  public void ViewModelFormattingHelpers_HandleUnitsAndBounds()
  {
    const ulong mb = 1024UL * 1024;
    const ulong gb = mb * 1024;

    Assert.Equal("N/A", MainViewModel.FormatMemory(null));
    Assert.Equal("0 MB", MainViewModel.FormatMemory(0));
    Assert.Equal("5.5 MB", MainViewModel.FormatMemory(5 * mb + mb / 2));
    Assert.Equal("337 MB", MainViewModel.FormatMemory(337 * mb));
    Assert.Equal("1.95 GB", MainViewModel.FormatMemory(2095448064));
    Assert.Equal("4.00 / 8.00 GB", MainViewModel.FormatCompactMemoryPair(4 * gb, 8 * gb));
    Assert.Equal("337 MB / 1.95 GB", MainViewModel.FormatCompactMemoryPair(337 * mb, 2095448064));
    Assert.Equal("100.0%", MainViewModel.FormatPercent(120.5));
    Assert.Equal("N/A", MainViewModel.FormatPercent(null));
  }

  [Fact]
  public void LiveMonitors_PrimedSampling_ProducesValidTelemetry()
  {
    using var cpuMonitor = new CpuMonitor();
    using var gpuMonitor = new GpuMonitor();

    Thread.Sleep(300);

    CpuSnapshot cpu = cpuMonitor.Read();
    GpuSnapshot gpu = gpuMonitor.Read();
    RamSnapshot ram = RamMonitor.Read();

    output.WriteLine($"CPU: Usage={cpu.UsagePercent:F1}%, PeakThread={cpu.PeakThreadPercent:F1}%, Clock={cpu.EffectiveClockGhz:F2} GHz, Cores={cpu.PhysicalCores}C/{cpu.LogicalProcessors}T, Hybrid={cpu.HasHybridCores}");
    output.WriteLine($"GPU: Adapter={gpu.AdapterName ?? "none"} (iGPU={gpu.IsIntegrated}), Usage={gpu.UsagePercent:F1}%, Ded={gpu.DedicatedUsedBytes}/{gpu.DedicatedTotalBytes}, Shared={gpu.SharedUsedBytes}/{gpu.SharedTotalBytes}");
    output.WriteLine($"RAM: Used={ram.UsedBytes}/{ram.TotalBytes} ({ram.UsagePercent:F1}%), Avail={ram.AvailableBytes}, Commit={ram.CommitUsedBytes}/{ram.CommitLimitBytes} ({ram.CommitPercent:F1}%), Cache={ram.SystemCacheBytes}");

    Assert.InRange(cpu.UsagePercent, 0.0, 100.0);
    Assert.InRange(cpu.PeakThreadPercent, 0.0, 100.0);
    Assert.True(cpu.LogicalProcessors >= 1);
    Assert.True(cpu.PhysicalCores >= 1);

    Assert.True(ram.TotalBytes > 0);
    Assert.InRange(ram.UsagePercent, 0.0, 100.0);
    Assert.True(ram.CommitLimitBytes >= ram.TotalBytes || ram.CommitLimitBytes > 0);
    Assert.InRange(ram.CommitPercent, 0.0, 100.0);

    if (gpu.UsagePercent.HasValue)
      Assert.InRange(gpu.UsagePercent.Value, 0.0, 100.0);
  }

  [Fact]
  public void CpuMonitor_PrimeAndConsecutiveReads_ProduceValidTelemetryWithoutRealloc()
  {
    using var cpuMonitor = new CpuMonitor();
    Thread.Sleep(150);
    CpuSnapshot first = cpuMonitor.Read();

    cpuMonitor.Prime();
    Thread.Sleep(150);
    CpuSnapshot second = cpuMonitor.Read();

    Assert.InRange(first.UsagePercent, 0.0, 100.0);
    Assert.InRange(second.UsagePercent, 0.0, 100.0);
    Assert.InRange(second.PeakThreadPercent, 0.0, 100.0);
  }

  [Fact]
  public void ViewModel_PauseFlagAndRepeatedIdenticalGpuSnapshots_WorkCleanly()
  {
    using var vm = new MainViewModel();

    Assert.False(vm.IsPollingPaused);
    vm.SetPollingPaused(true);
    Assert.True(vm.IsPollingPaused);
    vm.SetPollingPaused(false);
    Assert.False(vm.IsPollingPaused);

    var snap = new GpuSnapshot(
        "NVIDIA(R) GeForce GTX 660",
        IsIntegrated: false,
        UsagePercent: 12.5,
        TemperatureCelsius: 55,
        DedicatedUsedBytes: 256UL * 1024 * 1024,
        DedicatedTotalBytes: 2048UL * 1024 * 1024,
        SharedUsedBytes: 32UL * 1024 * 1024,
        SharedTotalBytes: 8192UL * 1024 * 1024);

    vm.ApplyGpu(snap);
    int notifications = 0;
    vm.PropertyChanged += (_, _) => notifications++;

    vm.ApplyGpu(snap with { }); // Identical value equality should emit zero PropertyChanged events.
    Assert.Equal(0, notifications);
    Assert.Equal("NVIDIA GeForce GTX 660", vm.GpuHeaderText);
    Assert.Equal("GTX 660", vm.GpuCompactNameText);
  }
}
