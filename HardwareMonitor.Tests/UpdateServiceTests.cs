using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Threading;
using HardwareMonitor.Services;
using HardwareMonitor.ViewModels;
using Xunit;

namespace HardwareMonitor.Tests;

public sealed class UpdateServiceTests
{
  [Theory]
  [InlineData("v1.0", 1, 0, 0)]
  [InlineData("v1.0.1", 1, 0, 1)]
  [InlineData("1.2.0+abc123def", 1, 2, 0)]
  [InlineData("V2.3.4-beta.1", 2, 3, 4)]
  public void TryParseNormalizedVersion_ParsesValidTags(string raw, int major, int minor, int build)
  {
    bool ok = UpdateService.TryParseNormalizedVersion(raw, out Version version);

    Assert.True(ok);
    Assert.Equal(new Version(major, minor, build), version);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("   ")]
  [InlineData("release-latest")]
  public void TryParseNormalizedVersion_RejectsInvalidTags(string? raw)
  {
    Assert.False(UpdateService.TryParseNormalizedVersion(raw, out _));
  }

  [Theory]
  [InlineData(Architecture.X64, true, "HardwareMonitor-win-x64-self-contained.zip")]
  [InlineData(Architecture.X64, false, "HardwareMonitor-win-x64-framework-dependent.zip")]
  [InlineData(Architecture.X86, true, "HardwareMonitor-win-x86-self-contained.zip")]
  [InlineData(Architecture.Arm64, false, "HardwareMonitor-win-arm64-framework-dependent.zip")]
  public void GetRuntimeAssetName_MatchesReleaseWorkflowNames(
      Architecture arch,
      bool selfContained,
      string expected)
  {
    Assert.Equal(expected, UpdateService.GetRuntimeAssetName(arch, selfContained));
  }

  [Fact]
  public void ParseLatestReleaseJson_NewerReleaseWithMatchingAsset_ReturnsUpdateAvailable()
  {
    const string json = """
        {
          "tag_name": "v1.3.0",
          "draft": false,
          "html_url": "https://github.com/Danushka-Madushan/HardwareMonitor/releases/tag/v1.3.0",
          "assets": [
            {
              "name": "HardwareMonitor-win-x64-self-contained.zip",
              "size": 123456,
              "digest": "sha256:abcdef0123456789",
              "browser_download_url": "https://github.com/Danushka-Madushan/HardwareMonitor/releases/download/v1.3.0/HardwareMonitor-win-x64-self-contained.zip"
            }
          ]
        }
        """;

    UpdateCheckResult result = UpdateService.ParseLatestReleaseJson(
        json,
        new Version(1, 2, 0),
        "HardwareMonitor-win-x64-self-contained.zip");

    Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
    Assert.NotNull(result.Release);
    Assert.Equal("v1.3.0", result.Release.TagName);
    Assert.Equal(123456, result.Release.ExpectedBytes);
    Assert.Equal("sha256:abcdef0123456789", result.Release.ExpectedSha256);
  }

  [Fact]
  public void ParseLatestReleaseJson_SameOrOlderVersion_ReturnsUpToDate()
  {
    const string json = """
        {
          "tag_name": "v1.2.0",
          "draft": false,
          "assets": []
        }
        """;

    UpdateCheckResult result = UpdateService.ParseLatestReleaseJson(
        json,
        new Version(1, 2, 0),
        "HardwareMonitor-win-x64-self-contained.zip");

    Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
    Assert.Null(result.Release);
  }

  [Fact]
  public void ParseLatestReleaseJson_MalformedJson_ReturnsFailedWithoutThrowing()
  {
    UpdateCheckResult result = UpdateService.ParseLatestReleaseJson(
        "{ invalid json",
        new Version(1, 2, 0),
        "HardwareMonitor-win-x64-self-contained.zip");

    Assert.Equal(UpdateCheckStatus.Failed, result.Status);
    Assert.Null(result.Release);
  }

