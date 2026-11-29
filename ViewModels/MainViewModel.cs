using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using HardwareMonitor.Services;

namespace HardwareMonitor.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
  private const double BytesPerMb = 1024.0 * 1024.0;
  private const double BytesPerGb = BytesPerMb * 1024.0;

  private readonly CancellationTokenSource _cts = new();
  private Task? _pollingTask;

  private double _cpuUsagePercent;
  private string _cpuUsageText = "--";
  private string _cpuDetailText = "Peak Thread: --";
  private string _cpuTooltipText = "CPU utilization";
  private string _gpuHeaderText = "GPU USAGE";
  private double _gpuUsagePercent;
  private string _gpuUsageText = "N/A";
  private string _gpuMemoryDetailText = "VRAM: -- / --";
  private string _gpuTooltipText = "Primary GPU utilization and memory";
  private double _ramUsagePercent;
  private string _ramUsageText = "--";
  private string _ramDetailText = "Used: -- / --";
  private string _ramTooltipText = "Physical memory and commit charge";
  private bool _isPinned = true;

  public event PropertyChangedEventHandler? PropertyChanged;

  public double CpuUsagePercent
  {
    get => _cpuUsagePercent;
    private set => SetField(ref _cpuUsagePercent, value);
  }

  public string CpuUsageText
  {
    get => _cpuUsageText;
    private set => SetField(ref _cpuUsageText, value);
  }

  public string CpuDetailText
  {
    get => _cpuDetailText;
    private set => SetField(ref _cpuDetailText, value);
  }

  public string CpuTooltipText
  {
    get => _cpuTooltipText;
    private set => SetField(ref _cpuTooltipText, value);
  }

  public string GpuHeaderText
  {
    get => _gpuHeaderText;
    private set => SetField(ref _gpuHeaderText, value);
  }

  public double GpuUsagePercent
  {
    get => _gpuUsagePercent;
    private set => SetField(ref _gpuUsagePercent, value);
  }

  public string GpuUsageText
  {
    get => _gpuUsageText;
    private set => SetField(ref _gpuUsageText, value);
  }

  public string GpuMemoryDetailText
  {
    get => _gpuMemoryDetailText;
    private set => SetField(ref _gpuMemoryDetailText, value);
  }

  public string GpuTooltipText
  {
    get => _gpuTooltipText;
    private set => SetField(ref _gpuTooltipText, value);
  }

  public double RamUsagePercent
  {
    get => _ramUsagePercent;
    private set => SetField(ref _ramUsagePercent, value);
  }

  public string RamUsageText
  {
    get => _ramUsageText;
    private set => SetField(ref _ramUsageText, value);
  }

  public string RamDetailText
  {
    get => _ramDetailText;
    private set => SetField(ref _ramDetailText, value);
  }

  public string RamTooltipText
  {
    get => _ramTooltipText;
    private set => SetField(ref _ramTooltipText, value);
  }

  public bool IsPinned
  {
    get => _isPinned;
    set => SetField(ref _isPinned, value);
  }

  public void Start(Dispatcher dispatcher)
  {
    if (_pollingTask is not null)
      return;

    _pollingTask = Task.Run(() => PollLoopAsync(dispatcher, _cts.Token));
  }

  private async Task PollLoopAsync(Dispatcher dispatcher, CancellationToken ct)
  {
    try
    {
      using var cpuMonitor = new CpuMonitor();
      using var gpuMonitor = new GpuMonitor();

      // Emit immediate RAM snapshot while CPU/GPU rate counters finish initial priming.
      var initialRam = RamMonitor.Read();
      await dispatcher.InvokeAsync(
          () => ApplyRam(initialRam),
          DispatcherPriority.Normal,
          ct);

      // Brief prime interval so CPU/GPU appear almost immediately on launch.
      await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
      await SampleAndApplyAsync(cpuMonitor, gpuMonitor, dispatcher, ct).ConfigureAwait(false);

      using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
      while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
      {
        await SampleAndApplyAsync(cpuMonitor, gpuMonitor, dispatcher, ct).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException)
    {
      // Expected on window close.
    }
  }

  private async Task SampleAndApplyAsync(
      CpuMonitor cpuMonitor,
      GpuMonitor gpuMonitor,
      Dispatcher dispatcher,
      CancellationToken ct)
  {
    HardwareSnapshot snapshot;
    try
    {
      CpuSnapshot cpu = cpuMonitor.Read();
      GpuSnapshot gpu = gpuMonitor.Read();
      RamSnapshot ram = RamMonitor.Read();
      snapshot = new HardwareSnapshot(cpu, gpu, ram);
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch
    {
      // Skip transient Win32/PDH sampling errors without terminating the loop.
      return;
    }

    await dispatcher.InvokeAsync(
        () => ApplySnapshot(snapshot),
        DispatcherPriority.Normal,
        ct);
  }

  private void ApplySnapshot(HardwareSnapshot snapshot)
  {
    ApplyCpu(snapshot.Cpu);
    ApplyGpu(snapshot.Gpu);
    ApplyRam(snapshot.Ram);
  }

  private void ApplyCpu(CpuSnapshot cpu)
  {
    CpuUsagePercent = Math.Clamp(cpu.UsagePercent, 0.0, 100.0);
    CpuUsageText = $"{CpuUsagePercent:F1}%";

    CpuDetailText = cpu.EffectiveClockGhz.HasValue
        ? $"Peak Thread: {cpu.PeakThreadPercent:F1}% · {cpu.EffectiveClockGhz.Value:F2} GHz"
        : $"Peak Thread: {cpu.PeakThreadPercent:F1}%";

    string clockPart = cpu.EffectiveClockGhz.HasValue
        ? $" | Clock: {cpu.EffectiveClockGhz.Value:F2} GHz"
        : string.Empty;
    string hybridPart = cpu.HasHybridCores ? " (Hybrid P+E)" : string.Empty;
    CpuTooltipText =
        $"Utility: {CpuUsagePercent:F1}% | Peak Thread: {cpu.PeakThreadPercent:F1}%{clockPart} | Cores: {cpu.PhysicalCores}C / {cpu.LogicalProcessors}T{hybridPart}";
  }

  private void ApplyGpu(GpuSnapshot gpu)
  {
    GpuHeaderText = FormatGpuHeaderName(gpu.AdapterName);
    GpuUsagePercent = gpu.UsagePercent.HasValue
        ? Math.Clamp(gpu.UsagePercent.Value, 0.0, 100.0)
        : 0.0;
    GpuUsageText = FormatPercent(gpu.UsagePercent);

    string vramPair = FormatCompactMemoryPair(gpu.DedicatedUsedBytes, gpu.DedicatedTotalBytes);
    if (gpu.IsIntegrated && gpu.SharedUsedBytes.HasValue)
    {
      GpuMemoryDetailText = $"Shared: {FormatMemory(gpu.SharedUsedBytes)} · VRAM: {vramPair}";
    }
    else if (gpu.SharedUsedBytes.HasValue)
    {
      GpuMemoryDetailText = $"VRAM: {vramPair} · Shared: {FormatMemory(gpu.SharedUsedBytes)}";
    }
    else
    {
      GpuMemoryDetailText = $"VRAM: {vramPair}";
    }

    string adapterLabel = string.IsNullOrWhiteSpace(gpu.AdapterName)
        ? "Unknown GPU"
        : gpu.IsIntegrated ? $"{gpu.AdapterName} (iGPU)" : gpu.AdapterName;
    string sharedFull = FormatCompactMemoryPair(gpu.SharedUsedBytes, gpu.SharedTotalBytes);
    GpuTooltipText =
        $"{adapterLabel}\n3D/Compute: {GpuUsageText} | Dedicated: {vramPair} | Shared: {sharedFull}";
  }

  private void ApplyRam(RamSnapshot ram)
  {
    RamUsagePercent = Math.Clamp(ram.UsagePercent, 0.0, 100.0);
    RamUsageText = $"{RamUsagePercent:F1}%";
    RamDetailText =
        $"Used: {FormatCompactMemoryPair(ram.UsedBytes, ram.TotalBytes)} · Commit: {ram.CommitPercent:F0}%";

    string cacheText = ram.SystemCacheBytes > 0
        ? $" | Cache: {FormatMemory(ram.SystemCacheBytes)}"
        : string.Empty;
    RamTooltipText =
        $"In Use: {FormatMemory(ram.UsedBytes)} / {FormatMemory(ram.TotalBytes)} | Available: {FormatMemory(ram.AvailableBytes)}{cacheText} | Commit: {FormatCompactMemoryPair(ram.CommitUsedBytes, ram.CommitLimitBytes)} ({ram.CommitPercent:F1}%)";
  }

  internal static string FormatGpuHeaderName(string? adapterName)
  {
    if (string.IsNullOrWhiteSpace(adapterName))
      return "GPU USAGE";

    string cleaned = adapterName.Trim();
    string[] prefixes =
    [
      "NVIDIA GeForce ",
      "NVIDIA ",
      "AMD Radeon(TM) ",
      "AMD Radeon ",
      "AMD ",
      "Intel(R) Arc(TM) ",
      "Intel(R) ",
      "Intel "
    ];

    foreach (string prefix in prefixes)
    {
      if (cleaned.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
      {
        string remainder = cleaned[prefix.Length..].Trim();
        // Preserve "Arc " when stripping "Intel(R) Arc(TM) "
        if (prefix.Contains("Arc", StringComparison.OrdinalIgnoreCase))
          remainder = $"Arc {remainder}";

        cleaned = remainder;
        break;
      }
    }

    cleaned = cleaned
        .Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Trim();

    return string.IsNullOrWhiteSpace(cleaned) ? "GPU USAGE" : $"GPU - {cleaned}";
  }

  internal static string FormatPercent(double? value)
  {
    return value.HasValue ? $"{Math.Clamp(value.Value, 0.0, 100.0):F1}%" : "N/A";
  }

  internal static string FormatCompactMemoryPair(ulong? used, ulong? total)
  {
    if (!used.HasValue && !total.HasValue)
      return "-- / --";

    if (used.HasValue &&
        total.HasValue &&
        used.Value >= (ulong)BytesPerGb &&
        total.Value >= (ulong)BytesPerGb)
    {
      return $"{used.Value / BytesPerGb:F2} / {total.Value / BytesPerGb:F2} GB";
    }

    return $"{FormatMemory(used)} / {FormatMemory(total)}";
  }

  internal static string FormatMemory(ulong? bytes)
  {
    if (!bytes.HasValue)
      return "N/A";

    if (bytes.Value < (ulong)BytesPerGb)
    {
      double mb = bytes.Value / BytesPerMb;
      return mb > 0 && mb < 10 ? $"{mb:F1} MB" : $"{mb:F0} MB";
    }

    return $"{bytes.Value / BytesPerGb:F2} GB";
  }

  private bool SetField<T>(
      ref T field,
      T value,
      [CallerMemberName] string? propertyName = null)
  {
    if (EqualityComparer<T>.Default.Equals(field, value))
      return false;

    field = value;
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    return true;
  }

  public void Dispose()
  {
    _cts.Cancel();
    _cts.Dispose();
  }
}
