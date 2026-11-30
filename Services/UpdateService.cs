using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace HardwareMonitor.Services;

public enum UpdateCheckStatus
{
  UpToDate,
  UpdateAvailable,
  Failed
}

public sealed record ReleaseAssetInfo(
    string TagName,
    Version Version,
    string AssetName,
    string DownloadUrl,
    long? ExpectedBytes,
    string? ExpectedSha256,
    string HtmlUrl);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    ReleaseAssetInfo? Release,
    string? ErrorMessage);

public sealed record UpdateDownloadProgress(
    double Percent,
    long BytesReceived,
    long? TotalBytes);

/// <summary>
/// Checks GitHub Releases for newer packages matching the running edition and architecture,
/// downloads and verifies the archive, and swaps the running Windows binary safely.
/// </summary>
public sealed class UpdateService
{
  public const string AuthorName = "Danushka-Madushan";
  public const string RepositoryUrl = "https://github.com/Danushka-Madushan/HardwareMonitor";
  private const string LatestReleaseApiUrl =
      "https://api.github.com/repos/Danushka-Madushan/HardwareMonitor/releases/latest";

  private static readonly HttpClient SharedHttpClient = CreateHttpClient();
  private readonly HttpClient _httpClient;

  public Version CurrentVersion { get; }
  public string RuntimeRid { get; }
  public bool IsSelfContained { get; }
  public string TargetAssetName { get; }

  public UpdateService() : this(SharedHttpClient)
  {
  }

  internal UpdateService(HttpMessageHandler handler) : this(CreateHttpClient(handler))
  {
  }

  private UpdateService(HttpClient httpClient)
  {
    _httpClient = httpClient;
    CurrentVersion = GetCurrentVersion();
    RuntimeRid = GetRuntimeRid(RuntimeInformation.ProcessArchitecture);
    IsSelfContained = DetectSelfContained();
    TargetAssetName = GetRuntimeAssetName(RuntimeInformation.ProcessArchitecture, IsSelfContained);
  }

  public string CurrentVersionDisplay => $"v{FormatVersion(CurrentVersion)}";

  public string RuntimeVariantDisplay =>
      $"{RuntimeRid} · {(IsSelfContained ? "Standalone" : "Lightweight")}";

  public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
  {
    try
    {
      using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

      using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
      using HttpResponseMessage response = await _httpClient
          .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
          .ConfigureAwait(false);

      if (!response.IsSuccessStatusCode)
      {
        return new UpdateCheckResult(
            UpdateCheckStatus.Failed,
            null,
            $"GitHub returned {(int)response.StatusCode}");
      }

      string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
      return ParseLatestReleaseJson(json, CurrentVersion, TargetAssetName);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      return new UpdateCheckResult(UpdateCheckStatus.Failed, null, ex.Message);
    }
  }

