using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using HardwareMonitor.Services;

namespace HardwareMonitor.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
  private readonly CancellationTokenSource _cts = new();
  private Task? _pollingTask;

  private double _cpuUsagePercent;
  private string _cpuUsageText = "--";
  private double _gpuUsagePercent;
  private string _gpuUsageText = "N/A";
  private string _gpuMemoryDetailText = "Dedicated: -- / --";
  private double _ramUsagePercent;
  private string _ramUsageText = "--";
  private string _ramDetailText = "Used: -- / Total: --";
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
      var cpuMonitor = new CpuMonitor();
      using var gpuMonitor = new GpuMonitor();

      // Emit immediate RAM snapshot while CPU/GPU counters finish priming.
      var initialRam = RamMonitor.Read();
      await dispatcher.InvokeAsync(
          () => ApplyRam(initialRam),
          DispatcherPriority.Normal,
          ct);

      using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
      while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
      {
        double cpuUsage = cpuMonitor.ReadUsage();
        GpuSnapshot gpu = gpuMonitor.Read();
        RamMonitor.RamSnapshot ram = RamMonitor.Read();

        var snapshot = new HardwareSnapshot(cpuUsage, gpu, ram);
        await dispatcher.InvokeAsync(
            () => ApplySnapshot(snapshot),
            DispatcherPriority.Normal,
            ct);
      }
    }
    catch (OperationCanceledException)
    {
      // Expected on window close.
    }
  }

  private void ApplySnapshot(HardwareSnapshot snapshot)
  {
    CpuUsagePercent = snapshot.CpuUsagePercent;
    CpuUsageText = $"{snapshot.CpuUsagePercent:F1}%";

    GpuUsagePercent = snapshot.Gpu.UsagePercent ?? 0.0;
    GpuUsageText = FormatPercent(snapshot.Gpu.UsagePercent);

    GpuMemoryDetailText =
        $"Dedicated: {FormatMemory(snapshot.Gpu.DedicatedUsedBytes)} / {FormatMemory(snapshot.Gpu.DedicatedTotalBytes)}";

    ApplyRam(snapshot.Ram);
  }

  private void ApplyRam(RamMonitor.RamSnapshot ram)
  {
    RamUsagePercent = Math.Clamp(ram.UsagePercent, 0.0, 100.0);
    RamUsageText = $"{ram.UsagePercent:F1}%";
    RamDetailText =
        $"Used: {FormatMemory(ram.UsedBytes)} / Total: {FormatMemory(ram.TotalBytes)}";
  }

  private static string FormatPercent(double? value)
  {
    return value.HasValue ? $"{value.Value:F1}%" : "N/A";
  }

  private static string FormatMemory(ulong? bytes)
  {
    if (!bytes.HasValue)
      return "N/A";

    const double bytesPerMb = 1024.0 * 1024.0;
    const double bytesPerGb = bytesPerMb * 1024.0;

    if (bytes.Value < (ulong)bytesPerGb)
    {
      double mb = bytes.Value / bytesPerMb;
      return mb > 0 && mb < 10 ? $"{mb:F1} MB" : $"{mb:F0} MB";
    }

    return $"{bytes.Value / bytesPerGb:F2} GB";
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
