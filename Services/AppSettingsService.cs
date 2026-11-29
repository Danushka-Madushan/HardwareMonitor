using System.IO;
using System.Text.Json;

namespace HardwareMonitor.Services;

public sealed record AppSettings(bool IsCompactMode = false);

/// <summary>
/// Persists lightweight user preferences under %LocalAppData%\HardwareMonitor\settings.json
/// so settings survive portable moves and self-updates.
/// </summary>
public static class AppSettingsService
{
  private static readonly JsonSerializerOptions SerializerOptions = new()
  {
    WriteIndented = true
  };

  public static string DefaultFilePath => Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "HardwareMonitor",
      "settings.json");

  public static AppSettings Load(string? filePath = null)
  {
    string path = filePath ?? DefaultFilePath;
    try
    {
      if (!File.Exists(path))
        return new AppSettings();

      string json = File.ReadAllText(path);
      if (string.IsNullOrWhiteSpace(json))
        return new AppSettings();

      return JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions) ?? new AppSettings();
    }
    catch
    {
      return new AppSettings();
    }
  }

  public static void Save(AppSettings settings, string? filePath = null)
  {
    string path = filePath ?? DefaultFilePath;
    try
    {
      string? dir = Path.GetDirectoryName(path);
      if (!string.IsNullOrEmpty(dir))
        Directory.CreateDirectory(dir);

      string json = JsonSerializer.Serialize(settings, SerializerOptions);
      File.WriteAllText(path, json);
    }
    catch
    {
      // Non-fatal: failing to persist preferences must not disrupt monitoring.
    }
  }
}
