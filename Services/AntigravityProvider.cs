using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using AiUsageWidget.Models;

namespace AiUsageWidget.Services;

public sealed class AntigravityProvider
{
    private const string Accent = "#60A5FA";
    public const string InstallDocsUrl = "https://antigravity.google/docs/cli/reference";

    public async Task<ProviderUsage> FetchAsync(CancellationToken ct)
    {
        var exe = ResolveExecutable();
        if (exe is null)
        {
            return new ProviderUsage
            {
                Key = "antigravity",
                DisplayName = "Antigravity",
                AccentHex = Accent,
                Status = ProviderStatus.NeedsSetup,
                Badge = "미설치",
                StatusMessage = "Antigravity(agy)가 설치되지 않았습니다",
                Action = new ProviderAction
                {
                    Kind = ProviderActionKind.InstallCli,
                    Label = "설치 페이지",
                    Url = InstallDocsUrl
                }
            };
        }

        try
        {
            var (exitCode, stdout, stderr) = await ProcessRunner.RunAsync(
                exe,
                "usage --json",
                timeoutMs: 15_000,
                ct);

            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                if (!await IsLoggedInAsync(exe, ct))
                {
                    return NeedsLoginCard(exe);
                }

                var err = FirstLine(stderr) ?? $"exit {exitCode}";
                return new ProviderUsage
                {
                    Key = "antigravity",
                    DisplayName = "Antigravity",
                    AccentHex = Accent,
                    Status = ProviderStatus.Error,
                    Badge = "agy",
                    StatusMessage = err,
                    Action = new ProviderAction
                    {
                        Kind = ProviderActionKind.Login,
                        Label = "다시 로그인",
                        Executable = exe,
                        Arguments = "login"
                    }
                };
            }

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            if (!root.TryGetProperty("command", out var cmd) ||
                !cmd.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("groups", out var groups) ||
                groups.ValueKind != JsonValueKind.Array)
            {
                if (!await IsLoggedInAsync(exe, ct))
                {
                    return NeedsLoginCard(exe);
                }

                return new ProviderUsage
                {
                    Key = "antigravity",
                    DisplayName = "Antigravity",
                    AccentHex = Accent,
                    Status = ProviderStatus.Error,
                    Badge = "agy",
                    StatusMessage = "agy 응답 형식을 해석할 수 없습니다"
                };
            }

            var buckets = new List<QuotaBucket>();
            foreach (var group in groups.EnumerateArray())
            {
                var groupName = group.TryGetProperty("name", out var gn) ? gn.GetString() ?? "" : "";
                var isThirdParty = groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase) ||
                                   groupName.Contains("GPT", StringComparison.OrdinalIgnoreCase);
                var shortGroup = isThirdParty ? "Claude/GPT" : "Gemini";

                if (!group.TryGetProperty("buckets", out var groupBuckets) ||
                    groupBuckets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var parsed = new List<(int Order, QuotaBucket Bucket)>();
                foreach (var b in groupBuckets.EnumerateArray())
                {
                    var id = b.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    var window = b.TryGetProperty("window", out var wEl) ? wEl.GetString() ?? "" : "";
                    if (!b.TryGetProperty("remaining_fraction", out var fracEl) ||
                        fracEl.ValueKind != JsonValueKind.Number)
                    {
                        continue;
                    }

                    var remainingPct = Math.Clamp(fracEl.GetDouble() * 100.0, 0.0, 100.0);
                    DateTimeOffset? resetTime = null;
                    if (b.TryGetProperty("reset_time", out var rtEl) && rtEl.ValueKind == JsonValueKind.String)
                    {
                        var raw = rtEl.GetString();
                        if (!string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, out var dto))
                        {
                            resetTime = dto;
                        }
                    }

                    var windowLabel = window.ToLowerInvariant() switch
                    {
                        "5h" => "5h",
                        "weekly" => "7d",
                        _ => string.IsNullOrWhiteSpace(window) ? "limit" : window
                    };

                    var order = window.Equals("5h", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                    parsed.Add((order, new QuotaBucket
                    {
                        Id = id,
                        Label = $"{shortGroup} {windowLabel}",
                        RemainingPercent = remainingPct,
                        ResetsAt = resetTime,
                        IsSecondaryGroup = isThirdParty
                    }));
                }

                buckets.AddRange(parsed.OrderBy(x => x.Order).Select(x => x.Bucket));
            }

            return new ProviderUsage
            {
                Key = "antigravity",
                DisplayName = "Antigravity",
                AccentHex = Accent,
                Status = buckets.Count > 0 ? ProviderStatus.Ok : ProviderStatus.Waiting,
                Badge = "agy",
                UpdatedAt = DateTimeOffset.Now,
                Buckets = buckets
            };
        }
        catch (Exception ex)
        {
            return new ProviderUsage
            {
                Key = "antigravity",
                DisplayName = "Antigravity",
                AccentHex = Accent,
                Status = ProviderStatus.Error,
                Badge = "agy",
                StatusMessage = FirstLine(ex.Message) ?? "agy 조회 실패"
            };
        }
    }

    private static async Task<bool> IsLoggedInAsync(string exe, CancellationToken ct)
    {
        try
        {
            var (code, _, _) = await ProcessRunner.RunAsync(exe, "login --status", 6_000, ct);
            return code == 0;
        }
        catch
        {
            return true;
        }
    }

    private static ProviderUsage NeedsLoginCard(string exe) => new()
    {
        Key = "antigravity",
        DisplayName = "Antigravity",
        AccentHex = Accent,
        Status = ProviderStatus.NeedsLogin,
        Badge = "로그인 필요",
        StatusMessage = "Google 계정으로 로그인해 주세요",
        Action = new ProviderAction
        {
            Kind = ProviderActionKind.Login,
            Label = "로그인",
            Executable = exe,
            Arguments = "login"
        }
    };

    public static string? ResolveExecutable()
    {
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "agy", "bin", "agy.exe");
        if (File.Exists(local)) return local;

        return ProcessRunner.FindOnPath("agy.exe");
    }

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
    }
}

internal static class ProcessRunner
{
    public static string? FindOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries
            }
        }
        return null;
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string fileName,
        string arguments,
        int timeoutMs,
        CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        proc.Start();
        proc.StandardInput.Close();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(fileName)} timed out");
        }

        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }
}
