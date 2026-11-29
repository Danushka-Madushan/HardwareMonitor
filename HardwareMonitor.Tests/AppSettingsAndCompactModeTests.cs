using System.IO;
using HardwareMonitor.Services;
using HardwareMonitor.ViewModels;
using Xunit;

namespace HardwareMonitor.Tests;

public sealed class AppSettingsAndCompactModeTests
{
  [Fact]
  public void AppSettingsService_SaveAndLoad_RoundtripsAndHandlesCorruptJson()
  {
    string tempDir = Path.Combine(Path.GetTempPath(), $"hm_settings_{Guid.NewGuid():N}");
    string settingsPath = Path.Combine(tempDir, "settings.json");

    try
    {
      AppSettings missing = AppSettingsService.Load(settingsPath);
      Assert.False(missing.IsCompactMode);

      AppSettingsService.Save(new AppSettings(IsCompactMode: true), settingsPath);
      AppSettings loaded = AppSettingsService.Load(settingsPath);
      Assert.True(loaded.IsCompactMode);

      File.WriteAllText(settingsPath, "{ not valid json");
      AppSettings corruptFallback = AppSettingsService.Load(settingsPath);
      Assert.False(corruptFallback.IsCompactMode);
    }
    finally
    {
      if (Directory.Exists(tempDir))
        Directory.Delete(tempDir, recursive: true);
    }
  }

  [Theory]
  [InlineData("NVIDIA GeForce GTX 660", "GTX 660")]
  [InlineData("NVIDIA GeForce RTX 4070 SUPER", "RTX 4070 SUPER")]
  [InlineData("AMD Radeon(TM) RX 7800 XT", "RX 7800 XT")]
  [InlineData("Intel(R) Arc(TM) A770 Graphics", "Arc A770 Graphics")]
  [InlineData(null, "GPU")]
  public void ViewModelFormatCompactGpuName_ShortensVendorPrefixForCompactBar(string? raw, string expected)
  {
    Assert.Equal(expected, MainViewModel.FormatCompactGpuName(raw));
  }

  [Fact]
  public void ViewModelToggleDisplayMode_FlipsStateClosesDrawerAndPersistsAcrossInstances()
  {
    string tempDir = Path.Combine(Path.GetTempPath(), $"hm_vm_mode_{Guid.NewGuid():N}");
    string settingsPath = Path.Combine(tempDir, "settings.json");

    try
    {
      using (var vm = new MainViewModel(settingsPath))
      {
        Assert.False(vm.IsCompactMode);
        Assert.True(vm.IsNormalMode);
        Assert.Equal("Compact Mode", vm.ToggleModeMenuText);

        vm.ToggleDropdownMenu();
        Assert.True(vm.IsMenuOpen);

        vm.ToggleDisplayMode();
        Assert.True(vm.IsCompactMode);
        Assert.False(vm.IsNormalMode);
        Assert.Equal("Normal Mode", vm.ToggleModeMenuText);
        Assert.False(vm.IsDrawerOpen);
      }

      // New instance loads the remembered Compact Mode automatically.
      using var reloaded = new MainViewModel(settingsPath);
      Assert.True(reloaded.IsCompactMode);
      Assert.False(reloaded.IsNormalMode);
      Assert.Equal("Normal Mode", reloaded.ToggleModeMenuText);

      reloaded.ToggleDisplayMode();
      Assert.False(reloaded.IsCompactMode);

      using var reloadedNormal = new MainViewModel(settingsPath);
      Assert.False(reloadedNormal.IsCompactMode);
    }
    finally
    {
      if (Directory.Exists(tempDir))
        Directory.Delete(tempDir, recursive: true);
    }
  }
}