  public async Task<string> DownloadAndExtractUpdateAsync(
      ReleaseAssetInfo release,
      IProgress<UpdateDownloadProgress>? progress,
      CancellationToken ct)
  {
    string stagingRoot = Path.Combine(
        Path.GetTempPath(),
        $"HardwareMonitor-Update-{SanitizePathSegment(release.TagName)}-{Guid.NewGuid():N}");
    string zipPath = Path.Combine(stagingRoot, release.AssetName);
    string extractDir = Path.Combine(stagingRoot, "extracted");

    Directory.CreateDirectory(stagingRoot);

    try
    {
      using var request = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl);
      using HttpResponseMessage response = await _httpClient
          .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
          .ConfigureAwait(false);

      response.EnsureSuccessStatusCode();

      long? totalBytes = response.Content.Headers.ContentLength ?? release.ExpectedBytes;
      await using (Stream remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
      await using (var localStream = new FileStream(
                       zipPath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 81920,
                       useAsync: true))
      {
        byte[] buffer = new byte[81920];
        long totalRead = 0;
        int bytesRead;

        while ((bytesRead = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
          await localStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
          totalRead += bytesRead;

          double pct = totalBytes.HasValue && totalBytes.Value > 0
              ? Math.Clamp(totalRead / (double)totalBytes.Value * 100.0, 0.0, 100.0)
              : 0.0;
          progress?.Report(new UpdateDownloadProgress(pct, totalRead, totalBytes));
        }
      }

      progress?.Report(new UpdateDownloadProgress(100.0, new FileInfo(zipPath).Length, totalBytes));

      await VerifyAndExtractArchiveAsync(
          zipPath,
          release.ExpectedBytes,
          release.ExpectedSha256,
          extractDir,
          ct).ConfigureAwait(false);

      return extractDir;
    }
    catch
    {
      TryDeleteDirectory(stagingRoot);
      throw;
    }
  }

  public void LaunchUpdaterAndExit(string extractedDir)
  {
    string stagingRoot = Path.GetDirectoryName(extractedDir) ?? extractedDir;
    string targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    const string exeName = "HardwareMonitor.exe";

    string scriptPath = Path.Combine(stagingRoot, "apply-update.ps1");
    string scriptContent = BuildUpdaterScript(
        Environment.ProcessId,
        extractedDir,
        targetDir,
        exeName,
        stagingRoot);

    File.WriteAllText(scriptPath, scriptContent, Encoding.UTF8);

    var startInfo = new ProcessStartInfo
    {
      FileName = "powershell.exe",
      Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
      UseShellExecute = false,
      CreateNoWindow = true
    };

    Process.Start(startInfo);

    Application? app = Application.Current;
    if (app is not null)
    {
      app.Dispatcher.Invoke(() => app.Shutdown());
    }
  }

  internal static async Task VerifyAndExtractArchiveAsync(
      string zipPath,
      long? expectedBytes,
      string? expectedSha256,
      string extractDir,
      CancellationToken ct)
  {
    var fileInfo = new FileInfo(zipPath);
    if (!fileInfo.Exists || fileInfo.Length == 0)
      throw new InvalidDataException("Downloaded update archive is empty.");

    if (expectedBytes.HasValue && expectedBytes.Value > 0 && fileInfo.Length != expectedBytes.Value)
      throw new InvalidDataException("Downloaded update archive size mismatch.");

    if (!string.IsNullOrWhiteSpace(expectedSha256))
    {
      string expectedHex = NormalizeSha256Hex(expectedSha256);
      await using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
      byte[] hashBytes = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
      string actualHex = Convert.ToHexString(hashBytes);
      if (!string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Downloaded update archive SHA-256 verification failed.");
    }

    Directory.CreateDirectory(extractDir);
    ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

    string extractedExe = Path.Combine(extractDir, "HardwareMonitor.exe");
    if (!File.Exists(extractedExe))
      throw new FileNotFoundException("Updated package does not contain HardwareMonitor.exe.", extractedExe);
  }

  internal static UpdateCheckResult ParseLatestReleaseJson(
      string json,
      Version currentVersion,
      string targetAssetName)
  {
    try
    {
      using JsonDocument doc = JsonDocument.Parse(json);
      JsonElement root = doc.RootElement;

      if (root.TryGetProperty("draft", out JsonElement draftProp) && draftProp.GetBoolean())
        return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, null);

      string? tagName = root.TryGetProperty("tag_name", out JsonElement tagProp)
          ? tagProp.GetString()
          : null;
      if (!TryParseNormalizedVersion(tagName, out Version? releaseVersion))
        return new UpdateCheckResult(UpdateCheckStatus.Failed, null, "Invalid release version tag.");

      if (releaseVersion <= currentVersion)
        return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, null);

      string htmlUrl = root.TryGetProperty("html_url", out JsonElement htmlProp)
          ? htmlProp.GetString() ?? RepositoryUrl
          : RepositoryUrl;

      if (!root.TryGetProperty("assets", out JsonElement assetsProp) ||
          assetsProp.ValueKind != JsonValueKind.Array)
      {
        return new UpdateCheckResult(UpdateCheckStatus.Failed, null, "No release assets found.");
      }

      foreach (JsonElement asset in assetsProp.EnumerateArray())
      {
        string? name = asset.TryGetProperty("name", out JsonElement nameProp) ? nameProp.GetString() : null;
        if (!string.Equals(name, targetAssetName, StringComparison.OrdinalIgnoreCase))
          continue;

        string? downloadUrl = asset.TryGetProperty("browser_download_url", out JsonElement urlProp)
            ? urlProp.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(downloadUrl) ||
            !downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }

        long? size = asset.TryGetProperty("size", out JsonElement sizeProp) &&
                     sizeProp.ValueKind == JsonValueKind.Number
            ? sizeProp.GetInt64()
            : null;

        string? digest = asset.TryGetProperty("digest", out JsonElement digestProp)
            ? digestProp.GetString()
            : null;

        var info = new ReleaseAssetInfo(
            tagName!,
            releaseVersion,
            name!,
            downloadUrl,
            size,
            digest,
            htmlUrl);

        return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, info, null);
      }

