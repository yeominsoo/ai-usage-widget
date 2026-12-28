using System;
using System.Collections.Generic;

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
    public ProviderActionKind Kind { get; set; } = ProviderActionKind.None;
    public string Label { get; set; } = "";
    public string? Executable { get; set; }
    public string? Arguments { get; set; }
    public string? Url { get; set; }
}

public sealed class QuotaBucket
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public double RemainingPercent { get; set; }
    public DateTimeOffset? ResetsAt { get; set; }
    public string? Detail { get; set; }
    public bool IsSecondaryGroup { get; set; }
}

public sealed class ProviderUsage
{
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string AccentHex { get; set; } = "#60A5FA";
    public ProviderStatus Status { get; set; } = ProviderStatus.Loading;
    public string? Badge { get; set; }
    public string? StatusMessage { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public List<QuotaBucket> Buckets { get; set; } = new();
    public ProviderAction? Action { get; set; }
}

public sealed class WidgetSettings
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool Topmost { get; set; } = true;
    public bool Compact { get; set; } = false;
    public double Opacity { get; set; } = 0.94;
    public int RefreshSeconds { get; set; } = 120;
    public bool ShowAntigravity { get; set; } = true;
    public bool ShowCodex { get; set; } = true;
    public bool ShowClaude { get; set; } = true;
    public bool NotifyLowQuota { get; set; } = true;

    public bool IsProviderVisible(string key) => key.ToLowerInvariant() switch
    {
        "antigravity" => ShowAntigravity,
        "codex" => ShowCodex,
        "claude" => ShowClaude,
        _ => true
    };
}

public sealed class ClaudeRateLimitsCache
{
    public long UpdatedAtMs { get; set; }
    public long LastSeenAtMs { get; set; }
    public string? Model { get; set; }
    public string? SessionId { get; set; }
    public double? CostUsd { get; set; }
    public ClaudeRateLimitsPayload? RateLimits { get; set; }
}

public sealed class ClaudeRateLimitsPayload
{
    public ClaudeWindowLimit? FiveHour { get; set; }
    public ClaudeWindowLimit? SevenDay { get; set; }
}

public sealed class ClaudeWindowLimit
{
    public double? UsedPercentage { get; set; }
    public long? ResetsAt { get; set; }
}
