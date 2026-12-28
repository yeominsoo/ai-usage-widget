using System.Text.Json.Serialization;

namespace AiUsageWidget.Models;

public enum ProviderStatus
{
    Loading,
    Ok,
    Waiting,
    NeedsLogin,
    NeedsSetup,
    Error
}

public enum ProviderActionKind
{
    None,
    Login,
    InstallCli,
    InstallClaudeHook
}

public sealed class ProviderAction
{
    public ProviderActionKind Kind { get; init; } = ProviderActionKind.None;
    public string Label { get; init; } = "";
    public string? Executable { get; init; }
    public string? Arguments { get; init; }
    public string? Url { get; init; }
}

public sealed class QuotaBucket
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public double RemainingPercent { get; init; }
    public DateTimeOffset? ResetsAt { get; init; }
    public string? Detail { get; init; }
    public bool IsSecondaryGroup { get; init; }
}

public sealed class ProviderUsage
{
    public string Key { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string AccentHex { get; init; } = "#60A5FA";
    public ProviderStatus Status { get; init; } = ProviderStatus.Loading;
    public string? Badge { get; init; }
    public string? StatusMessage { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public List<QuotaBucket> Buckets { get; init; } = new();
    public ProviderAction? Action { get; init; }
}

public sealed class WidgetSettings
{
    [JsonPropertyName("left")]
    public double? Left { get; set; }

    [JsonPropertyName("top")]
    public double? Top { get; set; }

    [JsonPropertyName("topmost")]
    public bool Topmost { get; set; } = true;

    [JsonPropertyName("compact")]
    public bool Compact { get; set; } = false;

    [JsonPropertyName("opacity")]
    public double Opacity { get; set; } = 0.94;

    [JsonPropertyName("refreshSeconds")]
    public int RefreshSeconds { get; set; } = 60;
}

public sealed class ClaudeRateLimitsCache
{
    [JsonPropertyName("updated_at")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("last_seen_at")]
    public long LastSeenAtMs { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("session_id")]
    public string? SessionId { get; set; }

    [JsonPropertyName("cost_usd")]
    public double? CostUsd { get; set; }

    [JsonPropertyName("rate_limits")]
    public ClaudeRateLimitsPayload? RateLimits { get; set; }
}

public sealed class ClaudeRateLimitsPayload
{
    [JsonPropertyName("five_hour")]
    public ClaudeWindowLimit? FiveHour { get; set; }

    [JsonPropertyName("seven_day")]
    public ClaudeWindowLimit? SevenDay { get; set; }
}

public sealed class ClaudeWindowLimit
{
    [JsonPropertyName("used_percentage")]
    public double? UsedPercentage { get; set; }

    [JsonPropertyName("resets_at")]
    public long? ResetsAt { get; set; }
}