  [Fact]
  public async Task VerifyAndExtractArchiveAsync_ValidZipAndSha256_ExtractsExecutable()
  {
    string tempDir = Path.Combine(Path.GetTempPath(), $"hm_test_{Guid.NewGuid():N}");
    string srcDir = Path.Combine(tempDir, "src");
    string zipPath = Path.Combine(tempDir, "update.zip");
    string extractDir = Path.Combine(tempDir, "extracted");

    try
    {
      Directory.CreateDirectory(srcDir);
      await File.WriteAllTextAsync(Path.Combine(srcDir, "HardwareMonitor.exe"), "stub-exe");
      ZipFile.CreateFromDirectory(srcDir, zipPath);

      long size = new FileInfo(zipPath).Length;
      byte[] hash = SHA256.HashData(await File.ReadAllBytesAsync(zipPath));
      string digest = $"sha256:{Convert.ToHexString(hash)}";

      await UpdateService.VerifyAndExtractArchiveAsync(
          zipPath,
          size,
          digest,
          extractDir,
          CancellationToken.None);

      Assert.True(File.Exists(Path.Combine(extractDir, "HardwareMonitor.exe")));

      await Assert.ThrowsAsync<InvalidDataException>(() =>
          UpdateService.VerifyAndExtractArchiveAsync(
              zipPath,
              size,
              "sha256:0000000000000000000000000000000000000000000000000000000000000000",
              extractDir,
              CancellationToken.None));
    }
    finally
    {
      if (Directory.Exists(tempDir))
        Directory.Delete(tempDir, recursive: true);
    }
  }

  [Fact]
  public void ViewModelUpdateAndDrawerState_HandlesSilentFailureVsAvailableAndToggle()
  {
    using var vm = new MainViewModel();

    Assert.True(vm.CanCheckForUpdates);
    Assert.False(vm.IsDrawerOpen);
    vm.ToggleDropdownMenu();
    Assert.True(vm.IsMenuOpen);
    vm.OpenAboutSection();
    Assert.True(vm.IsAboutOpen);
    vm.OpenAboutSection();
    Assert.False(vm.IsDrawerOpen);

    // Silent failure must leave status clean without interrupting UI.
    vm.ApplyUpdateCheckResult(
        new UpdateCheckResult(UpdateCheckStatus.Failed, null, "No network"),
        isSilent: true);
    Assert.Equal(string.Empty, vm.ManualCheckStatusText);
    Assert.False(vm.IsUpdateBannerVisible);

    // Manual failure shows concise status in About.
    vm.ApplyUpdateCheckResult(
        new UpdateCheckResult(UpdateCheckStatus.Failed, null, "No network"),
        isSilent: false);
    Assert.False(string.IsNullOrWhiteSpace(vm.ManualCheckStatusText));

    // Update available displays confirmation banner and badge.
    var release = new ReleaseAssetInfo(
        "v1.3.0",
        new Version(1, 3, 0),
        "HardwareMonitor-win-x64-self-contained.zip",
        "https://github.com/Danushka-Madushan/HardwareMonitor/releases/download/v1.3.0/HardwareMonitor-win-x64-self-contained.zip",
        1024,
        null,
        "https://github.com/Danushka-Madushan/HardwareMonitor/releases/tag/v1.3.0");

    vm.ApplyUpdateCheckResult(
        new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, release, null),
        isSilent: true);

    Assert.True(vm.HasPendingUpdate);
    Assert.True(vm.IsUpdateBannerVisible);
    Assert.True(vm.IsUpdateConfirmationVisible);
    Assert.Equal("Update v1.3.0 available", vm.UpdatePromptText);

