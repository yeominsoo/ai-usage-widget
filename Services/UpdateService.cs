using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace AiUsageWidget.Services;

public sealed record UpdateInfo(
    string TagName,
    Version Version,
    string DownloadUrl,
    string ReleasePageUrl,
    long AssetSizeBytes);

public sealed class UpdateService
{
    public const string RepoOwner = "yeominsoo";
    public const string RepoName = "ai-usage-widget";
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    private const string AssetFileName = "AiUsageWidget-win-x64.zip";

    private static readonly HttpClient ApiHttp = CreateHttpClient(TimeSpan.FromSeconds(12));
    private static readonly HttpClient DownloadHttp = CreateHttpClient(TimeSpan.FromMinutes(5));

    public static Version CurrentVersion
    {
        get
        {
            var infoVer = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer))
            {
                var clean = infoVer.Split('+', '-')[0];
                if (Version.TryParse(clean, out var parsed))
                {
                    return NormalizeVersion(parsed);
                }
            }

            return NormalizeVersion(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0));
        }
    }

    public static string CurrentVersionTag => $"v{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct)
    {
        try
        {
            using var res = await ApiHttp.GetAsync(LatestReleaseApiUrl, ct);
            if (!res.IsSuccessStatusCode) return null;

            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
            if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var releaseUrl = root.TryGetProperty("html_url", out var urlEl)
                ? urlEl.GetString() ?? $"https://github.com/{RepoOwner}/{RepoName}/releases"
                : $"https://github.com/{RepoOwner}/{RepoName}/releases";

            if (!TryParseTagVersion(tagName, out var remoteVersion)) return null;
            if (remoteVersion <= CurrentVersion) return null;

            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                if (!name.Equals(AssetFileName, StringComparison.OrdinalIgnoreCase)) continue;

                var dlUrl = asset.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() ?? "" : "";
                var size = asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sv) ? sv : 0L;
                if (!IsAllowedDownloadUrl(dlUrl)) continue;

                return new UpdateInfo(tagName, remoteVersion, dlUrl, releaseUrl, size);
            }
        }
        catch
        {
            // Offline or API rate limit: silently ignore background check errors
        }

        return null;
    }

    public async Task<(bool Success, string? ErrorMessage)> DownloadAndApplyAsync(
        UpdateInfo update,
        Action<int>? onProgressPercent,
        CancellationToken ct)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            return (false, "현재 실행 파일 경로를 찾을 수 없습니다.");
        }

        var installDir = Path.GetDirectoryName(currentExe)!;
        var stageDir = Path.Combine(Path.GetTempPath(), $"AiUsageWidget-update-{update.Version}-{Environment.ProcessId}");
        var zipPath = Path.Combine(stageDir, AssetFileName);
        var extractDir = Path.Combine(stageDir, "extracted");

        try
        {
            Directory.CreateDirectory(stageDir);

            using (var res = await DownloadHttp.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!res.IsSuccessStatusCode)
                {
                    return (false, $"다운로드 실패 (HTTP {(int)res.StatusCode})");
                }

                var totalBytes = res.Content.Headers.ContentLength ?? update.AssetSizeBytes;
                await using var netStream = await res.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                long received = 0;
                int lastReported = -1;
                int read;
                while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;
                    if (totalBytes > 0)
                    {
                        var pct = (int)Math.Clamp(received * 100L / totalBytes, 0, 100);
                        if (pct != lastReported)
                        {
                            lastReported = pct;
                            onProgressPercent?.Invoke(pct);
                        }
                    }
                }
            }

            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
            var newExe = Path.Combine(extractDir, Path.GetFileName(currentExe));
            if (!File.Exists(newExe))
            {
                return (false, "업데이트 파일 안에 AiUsageWidget.exe가 없습니다.");
            }

            var scriptPath = Path.Combine(stageDir, "apply-update.ps1");
            var script = BuildApplyScript(Environment.ProcessId, extractDir, installDir, currentExe, stageDir);
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            return (true, null);
        }
        catch (Exception ex)
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            return (false, $"업데이트 준비 실패: {ex.Message}");
        }
    }

    private static string BuildApplyScript(int pid, string extractDir, string installDir, string targetExe, string stageDir)
    {
        static string Esc(string s) => s.Replace("'", "''");
        return $@"
$ErrorActionPreference = 'SilentlyContinue'
$targetPid = {pid}
for ($i = 0; $i -lt 60; $i++) {{
  if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) {{ break }}
  Start-Sleep -Milliseconds 250
}}
Start-Sleep -Milliseconds 400

$src = '{Esc(extractDir)}'
$dst = '{Esc(installDir)}'
for ($attempt = 0; $attempt -lt 15; $attempt++) {{
  try {{
    Get-ChildItem -Path $src -Force | ForEach-Object {{
      Copy-Item -Path $_.FullName -Destination (Join-Path $dst $_.Name) -Recurse -Force -ErrorAction Stop
    }}
    break
  }} catch {{
    Start-Sleep -Milliseconds 400
  }}
}}

Start-Process -FilePath '{Esc(targetExe)}'
Start-Sleep -Seconds 2
Remove-Item -Path '{Esc(stageDir)}' -Recurse -Force -ErrorAction SilentlyContinue
";
    }

    private static bool TryParseTagVersion(string tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        var clean = tag.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (!Version.TryParse(clean, out var parsed)) return false;
        version = NormalizeVersion(parsed);
        return true;
    }

    private static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    private static bool IsAllowedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        return uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"AiUsageWidget/{CurrentVersionTag}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
