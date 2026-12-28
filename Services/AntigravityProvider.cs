using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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

            var root = SimpleJson.ParseObject(stdout);
            var cmd = SimpleJson.GetObj(root, "command");
            var data = SimpleJson.GetObj(cmd, "data");
            var groups = SimpleJson.GetList(data, "groups");
            if (groups is null)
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
            foreach (var item in groups)
            {
                var group = item as Dictionary<string, object?>;
                if (group is null) continue;

                var groupName = SimpleJson.GetString(group, "name") ?? "";
                var isThirdParty = RuntimeCompat.ContainsIgnoreCase(groupName, "Claude") ||
                                   RuntimeCompat.ContainsIgnoreCase(groupName, "GPT");
                var shortGroup = isThirdParty ? "Claude/GPT" : "Gemini";

                var groupBuckets = SimpleJson.GetList(group, "buckets");
                if (groupBuckets is null) continue;

                var parsed = new List<(int Order, QuotaBucket Bucket)>();
                foreach (var bObj in groupBuckets)
                {
                    var b = bObj as Dictionary<string, object?>;
                    if (b is null) continue;

                    var frac = SimpleJson.GetDouble(b, "remaining_fraction");
                    if (!frac.HasValue) continue;

                    var id = SimpleJson.GetString(b, "id") ?? "";
                    var window = SimpleJson.GetString(b, "window") ?? "";
                    var remainingPct = RuntimeCompat.Clamp(frac.Value * 100.0, 0.0, 100.0);

                    DateTimeOffset? resetTime = null;
                    var rawReset = SimpleJson.GetString(b, "reset_time");
                    if (!string.IsNullOrWhiteSpace(rawReset) && DateTimeOffset.TryParse(rawReset, out var dto))
                    {
                        resetTime = dto;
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
        return text!.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .FirstOrDefault(s => s.Length > 0);
    }
}

internal static class ProcessRunner
{
    public static string? FindOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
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

    public static Task WaitForExitAsync(Process proc, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => tcs.TrySetResult(true);
        if (proc.HasExited)
        {
            tcs.TrySetResult(true);
            return tcs.Task;
        }

        var reg = ct.Register(() => tcs.TrySetCanceled());
        tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        return tcs.Task;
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
        try { proc.StandardInput.Close(); } catch { }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        try
        {
            await WaitForExitAsync(proc, cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            throw new TimeoutException($"{Path.GetFileName(fileName)} timed out");
        }

        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }
}