      return new UpdateCheckResult(
          UpdateCheckStatus.Failed,
          null,
          $"Package {targetAssetName} not found in release.");
    }
    catch (JsonException ex)
    {
      return new UpdateCheckResult(UpdateCheckStatus.Failed, null, ex.Message);
    }
  }

  internal static bool TryParseNormalizedVersion(string? raw, out Version version)
  {
    version = new Version(0, 0, 0);
    if (string.IsNullOrWhiteSpace(raw))
      return false;

    string trimmed = raw.Trim();
    if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
      trimmed = trimmed[1..];

    int suffixIdx = trimmed.IndexOfAny(['+', '-']);
    if (suffixIdx >= 0)
      trimmed = trimmed[..suffixIdx];

    if (!Version.TryParse(trimmed, out Version? parsed))
      return false;

    version = NormalizeVersion(parsed);
    return true;
  }

  internal static Version NormalizeVersion(Version version)
  {
    return new Version(
        Math.Max(0, version.Major),
        Math.Max(0, version.Minor),
        Math.Max(0, version.Build));
  }

  internal static string FormatVersion(Version version)
  {
    Version normalized = NormalizeVersion(version);
    return $"{normalized.Major}.{normalized.Minor}.{normalized.Build}";
  }

  internal static string GetRuntimeRid(Architecture arch) => arch switch
  {
    Architecture.X86 => "win-x86",
    Architecture.Arm64 => "win-arm64",
    _ => "win-x64"
  };

  internal static string GetRuntimeAssetName(Architecture arch, bool isSelfContained)
  {
    string rid = GetRuntimeRid(arch);
    string edition = isSelfContained ? "self-contained" : "framework-dependent";
    return $"HardwareMonitor-{rid}-{edition}.zip";
  }

  internal static string BuildUpdaterScript(
      int processId,
      string sourceDir,
      string targetDir,
      string executableName,
      string stagingRoot)
  {
    static string Esc(string value) => value.Replace("'", "''");

    return $$"""
        $ErrorActionPreference = 'Stop'
        $targetPid = {{processId}}
        $sourceDir = '{{Esc(sourceDir)}}'
        $targetDir = '{{Esc(targetDir)}}'
        $exeName = '{{Esc(executableName)}}'
        $stagingRoot = '{{Esc(stagingRoot)}}'

        for ($i = 0; $i -lt 60; $i++) {
          if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }
          Start-Sleep -Milliseconds 250
        }

        $copied = $false
        for ($attempt = 0; $attempt -lt 10; $attempt++) {
          try {
            Copy-Item -Path (Join-Path $sourceDir '*') -Destination $targetDir -Recurse -Force
            $copied = $true
            break
          } catch {
            Start-Sleep -Milliseconds 300
          }
        }

        if ($copied) {
          $exePath = Join-Path $targetDir $exeName
          if (Test-Path $exePath) {
            Start-Process -FilePath $exePath -WorkingDirectory $targetDir
          }
        }

        Start-Sleep -Milliseconds 300
        Remove-Item -Path $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
        """;
  }

  private static Version GetCurrentVersion()
  {
    var asm = Assembly.GetExecutingAssembly();
    string? infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    if (TryParseNormalizedVersion(infoVersion, out Version parsed))
      return parsed;

    return NormalizeVersion(asm.GetName().Version ?? new Version(1, 0, 0));
  }

  private static bool DetectSelfContained() => DetectSelfContained(AppContext.BaseDirectory);

  internal static bool DetectSelfContained(string baseDirectory)
  {
    string sidecarDll = Path.Combine(baseDirectory, "HardwareMonitor.dll");
    if (!File.Exists(sidecarDll))
      return true;

    string bundledCoreClr = Path.Combine(baseDirectory, "coreclr.dll");
    return File.Exists(bundledCoreClr);
  }

  private static string NormalizeSha256Hex(string digest)
  {
    const string prefix = "sha256:";
    string trimmed = digest.Trim();
    if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
      return trimmed[prefix.Length..].Trim();

    return trimmed;
  }

  private static string SanitizePathSegment(string input)
  {
    var sb = new StringBuilder(input.Length);
    foreach (char c in input)
    {
      sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
    }
    return sb.ToString();
  }

  private static void TryDeleteDirectory(string path)
  {
    try
    {
      if (Directory.Exists(path))
        Directory.Delete(path, recursive: true);
    }
    catch
    {
      // Best-effort temp cleanup.
    }
  }

  private static HttpClient CreateHttpClient(HttpMessageHandler? handler = null)
  {
    var client = handler is null
        ? new HttpClient()
        : new HttpClient(handler, disposeHandler: false);
    client.Timeout = TimeSpan.FromMinutes(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("HardwareMonitor/1.2");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    return client;
  }
}
