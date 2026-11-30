using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using HardwareMonitor.Services;

namespace HardwareMonitor.ViewModels;

public enum DrawerSection
{
  None,
  Menu,
  About
}

public enum GpuTemperatureLevel
{
  Normal,
  Warm,
  Hot
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
  private const double BytesPerMb = 1024.0 * 1024.0;
  private const double BytesPerGb = BytesPerMb * 1024.0;

  private readonly CancellationTokenSource _cts = new();
  private readonly UpdateService _updateService;
  private readonly string? _settingsFilePath;
  private readonly object _pauseLock = new();
  private CancellationTokenSource? _downloadCts;
  private Task? _pollingTask;
  private ReleaseAssetInfo? _pendingRelease;
  private TaskCompletionSource? _resumeTcs;
  private volatile bool _isPollingPaused;
  private long _wasPausedSinceLastSample;
  private CpuSnapshot? _lastCpuSnapshot;
  private GpuSnapshot? _lastGpuSnapshot;
  private RamSnapshot? _lastRamSnapshot;
  private string? _lastRawGpuName;
  private bool _hasCachedGpuName;
  private bool _cachedGpuIsIntegrated;
  private string _cachedGpuHeader = "GPU USAGE";
  private string _cachedGpuCompactName = "GPU";
  private string _cachedGpuAdapterLabel = "Unknown GPU";
  private string _cachedVramPair = "-- / --";
  private int _disposed;

  private double _cpuUsagePercent;
  private string _cpuUsageText = "--";
  private string _cpuDetailText = "Peak Thread: --";
  private string _cpuTooltipText = "CPU utilization";
  private string _gpuHeaderText = "GPU USAGE";
  private string _gpuCompactNameText = "GPU";
  private double _gpuUsagePercent;
  private string _gpuUsageText = "N/A";
  private bool _hasGpuTemperature;
  private string _gpuTemperatureText = string.Empty;
  private GpuTemperatureLevel _gpuTemperatureLevel = GpuTemperatureLevel.Normal;
  private string _gpuMemoryDetailText = "VRAM: -- / --";
  private string _gpuTooltipText = "Primary GPU utilization and memory";
  private double _ramUsagePercent;
  private string _ramUsageText = "--";
  private string _ramDetailText = "Used: -- / --";
  private string _ramTooltipText = "Physical memory and commit charge";
  private bool _isPinned = true;
  private bool _isCompactMode;

  public MainViewModel() : this(null, null)
  {
  }

  internal MainViewModel(string? settingsFilePath) : this(settingsFilePath, null)
  {
  }

  internal MainViewModel(string? settingsFilePath, UpdateService? updateService)
  {
    _settingsFilePath = settingsFilePath;
    _updateService = updateService ?? new UpdateService();
    _isCompactMode = AppSettingsService.Load(_settingsFilePath).IsCompactMode;
  }

  private DrawerSection _activeDrawerSection = DrawerSection.None;
  private bool _hasPendingUpdate;
  private bool _isUpdateBannerVisible;
  private bool _isDownloadingUpdate;
  private bool _isCheckingUpdates;
  private double _downloadProgressPercent;
  private string _downloadProgressText = string.Empty;
  private string _updatePromptText = string.Empty;
  private string _manualCheckStatusText = string.Empty;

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