    vm.DismissUpdateBanner();
    Assert.False(vm.IsUpdateBannerVisible);
    Assert.True(vm.HasPendingUpdate);
  }

  [Fact]
  public async Task CheckForUpdateAsync_PreCanceledToken_ThrowsOperationCanceledException()
  {
    var service = new UpdateService();
    using var cts = new CancellationTokenSource();
    cts.Cancel();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckForUpdateAsync(cts.Token));
  }

  [Fact]
  public Task CheckForUpdatesManualAsync_DuringInFlightCheck_DisablesCanCheckForUpdatesAndRestoresOnCompletion()
  {
    return RunWithDispatcherAsync(async dispatcher =>
    {
      var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var releaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var handler = new StubHttpMessageHandler(async (_, ct) =>
      {
        startedTcs.TrySetResult();
        await releaseTcs.Task.WaitAsync(ct);
        return new HttpResponseMessage(HttpStatusCode.InternalServerError);
      });

      using var vm = new MainViewModel(null, new UpdateService(handler));
      var changedProperties = new List<string?>();
      vm.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

      Assert.True(vm.CanCheckForUpdates);

      Task checkTask = vm.CheckForUpdatesManualAsync(dispatcher);
      await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

      Assert.True(vm.IsCheckingUpdates);
      Assert.False(vm.CanCheckForUpdates);

      releaseTcs.SetResult();
      await checkTask.WaitAsync(TimeSpan.FromSeconds(5));

      Assert.False(vm.IsCheckingUpdates);
      Assert.True(vm.CanCheckForUpdates);
      Assert.Equal("Unable to check for updates.", vm.ManualCheckStatusText);
      Assert.Contains(nameof(MainViewModel.IsCheckingUpdates), changedProperties);
      Assert.Contains(nameof(MainViewModel.CanCheckForUpdates), changedProperties);
    });
  }

  [Fact]
  public Task CheckForUpdatesManualAsync_DisposedMidFlight_AndDoubleDispose_DoNotThrow()
  {
    return RunWithDispatcherAsync(async dispatcher =>
    {
      var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var handler = new StubHttpMessageHandler(async (_, ct) =>
      {
        startedTcs.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
      });

      using var vm = new MainViewModel(null, new UpdateService(handler));

      Task checkTask = vm.CheckForUpdatesManualAsync(dispatcher);
      await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

      Assert.False(vm.CanCheckForUpdates);

      // Simulate window shutdown interrupting an active update check and double Dispose calls.
      vm.Dispose();
      vm.Dispose();

      await checkTask.WaitAsync(TimeSpan.FromSeconds(5));
    });
  }

  [Fact]
  public void DetectSelfContained_DistinguishesSingleFileUnpackedAndFrameworkDependent()
  {
    string tempDir = Path.Combine(Path.GetTempPath(), $"hm_sc_{Guid.NewGuid():N}");
    try
    {
      Directory.CreateDirectory(tempDir);

      // Single-file standalone: HardwareMonitor.dll is bundled inside the .exe.
      Assert.True(UpdateService.DetectSelfContained(tempDir));

      // Framework-dependent: HardwareMonitor.dll exists without bundled coreclr.dll.
      File.WriteAllText(Path.Combine(tempDir, "HardwareMonitor.dll"), string.Empty);
      Assert.False(UpdateService.DetectSelfContained(tempDir));

      // Unpacked self-contained: both HardwareMonitor.dll and coreclr.dll exist.
      File.WriteAllText(Path.Combine(tempDir, "coreclr.dll"), string.Empty);
      Assert.True(UpdateService.DetectSelfContained(tempDir));
    }
    finally
    {
      if (Directory.Exists(tempDir))
        Directory.Delete(tempDir, recursive: true);
    }
  }

  private static async Task RunWithDispatcherAsync(Func<Dispatcher, Task> body)
  {
    var ready = new ManualResetEventSlim();
    Dispatcher? dispatcher = null;
    var thread = new Thread(() =>
    {
      dispatcher = Dispatcher.CurrentDispatcher;
      ready.Set();
      Dispatcher.Run();
    })
    {
      IsBackground = true
    };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    ready.Wait();

    try
    {
      await body(dispatcher!);
    }
    finally
    {
      dispatcher!.InvokeShutdown();
      thread.Join(TimeSpan.FromSeconds(5));
      ready.Dispose();
    }
  }

  private sealed class StubHttpMessageHandler(
      Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
      : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
        => handler(request, cancellationToken);
  }
}
