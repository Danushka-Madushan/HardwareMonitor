using System.Runtime.InteropServices;
using HardwareMonitor.Services;
using HardwareMonitor.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace HardwareMonitor.Tests;

public sealed class NvApiTests(ITestOutputHelper output)
{
  [Fact]
  public void NvApiStructLayouts_MatchExpectedBinarySizesAndVersions()
  {
    int thermalSize = Marshal.SizeOf<NvApiGpuTelemetry.NV_GPU_THERMAL_SETTINGS>();
    int pstatesSize = Marshal.SizeOf<NvApiGpuTelemetry.NV_GPU_DYNAMIC_PSTATES_INFO_EX>();

    Assert.Equal(68, thermalSize);
    Assert.Equal(72, pstatesSize);
    Assert.Equal((uint)(68 | (2 << 16)), NvApiGpuTelemetry.MakeStructVersion<NvApiGpuTelemetry.NV_GPU_THERMAL_SETTINGS>(2));
    Assert.Equal((uint)(72 | (1 << 16)), NvApiGpuTelemetry.MakeStructVersion<NvApiGpuTelemetry.NV_GPU_DYNAMIC_PSTATES_INFO_EX>(1));
  }

  [Theory]
  [InlineData(Architecture.X64, "nvapi64.dll")]
  [InlineData(Architecture.X86, "nvapi.dll")]
  [InlineData(Architecture.Arm64, null)]
  public void NvApiGetLibraryName_ResolvesPerArchitectureSafely(Architecture arch, string? expected)
  {
    Assert.Equal(expected, NvApiGpuTelemetry.GetNvApiLibraryName(arch));
  }

  [Fact]
  public void ViewModelApplyGpu_ShowsDistinctTempWhenPresentAndHidesWhenNull()
  {
    using var vm = new MainViewModel();

    var withTemp = new GpuSnapshot(
        "NVIDIA GeForce GTX 660",
        IsIntegrated: false,
        UsagePercent: 18.5,
        TemperatureCelsius: 62,
        DedicatedUsedBytes: 512UL * 1024 * 1024,
        DedicatedTotalBytes: 2048UL * 1024 * 1024,
        SharedUsedBytes: 64UL * 1024 * 1024,
        SharedTotalBytes: 8192UL * 1024 * 1024);

    vm.ApplyGpu(withTemp);
    Assert.True(vm.HasGpuTemperature);
    Assert.Equal("62°C", vm.GpuTemperatureText);
    Assert.Equal(GpuTemperatureLevel.Normal, vm.GpuTemperatureLevel);
    Assert.Contains("Temp: 62°C", vm.GpuTooltipText);

    vm.ApplyGpu(withTemp with { TemperatureCelsius = 76 });
    Assert.Equal(GpuTemperatureLevel.Warm, vm.GpuTemperatureLevel);

    vm.ApplyGpu(withTemp with { TemperatureCelsius = 85 });
    Assert.Equal(GpuTemperatureLevel.Hot, vm.GpuTemperatureLevel);

    var withoutTemp = withTemp with { TemperatureCelsius = null };
    vm.ApplyGpu(withoutTemp);
    Assert.False(vm.HasGpuTemperature);
    Assert.Equal(string.Empty, vm.GpuTemperatureText);
    Assert.Equal(GpuTemperatureLevel.Normal, vm.GpuTemperatureLevel);
    Assert.DoesNotContain("Temp:", vm.GpuTooltipText);
  }

  [Fact]
  public void LiveGpuMonitor_ReadsNvApiTemperatureAndPdhUsageSafelyOnCurrentSystem()
  {
    using var gpuMonitor = new GpuMonitor();
    Thread.Sleep(250);
    GpuSnapshot snap = gpuMonitor.Read();

    output.WriteLine(
        $"Adapter={snap.AdapterName ?? "none"}, Usage={snap.UsagePercent:F1}%, Temp={snap.TemperatureCelsius?.ToString() ?? "null"}C");

    if (snap.TemperatureCelsius.HasValue)
      Assert.InRange(snap.TemperatureCelsius.Value, 1, 130);

    if (snap.UsagePercent.HasValue)
      Assert.InRange(snap.UsagePercent.Value, 0.0, 100.0);

    // Consecutive reads exercise PDH WDDM utilization + NVAPI thermal telemetry.
    Thread.Sleep(250);
    GpuSnapshot second = gpuMonitor.Read();
    if (second.TemperatureCelsius.HasValue)
      Assert.InRange(second.TemperatureCelsius.Value, 1, 130);

    if (second.UsagePercent.HasValue)
      Assert.InRange(second.UsagePercent.Value, 0.0, 100.0);

    using NvApiGpuTelemetry? nvApi = NvApiGpuTelemetry.TryCreate(snap.AdapterName);
    if (nvApi is not null)
    {
      bool ok = nvApi.TryRead(out double? coreUsage, out int? tempOnly, includeCoreUsage: false);
      Assert.Null(coreUsage);
      if (ok && tempOnly.HasValue)
        Assert.InRange(tempOnly.Value, 1, 130);
    }
  }
}
