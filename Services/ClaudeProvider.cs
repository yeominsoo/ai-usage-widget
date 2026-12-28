using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiUsageWidget.Models;

namespace AiUsageWidget.Services;

public sealed class ClaudeProvider
{
    private const string Accent = "#E8915B";
    public const string InstallDocsUrl = "https://docs.anthropic.com/en/docs/claude-code/overview";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMilliseconds(400) };

    private static readonly Regex UsageLineRegex = new(
        @"^(?<title>[^:\r\n]+?):\s*(?<pct>\d+(?:\.\d+)?)%\s*(?<kind>used|remaining)(?<rest>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ResetsRegex = new(
        @"resets?\s+(?<when>[^(\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] DateFormats =
    {
        "MMM d, yyyy, h:mmtt",
        "MMM d, yyyy, htt",
        "MMM d, h:mmtt",
        "MMM d, htt",
        "MMMM d, yyyy, h:mmtt",
        "MMMM d, yyyy, htt",
        "MMMM d, h:mmtt",
        "MMMM d, htt",
        "h:mmtt",
        "htt"
    };

    private ProviderUsage? _lastLiveSuccess;
    private DateTimeOffset _lastLiveAt = DateTimeOffset.MinValue;
    private string? _cachedPlanBadge;

    public static string DataDirectory
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("AI_USAGE_WIDGET_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiUsageWidget");
        }
    }

    public static string CacheFilePath => Path.Combine(DataDirectory, "claude-rate-limits.json");

    public async Task<ProviderUsage> FetchAsync(CancellationToken ct)
    {
        var exe = ResolveExecutable();

        // 1. Primary path: live official CLI `claude -p "/usage"` (0 tokens, works even when using Claude Desktop / Web!)
        if (exe is not null)
        {
            var live = await FetchFromCliUsageAsync(exe, ct);
            if (live is not null)
            {
                _lastLiveSuccess = live;
                _lastLiveAt = DateTimeOffset.Now;
                return live;
            }
        }

        // 2. Fallback: statusLine cache or local AgentDashboard cache
        var fromCache = await TryFetchFromCacheAsync(ct);
        if (fromCache is not null)
        {
            return fromCache;
        }

        // 3. Keep last live result briefly on transient CLI hiccups (< 15 min)
        if (_lastLiveSuccess is not null && DateTimeOffset.Now - _lastLiveAt < TimeSpan.FromMinutes(15))
        {
            return _lastLiveSuccess;
        }

        // 4. Diagnose setup / login state clearly
        if (exe is null)
        {
            return new ProviderUsage
            {
                Key = "claude",
                DisplayName = "Claude",
                AccentHex = Accent,
                Status = ProviderStatus.NeedsSetup,
                Badge = "미설치",
                StatusMessage = "Claude Code가 설치되지 않았습니다",
                Action = new ProviderAction
                {
                    Kind = ProviderActionKind.InstallCli,
                    Label = "설치 페이지",
                    Url = InstallDocsUrl
                }
            };
        }

        var auth = await CheckAuthStatusAsync(exe, ct);
        if (auth is { LoggedIn: false })
        {
            return new ProviderUsage
            {
                Key = "claude",
                DisplayName = "Claude",
                AccentHex = Accent,
                Status = ProviderStatus.NeedsLogin,
                Badge = "로그인 필요",
                StatusMessage = "Claude 계정으로 로그인해 주세요",
                Action = new ProviderAction
                {
                    Kind = ProviderActionKind.Login,
                    Label = "로그인",
                    Executable = exe,
                    Arguments = "auth login"
                }
            };
        }

        var badge = !string.IsNullOrWhiteSpace(auth?.SubscriptionType) ? auth.SubscriptionType.ToUpperInvariant() : "claude";
        return new ProviderUsage
        {
            Key = "claude",
            DisplayName = "Claude",
            AccentHex = Accent,
            Status = ProviderStatus.Waiting,
            Badge = badge,
            StatusMessage = "현재 요금제에서 잔여 한도 정보를 받지 못했습니다",
            Action = new ProviderAction
            {
                Kind = ProviderActionKind.Login,
                Label = "다시 로그인",
                Executable = exe,
                Arguments = "auth login"
            }
        };
    }

    private async Task<ProviderUsage?> FetchFromCliUsageAsync(string exe, CancellationToken ct)
    {
        try
        {
            var (exitCode, stdout, _) = await ProcessRunner.RunAsync(
                exe,
                "-p \"/usage\" --no-session-persistence --tools \"\" --safe-mode --output-format json",
                timeoutMs: 15_000,
                ct);

            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return null;
            }

            string textToParse = stdout;
            try
            {
                using var doc = JsonDocument.Parse(stdout);
                var root = doc.RootElement;
                if (root.TryGetProperty("is_error", out var isErr) && isErr.ValueKind == JsonValueKind.True)
                {
                    return null;
                }
                if (root.TryGetProperty("result", out var resEl) && resEl.ValueKind == JsonValueKind.String)
                {
                    textToParse = resEl.GetString() ?? "";
                }
            }
            catch
            {
                // Fall back to parsing plain stdout text directly
            }

            var buckets = ParseUsageText(textToParse);
            if (buckets.Count == 0)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(_cachedPlanBadge))
            {
                var auth = await CheckAuthStatusAsync(exe, ct);
                if (!string.IsNullOrWhiteSpace(auth?.SubscriptionType))
                {
                    _cachedPlanBadge = auth.SubscriptionType.ToUpperInvariant();
                }
            }

            return new ProviderUsage
            {
                Key = "claude",
                DisplayName = "Claude",
                AccentHex = Accent,
                Status = ProviderStatus.Ok,
                Badge = string.IsNullOrWhiteSpace(_cachedPlanBadge) ? "claude" : _cachedPlanBadge,
                UpdatedAt = DateTimeOffset.Now,
                Buckets = buckets
            };
        }
        catch
        {
            return null;
        }
    }

    public static List<QuotaBucket> ParseUsageText(string text)
    {
        var buckets = new List<QuotaBucket>();
        if (string.IsNullOrWhiteSpace(text)) return buckets;

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            // Stop at the diagnostic breakdown section ("What's contributing to your usage?")
            if (line.StartsWith("What's contributing", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            var match = UsageLineRegex.Match(line);
            if (!match.Success) continue;

            var title = match.Groups["title"].Value.Trim();
            if (!double.TryParse(match.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pctVal))
            {
                continue;
            }

            var isRemaining = match.Groups["kind"].Value.Equals("remaining", StringComparison.OrdinalIgnoreCase);
            var remainingPct = Math.Clamp(isRemaining ? pctVal : 100.0 - pctVal, 0.0, 100.0);

            DateTimeOffset? resetsAt = null;
            var rest = match.Groups["rest"].Value;
            var resetMatch = ResetsRegex.Match(rest);
            if (resetMatch.Success)
            {
                resetsAt = TryParseResetTime(resetMatch.Groups["when"].Value.Trim());
            }

            var (id, label, isSecondary) = MapBucketLabel(title);
            if (string.IsNullOrWhiteSpace(label)) continue;

            buckets.Add(new QuotaBucket
            {
                Id = id,
                Label = label,
                RemainingPercent = remainingPct,
                ResetsAt = resetsAt,
                IsSecondaryGroup = isSecondary
            });
        }

        return buckets;
    }

    private static (string Id, string Label, bool IsSecondary) MapBucketLabel(string title)
    {
        if (title.Contains("Current session", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("5-hour", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("5h", StringComparison.OrdinalIgnoreCase))
        {
            return ("five_hour", "5h", false);
        }

        if (title.Contains("Current week", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("Weekly", StringComparison.OrdinalIgnoreCase))
        {
            var parenStart = title.IndexOf('(');
            var parenEnd = title.IndexOf(')');
            if (parenStart >= 0 && parenEnd > parenStart)
            {
                var scope = title[(parenStart + 1)..parenEnd].Trim();
                if (scope.Equals("all models", StringComparison.OrdinalIgnoreCase))
                {
                    return ("seven_day", "7d", false);
                }
                return ($"seven_day_{scope.ToLowerInvariant()}", $"7d ({scope})", true);
            }
            return ("seven_day", "7d", false);
        }

        return ("", "", false);
    }

    private static DateTimeOffset? TryParseResetTime(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = Regex.Replace(raw, @"\s+", " ").Trim().TrimEnd(',', '.', '·');
        var now = DateTime.Now;

        foreach (var fmt in DateFormats)
        {
            if (DateTime.TryParseExact(clean, fmt, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
            {
                if (!fmt.Contains("yyyy", StringComparison.Ordinal))
                {
                    if (!fmt.Contains("MMM", StringComparison.Ordinal))
                    {
                        // Time-only (e.g., "1:10pm"): use today, or tomorrow if already passed
                        var candidate = new DateTime(now.Year, now.Month, now.Day, parsed.Hour, parsed.Minute, 0, DateTimeKind.Local);
                        if (candidate <= now.AddMinutes(-1)) candidate = candidate.AddDays(1);
                        return new DateTimeOffset(candidate);
                    }
                    else
                    {
                        // Month + day without year (e.g., "Dec 28, 1:10pm")
                        var candidate = new DateTime(now.Year, parsed.Month, parsed.Day, parsed.Hour, parsed.Minute, 0, DateTimeKind.Local);
                        if (candidate < now.AddDays(-30)) candidate = candidate.AddYears(1);
                        return new DateTimeOffset(candidate);
                    }
                }

                return new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Local));
            }
        }

        if (DateTimeOffset.TryParse(clean, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var fallback))
        {
            return fallback;
        }

        return null;
    }

    private async Task<ProviderUsage?> TryFetchFromCacheAsync(CancellationToken ct)
    {
        ClaudeRateLimitsCache? cached = TryReadCache();
        var fromOffice = await TryReadFromAgentDashboardAsync(ct);
        if (fromOffice is not null && (cached is null || fromOffice.UpdatedAtMs > cached.UpdatedAtMs))
        {
            cached = fromOffice;
        }

        if (cached?.RateLimits is null) return null;

        var buckets = new List<QuotaBucket>();
        AddWindow(buckets, "five_hour", "5h", cached.RateLimits.FiveHour);
        AddWindow(buckets, "seven_day", "7d", cached.RateLimits.SevenDay);
        if (buckets.Count == 0) return null;

        var updatedAt = cached.UpdatedAtMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(cached.UpdatedAtMs).ToLocalTime()
            : (DateTimeOffset?)null;

        return new ProviderUsage
        {
            Key = "claude",
            DisplayName = "Claude",
            AccentHex = Accent,
            Status = ProviderStatus.Ok,
            Badge = string.IsNullOrWhiteSpace(cached.Model) ? "cache" : ShortModel(cached.Model),
            UpdatedAt = updatedAt,
            Buckets = buckets
        };
    }

    private sealed record ClaudeAuthInfo(bool LoggedIn, string? SubscriptionType, string? Email);

    private static async Task<ClaudeAuthInfo?> CheckAuthStatusAsync(string exe, CancellationToken ct)
    {
        try
        {
            var (code, stdout, _) = await ProcessRunner.RunAsync(exe, "auth status", 8_000, ct);
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return code == 0 ? new ClaudeAuthInfo(true, null, null) : new ClaudeAuthInfo(false, null, null);
            }

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var loggedIn = root.TryGetProperty("loggedIn", out var li) && li.ValueKind == JsonValueKind.True;
            var sub = root.TryGetProperty("subscriptionType", out var st) && st.ValueKind == JsonValueKind.String
                ? st.GetString()
                : null;
            var email = root.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String
                ? em.GetString()
                : null;
            return new ClaudeAuthInfo(loggedIn, sub, email);
        }
        catch
        {
            return null;
        }
    }

    private static void AddWindow(List<QuotaBucket> list, string id, string label, ClaudeWindowLimit? window)
    {
        if (window?.UsedPercentage is null) return;
        var remaining = Math.Clamp(100.0 - window.UsedPercentage.Value, 0.0, 100.0);
        DateTimeOffset? resetsAt = window.ResetsAt is > 0
            ? DateTimeOffset.FromUnixTimeSeconds(window.ResetsAt.Value)
            : null;

        list.Add(new QuotaBucket
        {
            Id = id,
            Label = label,
            RemainingPercent = remaining,
            ResetsAt = resetsAt
        });
    }

    private static ClaudeRateLimitsCache? TryReadCache()
    {
        try
        {
            if (!File.Exists(CacheFilePath)) return null;
            using var fs = new FileStream(CacheFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return JsonSerializer.Deserialize<ClaudeRateLimitsCache>(fs);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<ClaudeRateLimitsCache?> TryReadFromAgentDashboardAsync(CancellationToken ct)
    {
        try
        {
            using var res = await Http.GetAsync("http://127.0.0.1:8770/api/state", ct);
            if (!res.IsSuccessStatusCode) return null;
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("rl", out var rl) ||
                !rl.TryGetProperty("claude", out var claude) ||
                claude.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var at = claude.TryGetProperty("at", out var atEl) && atEl.TryGetInt64(out var atVal)
                ? atVal
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var payload = new ClaudeRateLimitsPayload
            {
                FiveHour = ParseOfficeWindow(claude, "five_hour"),
                SevenDay = ParseOfficeWindow(claude, "seven_day")
            };
            if (payload.FiveHour is null && payload.SevenDay is null) return null;

            return new ClaudeRateLimitsCache
            {
                UpdatedAtMs = at,
                LastSeenAtMs = at,
                RateLimits = payload
            };
        }
        catch
        {
            return null;
        }
    }

    private static ClaudeWindowLimit? ParseOfficeWindow(JsonElement parent, string key)
    {
        if (!parent.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty("used_percentage", out var usedEl) || usedEl.ValueKind != JsonValueKind.Number) return null;
        long? resets = el.TryGetProperty("resets_at", out var rEl) && rEl.TryGetInt64(out var rv) ? rv : null;
        return new ClaudeWindowLimit
        {
            UsedPercentage = usedEl.GetDouble(),
            ResetsAt = resets
        };
    }

    private static string ShortModel(string model)
    {
        var clean = model.Replace("Claude ", "", StringComparison.OrdinalIgnoreCase).Trim();
        return clean.Length > 14 ? clean[..14] : clean;
    }

    public static string? ResolveExecutable()
    {
        var localBin = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "bin", "claude.exe");
        if (File.Exists(localBin)) return localBin;

        var npmGlobal = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm", "claude.cmd");
        if (File.Exists(npmGlobal)) return npmGlobal;

        return ProcessRunner.FindOnPath("claude.exe") ?? ProcessRunner.FindOnPath("claude.cmd");
    }
}