  public string GpuCompactNameText
  {
    get => _gpuCompactNameText;
    private set => SetField(ref _gpuCompactNameText, value);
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

  public bool HasGpuTemperature
  {
    get => _hasGpuTemperature;
    private set => SetField(ref _hasGpuTemperature, value);
  }

  public string GpuTemperatureText
  {
    get => _gpuTemperatureText;
    private set => SetField(ref _gpuTemperatureText, value);
  }

  public GpuTemperatureLevel GpuTemperatureLevel
  {
    get => _gpuTemperatureLevel;
    private set => SetField(ref _gpuTemperatureLevel, value);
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

  public bool IsCompactMode
  {
    get => _isCompactMode;
    private set
    {
      if (SetField(ref _isCompactMode, value))
      {
        OnPropertyChanged(nameof(IsNormalMode));
        OnPropertyChanged(nameof(ToggleModeMenuText));
      }
    }
  }

  public bool IsNormalMode => !_isCompactMode;

  public string ToggleModeMenuText => _isCompactMode ? "Normal Mode" : "Compact Mode";

  public string CurrentVersionText => _updateService.CurrentVersionDisplay;

  public string RuntimeVariantText => _updateService.RuntimeVariantDisplay;

  public string AuthorName => UpdateService.AuthorName;

  public string RepositoryUrl => UpdateService.RepositoryUrl;

  public DrawerSection ActiveDrawerSection
  {
    get => _activeDrawerSection;
    private set
    {
      if (SetField(ref _activeDrawerSection, value))
      {
        OnPropertyChanged(nameof(IsDrawerOpen));
        OnPropertyChanged(nameof(IsMenuOpen));
        OnPropertyChanged(nameof(IsAboutOpen));
      }
    }
  }

  public bool IsDrawerOpen => _activeDrawerSection != DrawerSection.None;

  public bool IsMenuOpen => _activeDrawerSection == DrawerSection.Menu;

  public bool IsAboutOpen => _activeDrawerSection == DrawerSection.About;

  public bool HasPendingUpdate
  {
    get => _hasPendingUpdate;
    private set => SetField(ref _hasPendingUpdate, value);
  }

  public bool IsUpdateBannerVisible
  {
    get => _isUpdateBannerVisible;
    private set
    {
      if (SetField(ref _isUpdateBannerVisible, value))
        OnPropertyChanged(nameof(IsUpdateConfirmationVisible));
    }
  }

  public bool IsDownloadingUpdate
  {
    get => _isDownloadingUpdate;
    private set
    {
      if (SetField(ref _isDownloadingUpdate, value))
      {
        OnPropertyChanged(nameof(IsUpdateConfirmationVisible));
        OnPropertyChanged(nameof(CanCheckForUpdates));
      }
    }
  }

  public bool IsUpdateConfirmationVisible => _isUpdateBannerVisible && !_isDownloadingUpdate;

  public bool IsCheckingUpdates
  {
    get => _isCheckingUpdates;
    private set
    {
      if (SetField(ref _isCheckingUpdates, value))
        OnPropertyChanged(nameof(CanCheckForUpdates));
    }
  }

  public bool CanCheckForUpdates => !IsCheckingUpdates && !IsDownloadingUpdate;

  public double DownloadProgressPercent
  {
    get => _downloadProgressPercent;
    private set => SetField(ref _downloadProgressPercent, value);
  }

  public string DownloadProgressText
  {
    get => _downloadProgressText;
    private set => SetField(ref _downloadProgressText, value);
  }

  public string UpdatePromptText
  {
    get => _updatePromptText;
    private set => SetField(ref _updatePromptText, value);
  }

  public string ManualCheckStatusText
  {
    get => _manualCheckStatusText;
    private set => SetField(ref _manualCheckStatusText, value);
  }

  public void ToggleDropdownMenu()
  {
    ActiveDrawerSection = ActiveDrawerSection == DrawerSection.None
        ? DrawerSection.Menu
        : DrawerSection.None;
  }

  public void OpenAboutSection()
  {
    ActiveDrawerSection = ActiveDrawerSection == DrawerSection.About
        ? DrawerSection.None
        : DrawerSection.About;
  }

  public void ToggleDisplayMode()
  {
    IsCompactMode = !IsCompactMode;
    ActiveDrawerSection = DrawerSection.None;
    AppSettingsService.Save(new AppSettings(IsCompactMode), _settingsFilePath);
  }

  public void DismissUpdateBanner()
  {
    if (!IsDownloadingUpdate)
      IsUpdateBannerVisible = false;
  }

  public void CancelDownload()
  {
    if (Volatile.Read(ref _disposed) != 0)
      return;

    try
    {
      _downloadCts?.Cancel();
    }
    catch (ObjectDisposedException)
    {
      // Download already cleaned up.
    }
  }

  internal bool IsPollingPaused => _isPollingPaused;

  public void SetPollingPaused(bool paused)
  {
    lock (_pauseLock)
    {
      if (_isPollingPaused == paused)
        return;

      _isPollingPaused = paused;
      if (paused)
      {
        Volatile.Write(ref _wasPausedSinceLastSample, 1);
        _resumeTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      }
      else
      {
        TaskCompletionSource? tcs = _resumeTcs;
        _resumeTcs = null;
        tcs?.TrySetResult();
      }
    }
  }

  private Task WaitWhilePausedAsync(CancellationToken ct)
  {
    TaskCompletionSource? tcs;
    lock (_pauseLock)
    {
      if (!_isPollingPaused)
        return Task.CompletedTask;

      _resumeTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      tcs = _resumeTcs;
    }

    return tcs.Task.WaitAsync(ct);
  }

  public void Start(Dispatcher dispatcher)
  {
    if (_pollingTask is not null || !TryGetLifetimeToken(out CancellationToken ct))
      return;

    _pollingTask = Task.Run(() => PollLoopAsync(dispatcher, ct));
    _ = RunSilentStartupUpdateCheckAsync(dispatcher, ct);
  }

  public async Task CheckForUpdatesManualAsync(Dispatcher dispatcher)
  {
    if (IsCheckingUpdates || IsDownloadingUpdate || !TryGetLifetimeToken(out CancellationToken ct))
      return;

    IsCheckingUpdates = true;
    ManualCheckStatusText = "Checking for updates...";

    try
    {
      UpdateCheckResult result = await _updateService.CheckForUpdateAsync(ct).ConfigureAwait(false);
      await TryInvokeOnDispatcherAsync(dispatcher, () => ApplyUpdateCheckResult(result, isSilent: false));
    }
    catch (OperationCanceledException)
    {
      // Window closing.
    }
    catch
    {
      await TryInvokeOnDispatcherAsync(dispatcher, () => ManualCheckStatusText = "Unable to check for updates.");
    }
    finally
    {
      await TryInvokeOnDispatcherAsync(dispatcher, () => IsCheckingUpdates = false);
    }
  }

  public async Task ConfirmAndInstallUpdateAsync(Dispatcher dispatcher)
  {
    ReleaseAssetInfo? release = _pendingRelease;
    if (release is null || IsDownloadingUpdate || !TryGetLifetimeToken(out CancellationToken lifetimeCt))
      return;

    CancellationTokenSource downloadCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCt);
    Interlocked.Exchange(ref _downloadCts, downloadCts)?.Dispose();
    CancellationToken ct = downloadCts.Token;

    IsDownloadingUpdate = true;
    IsUpdateBannerVisible = true;
    DownloadProgressPercent = 0;
    DownloadProgressText = $"Downloading {release.TagName}...";

    var progress = new Progress<UpdateDownloadProgress>(p =>
    {
      if (ct.IsCancellationRequested || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        return;

      dispatcher.BeginInvoke(() =>
      {
        if (ct.IsCancellationRequested)
          return;

        DownloadProgressPercent = p.Percent;
        DownloadProgressText = p.TotalBytes.HasValue && p.TotalBytes.Value > 0
            ? $"Downloading {p.Percent:F0}% ({FormatMemory((ulong)p.BytesReceived)} / {FormatMemory((ulong)p.TotalBytes.Value)})"
            : $"Downloading {FormatMemory((ulong)p.BytesReceived)}...";
      });
    });

    try
    {
      string extractedDir = await _updateService
          .DownloadAndExtractUpdateAsync(release, progress, ct)
          .ConfigureAwait(false);

      await TryInvokeOnDispatcherAsync(dispatcher, () =>
      {
        if (ct.IsCancellationRequested)
          return;

        DownloadProgressPercent = 100.0;
        DownloadProgressText = "Applying update & restarting...";
        _updateService.LaunchUpdaterAndExit(extractedDir);
      });
    }
    catch (OperationCanceledException)
    {
      await TryInvokeOnDispatcherAsync(dispatcher, () =>
      {
        IsDownloadingUpdate = false;
        DownloadProgressPercent = 0;
        DownloadProgressText = string.Empty;
        UpdatePromptText = $"Update {release.TagName} available";
      });
    }
    catch
    {
      await TryInvokeOnDispatcherAsync(dispatcher, () =>
      {
        IsDownloadingUpdate = false;
        DownloadProgressPercent = 0;
        DownloadProgressText = string.Empty;
        UpdatePromptText = $"Download failed for {release.TagName}";
        ManualCheckStatusText = "Download failed. Try again.";
      });
    }
  }

  private bool TryGetLifetimeToken(out CancellationToken token)
  {
    if (Volatile.Read(ref _disposed) != 0)
    {
      token = CancellationToken.None;
      return false;
    }

    try
    {
      token = _cts.Token;
      return !token.IsCancellationRequested;
    }
    catch (ObjectDisposedException)
    {
      token = CancellationToken.None;
      return false;
    }
  }

  /// <summary>
  /// Marshals a UI state update onto <paramref name="dispatcher"/> while ignoring shutdown races.
  /// </summary>
  private async Task TryInvokeOnDispatcherAsync(Dispatcher dispatcher, Action action)
  {
    if (dispatcher.HasShutdownStarted
        || dispatcher.HasShutdownFinished
        || !TryGetLifetimeToken(out CancellationToken ct))
    {
      return;
    }

    try
    {
      await dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct);
    }
    catch (OperationCanceledException)
    {
      // Window closing or dispatcher shutting down.
    }
  }

  private async Task RunSilentStartupUpdateCheckAsync(Dispatcher dispatcher, CancellationToken ct)
  {
    try
    {
      await Task.Delay(TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
      UpdateCheckResult result = await _updateService.CheckForUpdateAsync(ct).ConfigureAwait(false);

      if (result.Status == UpdateCheckStatus.UpdateAvailable)
      {
        await dispatcher.InvokeAsync(
            () => ApplyUpdateCheckResult(result, isSilent: true),
            DispatcherPriority.Normal,
            ct);
      }
    }
    catch
    {
      // Silent startup check must never surface errors or interrupt the user.
    }
  }

  internal void ApplyUpdateCheckResult(UpdateCheckResult result, bool isSilent)
  {
    switch (result.Status)
    {
      case UpdateCheckStatus.UpdateAvailable when result.Release is not null:
        _pendingRelease = result.Release;
        HasPendingUpdate = true;
        UpdatePromptText = $"Update {result.Release.TagName} available";
        IsUpdateBannerVisible = true;
        ManualCheckStatusText = $"Update {result.Release.TagName} available";
        break;

      case UpdateCheckStatus.UpToDate:
        if (!isSilent)
          ManualCheckStatusText = $"Up to date ({CurrentVersionText})";
        break;

      case UpdateCheckStatus.Failed:
        if (!isSilent)
          ManualCheckStatusText = "Unable to check for updates.";
        break;
    }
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
          DispatcherPriority.Background,
          ct);

      // Brief prime interval so CPU/GPU appear almost immediately on launch.
      await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
      await WaitIfPausedAndPrimeAsync(cpuMonitor, ct).ConfigureAwait(false);
      await SampleAndApplyAsync(cpuMonitor, gpuMonitor, dispatcher, ct).ConfigureAwait(false);

      using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
      while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
      {
        await WaitIfPausedAndPrimeAsync(cpuMonitor, ct).ConfigureAwait(false);
        await SampleAndApplyAsync(cpuMonitor, gpuMonitor, dispatcher, ct).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException)
    {
      // Expected on window close.
    }
  }

  private async Task WaitIfPausedAndPrimeAsync(CpuMonitor cpuMonitor, CancellationToken ct)
  {
    if (_isPollingPaused)
      await WaitWhilePausedAsync(ct).ConfigureAwait(false);

    if (Interlocked.Exchange(ref _wasPausedSinceLastSample, 0) != 0)
    {
      cpuMonitor.Prime();
      await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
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
        DispatcherPriority.Background,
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
    if (Equals(cpu, _lastCpuSnapshot))
      return;

    CpuUsagePercent = Math.Clamp(cpu.UsagePercent, 0.0, 100.0);
    CpuUsageText = $"{CpuUsagePercent:F1}%";

    bool detailUnchanged = _lastCpuSnapshot is not null &&
        cpu.PeakThreadPercent.Equals(_lastCpuSnapshot.PeakThreadPercent) &&
        Nullable.Equals(cpu.EffectiveClockGhz, _lastCpuSnapshot.EffectiveClockGhz);
    if (!detailUnchanged)
    {
      CpuDetailText = cpu.EffectiveClockGhz.HasValue
          ? $"Peak Thread: {cpu.PeakThreadPercent:F1}% · {cpu.EffectiveClockGhz.Value:F2} GHz"
          : $"Peak Thread: {cpu.PeakThreadPercent:F1}%";
    }

    string clockPart = cpu.EffectiveClockGhz.HasValue
        ? $" | Clock: {cpu.EffectiveClockGhz.Value:F2} GHz"
        : string.Empty;
    string hybridPart = cpu.HasHybridCores ? " (Hybrid P+E)" : string.Empty;
    CpuTooltipText =
        $"Utility: {CpuUsagePercent:F1}% | Peak Thread: {cpu.PeakThreadPercent:F1}%{clockPart} | Cores: {cpu.PhysicalCores}C / {cpu.LogicalProcessors}T{hybridPart}";

    _lastCpuSnapshot = cpu;
  }

  internal void ApplyGpu(GpuSnapshot gpu)
  {
    if (Equals(gpu, _lastGpuSnapshot))
      return;

    bool adapterChanged = !_hasCachedGpuName || !string.Equals(gpu.AdapterName, _lastRawGpuName, StringComparison.Ordinal);
    if (adapterChanged)
    {
      _lastRawGpuName = gpu.AdapterName;
      _hasCachedGpuName = true;
      _cachedGpuHeader = FormatGpuHeaderName(gpu.AdapterName);
      _cachedGpuCompactName = FormatCompactGpuName(gpu.AdapterName);
    }

    if (adapterChanged || gpu.IsIntegrated != _cachedGpuIsIntegrated)
    {
      _cachedGpuIsIntegrated = gpu.IsIntegrated;
      _cachedGpuAdapterLabel = string.IsNullOrWhiteSpace(gpu.AdapterName)
          ? "Unknown GPU"
          : gpu.IsIntegrated ? $"{gpu.AdapterName} (iGPU)" : gpu.AdapterName;
    }

    GpuHeaderText = _cachedGpuHeader;
    GpuCompactNameText = _cachedGpuCompactName;
    GpuUsagePercent = gpu.UsagePercent.HasValue
        ? Math.Clamp(gpu.UsagePercent.Value, 0.0, 100.0)
        : 0.0;
    GpuUsageText = FormatPercent(gpu.UsagePercent);

    HasGpuTemperature = gpu.TemperatureCelsius.HasValue;
    GpuTemperatureText = gpu.TemperatureCelsius.HasValue
        ? $"{gpu.TemperatureCelsius.Value}°C"
        : string.Empty;
    GpuTemperatureLevel = gpu.TemperatureCelsius.HasValue
        ? ClassifyGpuTemperature(gpu.TemperatureCelsius.Value)
        : GpuTemperatureLevel.Normal;

    bool vramPairChanged = _lastGpuSnapshot is null ||
        gpu.DedicatedUsedBytes != _lastGpuSnapshot.DedicatedUsedBytes ||
        gpu.DedicatedTotalBytes != _lastGpuSnapshot.DedicatedTotalBytes;
    if (vramPairChanged)
      _cachedVramPair = FormatCompactMemoryPair(gpu.DedicatedUsedBytes, gpu.DedicatedTotalBytes);

    bool memoryDetailChanged = _lastGpuSnapshot is null ||
        vramPairChanged ||
        gpu.IsIntegrated != _lastGpuSnapshot.IsIntegrated ||
        gpu.SharedUsedBytes != _lastGpuSnapshot.SharedUsedBytes;
    if (memoryDetailChanged)
    {
      if (gpu.IsIntegrated && gpu.SharedUsedBytes.HasValue)
      {
        GpuMemoryDetailText = $"Shared: {FormatMemory(gpu.SharedUsedBytes)} · VRAM: {_cachedVramPair}";
      }
      else if (gpu.SharedUsedBytes.HasValue)
      {
        GpuMemoryDetailText = $"VRAM: {_cachedVramPair} · Shared: {FormatMemory(gpu.SharedUsedBytes)}";
      }
      else
      {
        GpuMemoryDetailText = $"VRAM: {_cachedVramPair}";
      }
    }

    string sharedFull = FormatCompactMemoryPair(gpu.SharedUsedBytes, gpu.SharedTotalBytes);
    string tempPart = gpu.TemperatureCelsius.HasValue
        ? $" | Temp: {gpu.TemperatureCelsius.Value}°C"
        : string.Empty;
    GpuTooltipText =
        $"{_cachedGpuAdapterLabel}\n3D/Compute: {GpuUsageText}{tempPart} | Dedicated: {_cachedVramPair} | Shared: {sharedFull}";

    _lastGpuSnapshot = gpu;
  }

  private void ApplyRam(RamSnapshot ram)
  {
    if (Equals(ram, _lastRamSnapshot))
      return;

    RamUsagePercent = Math.Clamp(ram.UsagePercent, 0.0, 100.0);
    RamUsageText = $"{RamUsagePercent:F1}%";
    RamDetailText =
        $"Used: {FormatCompactMemoryPair(ram.UsedBytes, ram.TotalBytes)} · Commit: {ram.CommitPercent:F0}%";

    string cacheText = ram.SystemCacheBytes > 0
        ? $" | Cache: {FormatMemory(ram.SystemCacheBytes)}"
        : string.Empty;
    RamTooltipText =
        $"In Use: {FormatMemory(ram.UsedBytes)} / {FormatMemory(ram.TotalBytes)} | Available: {FormatMemory(ram.AvailableBytes)}{cacheText} | Commit: {FormatCompactMemoryPair(ram.CommitUsedBytes, ram.CommitLimitBytes)} ({ram.CommitPercent:F1}%)";

    _lastRamSnapshot = ram;
  }

  internal static string FormatGpuHeaderName(string? adapterName)
  {
    string cleaned = CleanTrademarkMarkers(adapterName);
    return string.IsNullOrWhiteSpace(cleaned) ? "GPU USAGE" : cleaned;
  }

  internal static string FormatCompactGpuName(string? adapterName)
  {
    string cleaned = CleanTrademarkMarkers(adapterName);
    if (string.IsNullOrWhiteSpace(cleaned))
      return "GPU";

    string[] prefixes =
    [
      "NVIDIA GeForce ",
      "NVIDIA ",
      "AMD Radeon ",
      "AMD ",
      "Intel "
    ];

    foreach (string prefix in prefixes)
    {
      if (cleaned.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
      {
        string remainder = cleaned[prefix.Length..].Trim();
        return string.IsNullOrWhiteSpace(remainder) ? "GPU" : remainder;
      }
    }

    return cleaned;
  }

  private static string CleanTrademarkMarkers(string? text)
  {
    if (string.IsNullOrWhiteSpace(text))
      return string.Empty;

    string cleaned = text
        .Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Trim();

    while (cleaned.Contains("  ", StringComparison.Ordinal))
      cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal);

    return cleaned;
  }

  internal static GpuTemperatureLevel ClassifyGpuTemperature(int celsius)
  {
    if (celsius >= 83)
      return GpuTemperatureLevel.Hot;
    if (celsius >= 70)
      return GpuTemperatureLevel.Warm;

    return GpuTemperatureLevel.Normal;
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
    OnPropertyChanged(propertyName);
    return true;
  }

  private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
  {
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
  }

  public void Dispose()
  {
    if (Interlocked.Exchange(ref _disposed, 1) != 0)
      return;

    CancellationTokenSource? downloadCts = Interlocked.Exchange(ref _downloadCts, null);
    downloadCts?.Cancel();
    downloadCts?.Dispose();
    _cts.Cancel();
    _cts.Dispose();
  }
}
