using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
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
            return !combined.Contains("Not logged in", StringComparison.OrdinalIgnoreCase);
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

            var initReq = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"ai-usage-widget\",\"version\":\"1.0.0\"}}}";
            await proc.StandardInput.WriteLineAsync(initReq.AsMemory(), cts.Token);
            await proc.StandardInput.FlushAsync(cts.Token);

            var readSent = false;
            while (!cts.Token.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                JsonDocument? doc = null;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch
                {
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
                    {
                        continue;
                    }

                    var id = idEl.GetInt32();
                    if (id == 1 && !readSent)
                    {
                        readSent = true;
                        await proc.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"initialized\",\"params\":{}}".AsMemory(), cts.Token);
                        await proc.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"account/rateLimits/read\",\"params\":{}}".AsMemory(), cts.Token);
                        await proc.StandardInput.FlushAsync(cts.Token);
                    }
                    else if (id == 2)
                    {
                        if (root.TryGetProperty("result", out var result))
                        {
                            return ParseRateLimitsResult(result);
                        }
                        break;
                    }
                }
            }
        }
        catch
        {
            // Fall through to login check / rollout fallback
        }
        finally
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore cleanup failure
            }
        }

        return null;
    }

    private static ProviderUsage ParseRateLimitsResult(JsonElement result)
    {
        var buckets = new List<QuotaBucket>();
        string? planType = null;

        if (result.TryGetProperty("rateLimits", out var single) && single.ValueKind == JsonValueKind.Object)
        {
            if (single.TryGetProperty("planType", out var pt) && pt.ValueKind == JsonValueKind.String)
            {
                planType = pt.GetString();
            }
        }

        if (result.TryGetProperty("rateLimitsByLimitId", out var byId) && byId.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in byId.EnumerateObject())
            {
                ExtractLimitObject(prop.Name, prop.Value, buckets, ref planType);
            }
        }
        else if (result.TryGetProperty("rateLimits", out var rl) && rl.ValueKind == JsonValueKind.Object)
        {
            var id = rl.TryGetProperty("limitId", out var lEl) ? lEl.GetString() ?? "codex" : "codex";
            ExtractLimitObject(id, rl, buckets, ref planType);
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
            Badge = string.IsNullOrWhiteSpace(planType) ? "codex" : planType.ToUpperInvariant(),
            UpdatedAt = DateTimeOffset.Now,
            Buckets = ordered
        };
    }

    private static void ExtractLimitObject(string id, JsonElement obj, List<QuotaBucket> buckets, ref string? planType)
    {
        if (obj.ValueKind != JsonValueKind.Object) return;
        if (string.IsNullOrWhiteSpace(planType) &&
            TryGetString(obj, "planType", "plan_type") is { } pt)
        {
            planType = pt;
        }

        var limitName = TryGetString(obj, "limitName", "limit_name");
        var prefix = string.Equals(id, "codex", StringComparison.OrdinalIgnoreCase)
            ? ""
            : (string.IsNullOrWhiteSpace(limitName) ? id : limitName);
        var isSecondary = !string.IsNullOrWhiteSpace(prefix);

        foreach (var slot in new[] { "primary", "secondary" })
        {
            if (!obj.TryGetProperty(slot, out var win) || win.ValueKind != JsonValueKind.Object) continue;
            var used = TryGetDouble(win, "usedPercent", "used_percent");
            if (used is null) continue;

            var mins = TryGetInt(win, "windowDurationMins", "window_minutes");
            var resetsAtUnix = TryGetLong(win, "resetsAt", "resets_at");
            DateTimeOffset? resetsAt = resetsAtUnix is > 0
                ? DateTimeOffset.FromUnixTimeSeconds(resetsAtUnix.Value)
                : null;

            var windowLabel = FormatWindowLabel(mins, slot == "primary" ? "Limit" : "Extra");
            var label = string.IsNullOrWhiteSpace(prefix) ? windowLabel : $"{prefix} {windowLabel}";
            var remainingPct = Math.Clamp(100.0 - used.Value, 0.0, 100.0);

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
                var lines = ReadTailLines(fi.FullName, 1024 * 1024);
                for (var i = lines.Count - 1; i >= 0; i--)
                {
                    if (!lines[i].Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(lines[i]);
                        var root = doc.RootElement;
                        if (TryGetString(root, "type") != "event_msg") continue;
                        if (!root.TryGetProperty("payload", out var payload)) continue;
                        if (TryGetString(payload, "type") != "token_count") continue;
                        if (!payload.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != JsonValueKind.Object) continue;

                        var buckets = new List<QuotaBucket>();
                        string? planType = null;
                        ExtractLimitObject(TryGetString(rl, "limit_id", "limitId") ?? "codex", rl, buckets, ref planType);
                        if (buckets.Count == 0) continue;

                        DateTimeOffset? at = null;
                        if (TryGetString(root, "timestamp") is { } ts && DateTimeOffset.TryParse(ts, out var parsedAt))
                        {
                            at = parsedAt.ToLocalTime();
                        }

                        return new ProviderUsage
                        {
                            Key = "codex",
                            DisplayName = "GPT (Codex)",
                            AccentHex = Accent,
                            Status = ProviderStatus.Ok,
                            Badge = string.IsNullOrWhiteSpace(planType) ? "log" : planType.ToUpperInvariant(),
                            UpdatedAt = at ?? fi.LastWriteTime,
                            Buckets = buckets
                        };
                    }
                    catch
                    {
                        // Ignore malformed JSONL line
                    }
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
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private static string FormatWindowLabel(int? minutes, string fallback)
    {
        if (minutes is null or <= 0) return fallback;
        if (minutes % 1440 == 0) return $"{minutes / 1440}d";
        if (minutes % 60 == 0) return $"{minutes / 60}h";
        return $"{minutes}m";
    }

    private static string? TryGetString(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        return null;
    }

    private static double? TryGetDouble(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number)
                return v.GetDouble();
        }
        return null;
    }

    private static int? TryGetInt(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var iv))
                return iv;
        }
        return null;
    }

    private static long? TryGetLong(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var lv))
                return lv;
        }
        return null;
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
