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

public sealed class CodexProvider
{
    private const string Accent = "#10B981";
    public const string InstallDocsUrl = "https://developers.openai.com/codex/cli";

    public async Task<ProviderUsage> FetchAsync(CancellationToken ct)
    {
        var exe = ResolveExecutable();
        if (exe is null)
        {
            var logFallback = FetchFromLocalRollouts();
            if (logFallback is not null) return logFallback;

            return new ProviderUsage
            {
                Key = "codex",
                DisplayName = "GPT (Codex)",
                AccentHex = Accent,
                Status = ProviderStatus.NeedsSetup,
                Badge = "미설치",
                StatusMessage = "Codex(GPT)가 설치되지 않았습니다",
                Action = new ProviderAction
                {
                    Kind = ProviderActionKind.InstallCli,
                    Label = "설치 페이지",
                    Url = InstallDocsUrl
                }
            };
        }

        var live = await FetchFromAppServerAsync(exe, ct);
        if (live is not null && live.Buckets.Count > 0) return live;

        if (!await IsLoggedInAsync(exe, ct))
        {
            return new ProviderUsage
            {
                Key = "codex",
                DisplayName = "GPT (Codex)",
                AccentHex = Accent,
                Status = ProviderStatus.NeedsLogin,
                Badge = "로그인 필요",
                StatusMessage = "ChatGPT 계정으로 로그인해 주세요",
                Action = new ProviderAction
                {
                    Kind = ProviderActionKind.Login,
                    Label = "로그인",
                    Executable = exe,
                    Arguments = "login"
                }
            };
        }

        var fallback = FetchFromLocalRollouts();
        if (fallback is not null) return fallback;

        if (live is not null) return live;

        return new ProviderUsage
        {
            Key = "codex",
            DisplayName = "GPT (Codex)",
            AccentHex = Accent,
            Status = ProviderStatus.Waiting,
            Badge = "codex",
            StatusMessage = "사용량 정보를 아직 받지 못했습니다",
            Action = new ProviderAction
            {
                Kind = ProviderActionKind.Login,
                Label = "다시 로그인",
                Executable = exe,
                Arguments = "login"
            }
        };
    }

    private static async Task<bool> IsLoggedInAsync(string exe, CancellationToken ct)
    {
        try
        {
            var (code, stdout, stderr) = await ProcessRunner.RunAsync(exe, "login status", 6_000, ct);
            if (code != 0) return false;
            var combined = $"{stdout}\n{stderr}";
            return !RuntimeCompat.ContainsIgnoreCase(combined, "Not logged in");
        }
        catch
        {
            return true;
        }
    }

    private static async Task<ProviderUsage?> FetchFromAppServerAsync(string exe, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "app-server --stdio",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        try
        {
            proc.Start();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(12_000);
            using var reg = cts.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(); } catch { }
            });

            var initReq = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"ai-usage-widget\",\"version\":\"1.0.1\"}}}";
            await proc.StandardInput.WriteLineAsync(initReq);
            await proc.StandardInput.FlushAsync();

            var readSent = false;
            while (!cts.Token.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync();
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                var root = SimpleJson.ParseObject(line);
                if (root is null) continue;

                var id = SimpleJson.GetInt(root, "id");
                if (!id.HasValue) continue;

                if (id.Value == 1 && !readSent)
                {
                    readSent = true;
                    await proc.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"initialized\",\"params\":{}}");
                    await proc.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/rateLimits/read\",\"params\":{}}");
                    await proc.StandardInput.FlushAsync();
                }
                else if (id.Value == 2)
                {
                    var result = SimpleJson.GetObj(root, "result");
                    if (result is not null)
                    {
                        return ParseRateLimitsResult(result);
                    }
                    break;
                }
            }
        }
        catch
        {
            // Fall through to login check / rollout fallback
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
        }

        return null;
    }

    private static ProviderUsage ParseRateLimitsResult(Dictionary<string, object?> result)
    {
        var buckets = new List<QuotaBucket>();
        var single = SimpleJson.GetObj(result, "rateLimits");
        string? planType = SimpleJson.GetString(single, "planType");

        var byId = SimpleJson.GetObj(result, "rateLimitsByLimitId");
        if (byId is not null)
        {
            foreach (var kv in byId)
            {
                if (kv.Value is Dictionary<string, object?> limitObj)
                {
                    ExtractLimitObject(kv.Key, limitObj, buckets, ref planType);
                }
            }
        }
        else if (single is not null)
        {
            var id = SimpleJson.GetString(single, "limitId") ?? "codex";
            ExtractLimitObject(id, single, buckets, ref planType);
        }

        var ordered = buckets
            .OrderBy(b => b.IsSecondaryGroup ? 1 : 0)
            .ThenBy(b => b.Id.EndsWith("_5h", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        return new ProviderUsage
        {
            Key = "codex",
            DisplayName = "GPT (Codex)",
            AccentHex = Accent,
            Status = ordered.Count > 0 ? ProviderStatus.Ok : ProviderStatus.Waiting,
            Badge = string.IsNullOrWhiteSpace(planType) ? "codex" : planType!.ToUpperInvariant(),
            UpdatedAt = DateTimeOffset.Now,
            Buckets = ordered
        };
    }

    private static void ExtractLimitObject(string id, Dictionary<string, object?> obj, List<QuotaBucket> buckets, ref string? planType)
    {
        if (string.IsNullOrWhiteSpace(planType))
        {
            planType = SimpleJson.GetString(obj, "planType", "plan_type");
        }

        var limitName = SimpleJson.GetString(obj, "limitName", "limit_name");
        var prefix = string.Equals(id, "codex", StringComparison.OrdinalIgnoreCase)
            ? ""
            : (string.IsNullOrWhiteSpace(limitName) ? id : limitName!);
        var isSecondary = !string.IsNullOrWhiteSpace(prefix);

        foreach (var slot in new[] { "primary", "secondary" })
        {
            var win = SimpleJson.GetObj(obj, slot);
            if (win is null) continue;
            var used = SimpleJson.GetDouble(win, "usedPercent", "used_percent");
            if (!used.HasValue) continue;

            var mins = SimpleJson.GetInt(win, "windowDurationMins", "window_minutes");
            var resetsAtUnix = SimpleJson.GetLong(win, "resetsAt", "resets_at");
            DateTimeOffset? resetsAt = resetsAtUnix is > 0
                ? DateTimeOffset.FromUnixTimeSeconds(resetsAtUnix.Value)
                : null;

            var windowLabel = FormatWindowLabel(mins, slot == "primary" ? "Limit" : "Extra");
            var label = string.IsNullOrWhiteSpace(prefix) ? windowLabel : $"{prefix} {windowLabel}";
            var remainingPct = RuntimeCompat.Clamp(100.0 - used.Value, 0.0, 100.0);

            buckets.Add(new QuotaBucket
            {
                Id = $"{id}_{windowLabel}",
                Label = label,
                RemainingPercent = remainingPct,
                ResetsAt = resetsAt,
                IsSecondaryGroup = isSecondary
            });
        }
    }

    private static ProviderUsage? FetchFromLocalRollouts()
    {
        var sessionsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex", "sessions");
        if (!Directory.Exists(sessionsDir)) return null;

        try
        {
            var files = Directory.EnumerateFiles(sessionsDir, "rollout-*.jsonl", SearchOption.AllDirectories)
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .Take(4)
                .ToList();

            foreach (var fi in files)
            {
                var lines = ReadTailLines(fi.FullName, 512 * 1024);
                for (var i = lines.Count - 1; i >= 0; i--)
                {
                    if (lines[i].IndexOf("\"rate_limits\"", StringComparison.Ordinal) < 0) continue;
                    var root = SimpleJson.ParseObject(lines[i]);
                    if (root is null || SimpleJson.GetString(root, "type") != "event_msg") continue;
                    var payload = SimpleJson.GetObj(root, "payload");
                    if (payload is null || SimpleJson.GetString(payload, "type") != "token_count") continue;
                    var rl = SimpleJson.GetObj(payload, "rate_limits");
                    if (rl is null) continue;

                    var buckets = new List<QuotaBucket>();
                    string? planType = null;
                    ExtractLimitObject(SimpleJson.GetString(rl, "limit_id", "limitId") ?? "codex", rl, buckets, ref planType);
                    if (buckets.Count == 0) continue;

                    DateTimeOffset? at = null;
                    var ts = SimpleJson.GetString(root, "timestamp");
                    if (!string.IsNullOrWhiteSpace(ts) && DateTimeOffset.TryParse(ts, out var parsedAt))
                    {
                        at = parsedAt.ToLocalTime();
                    }

                    return new ProviderUsage
                    {
                        Key = "codex",
                        DisplayName = "GPT (Codex)",
                        AccentHex = Accent,
                        Status = ProviderStatus.Ok,
                        Badge = string.IsNullOrWhiteSpace(planType) ? "log" : planType!.ToUpperInvariant(),
                        UpdatedAt = at ?? fi.LastWriteTime,
                        Buckets = buckets
                    };
                }
            }
        }
        catch
        {
            // Ignore filesystem errors
        }

        return null;
    }

    private static List<string> ReadTailLines(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var len = (int)Math.Min(fs.Length, maxBytes);
        if (len <= 0) return new List<string>();
        fs.Seek(-len, SeekOrigin.End);
        var buf = new byte[len];
        var read = fs.Read(buf, 0, len);
        return Encoding.UTF8.GetString(buf, 0, read)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();
    }

    private static string FormatWindowLabel(int? minutes, string fallback)
    {
        if (!minutes.HasValue || minutes.Value <= 0) return fallback;
        if (minutes.Value % 1440 == 0) return $"{minutes.Value / 1440}d";
        if (minutes.Value % 60 == 0) return $"{minutes.Value / 60}h";
        return $"{minutes.Value}m";
    }

    public static string? ResolveExecutable()
    {
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "OpenAI", "Codex", "bin", "codex.exe");
        if (File.Exists(local)) return local;

        return ProcessRunner.FindOnPath("codex.exe");
    }
}
