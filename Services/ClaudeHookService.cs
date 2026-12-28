using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiUsageWidget.Models;

namespace AiUsageWidget.Services;

public sealed record HookOperationResult(bool Success, string Message);

public static class ClaudeHookService
{
    private const string StatusLineArg = "--statusline";
    private const string LegacyHookMark = "claude-statusline.mjs";
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Regex OfficeStatusLineRegex = new(
        @"([A-Za-z]:[\\/][^""'\r\n]+?)[\\/]office[\\/]statusline\.mjs",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions WriteIndentedOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string PrevStatusLineFilePath =>
        Path.Combine(ClaudeProvider.DataDirectory, "prev-statusline.json");

    public static string GetHookCommand()
    {
        var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AiUsageWidget.exe");
        return $"\"{exePath}\" {StatusLineArg}";
    }

    public static bool IsHookInstalled()
    {
        var files = FindClaudeSettingsFiles();
        foreach (var file in files)
        {
            var cmd = ReadStatusLineCommand(file);
            if (IsActiveWidgetCommand(cmd)) return true;

            var officeOrig = TryResolveAgentDashboardOrigFile(cmd);
            if (officeOrig is not null && File.Exists(officeOrig))
            {
                var origCmd = ReadCommandFromStandaloneFile(officeOrig);
                if (IsActiveWidgetCommand(origCmd)) return true;
            }
        }
        return false;
    }

    public static HookOperationResult Install()
    {
        try
        {
            var hookCommand = GetHookCommand();
            var hookObj = new JsonObject
            {
                ["type"] = "command",
                ["command"] = hookCommand
            };

            var files = FindClaudeSettingsFiles();
            var defaultSettings = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".claude", "settings.json");

            if (files.Count == 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(defaultSettings)!);
                var fresh = new JsonObject { ["statusLine"] = hookObj.DeepClone() };
                WriteJsonAtomic(defaultSettings, fresh);
                return new HookOperationResult(true, "Claude 자동 연동을 켰습니다. 이제 Claude에서 대화를 한 번 하면 사용량이 표시됩니다.");
            }

            var updatedDirect = 0;
            var officeOrigTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                var root = ReadJsonObjectSafe(file) ?? new JsonObject();
                var currentCmd = root["statusLine"]?["command"]?.GetValue<string>() ?? "";

                var officeOrig = TryResolveAgentDashboardOrigFile(currentCmd);
                if (officeOrig is not null)
                {
                    officeOrigTargets.Add(officeOrig);
                    continue;
                }

                if (!string.Equals(currentCmd, hookCommand, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(currentCmd) && !IsAnyWidgetCommand(currentCmd) && !File.Exists(PrevStatusLineFilePath))
                    {
                        SavePreviousStatusLine(root["statusLine"]);
                    }
                    root["statusLine"] = hookObj.DeepClone();
                    WriteJsonAtomic(file, root);
                    updatedDirect++;
                }
            }

            var updatedOffice = 0;
            foreach (var origFile in officeOrigTargets)
            {
                var dir = Path.GetDirectoryName(origFile);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;

                var existing = ReadJsonNodeSafe(origFile);
                var existingCmd = existing?["command"]?.GetValue<string>() ?? "";
                if (!string.Equals(existingCmd, hookCommand, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(existingCmd) && !IsAnyWidgetCommand(existingCmd) && !File.Exists(PrevStatusLineFilePath))
                    {
                        SavePreviousStatusLine(existing);
                    }
                    WriteJsonAtomic(origFile, hookObj.DeepClone());
                    updatedOffice++;
                }
            }

            var total = updatedDirect + updatedOffice;
            if (total == 0)
            {
                return new HookOperationResult(true, "Claude 자동 연동이 이미 켜져 있습니다.");
            }

            return new HookOperationResult(true, "Claude 자동 연동을 켰습니다. Claude에서 대화를 한 번 하면 숫자가 표시됩니다.");
        }
        catch (Exception ex)
        {
            return new HookOperationResult(false, $"Claude 훅 설치 실패: {ex.Message}");
        }
    }

    public static HookOperationResult Uninstall()
    {
        try
        {
            var prev = ReadJsonNodeSafe(PrevStatusLineFilePath);
            var restored = 0;

            foreach (var file in FindClaudeSettingsFiles())
            {
                var root = ReadJsonObjectSafe(file);
                if (root is null) continue;
                var cmd = root["statusLine"]?["command"]?.GetValue<string>() ?? "";

                var officeOrig = TryResolveAgentDashboardOrigFile(cmd);
                if (officeOrig is not null && File.Exists(officeOrig))
                {
                    var origNode = ReadJsonNodeSafe(officeOrig);
                    var origCmd = origNode?["command"]?.GetValue<string>() ?? "";
                    if (IsAnyWidgetCommand(origCmd))
                    {
                        WriteRawJsonAtomic(officeOrig, prev is not null ? prev.ToJsonString(WriteIndentedOpts) : "null");
                        restored++;
                    }
                    continue;
                }

                if (IsAnyWidgetCommand(cmd))
                {
                    if (prev is JsonObject prevObj && !string.IsNullOrWhiteSpace(prevObj["command"]?.GetValue<string>()))
                    {
                        root["statusLine"] = prevObj.DeepClone();
                    }
                    else
                    {
                        root.Remove("statusLine");
                    }
                    WriteJsonAtomic(file, root);
                    restored++;
                }
            }

            return new HookOperationResult(true,
                restored > 0 ? "Claude 자동 연동을 해제했습니다." : "해제할 Claude 연동 설정이 없습니다.");
        }
        catch (Exception ex)
        {
            return new HookOperationResult(false, $"Claude 훅 제거 실패: {ex.Message}");
        }
    }

    public static int RunStatusLineFromStdin()
    {
        byte[] rawInput;
        try
        {
            using var ms = new MemoryStream();
            using var stdin = Console.OpenStandardInput();
            stdin.CopyTo(ms);
            rawInput = ms.ToArray();
        }
        catch
        {
            return 0;
        }

        try
        {
            if (rawInput.Length > 0)
            {
                using var doc = JsonDocument.Parse(rawInput);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    UpdateCacheFromPayload(root);
                }
            }
        }
        catch
        {
            // Never disrupt Claude Code statusLine output on malformed input
        }

        // Chain to any previously saved custom statusLine command (guarded against recursion)
        if (!string.Equals(Environment.GetEnvironmentVariable("AI_USAGE_WIDGET_HOOK"), "1", StringComparison.Ordinal))
        {
            try
            {
                var prev = ReadJsonNodeSafe(PrevStatusLineFilePath);
                var cmd = prev is JsonValue v ? v.GetValue<string>() : prev?["command"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(cmd) &&
                    !IsAnyWidgetCommand(cmd) &&
                    !OfficeStatusLineRegex.IsMatch(cmd))
                {
                    RunChainedCommand(cmd, rawInput);
                }
            }
            catch
            {
                // Ignore chained command failures
            }
        }

        return 0;
    }

    private static void UpdateCacheFromPayload(JsonElement root)
    {
        ClaudeRateLimitsCache existing = new();
        try
        {
            if (File.Exists(ClaudeProvider.CacheFilePath))
            {
                var text = File.ReadAllText(ClaudeProvider.CacheFilePath, Encoding.UTF8);
                existing = JsonSerializer.Deserialize<ClaudeRateLimitsCache>(text) ?? new();
            }
        }
        catch
        {
            existing = new();
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ClaudeRateLimitsPayload? rl = null;
        if (root.TryGetProperty("rate_limits", out var rlEl) && rlEl.ValueKind == JsonValueKind.Object)
        {
            var five = ParseWindow(rlEl, "five_hour");
            var seven = ParseWindow(rlEl, "seven_day");
            if (five is not null || seven is not null)
            {
                rl = new ClaudeRateLimitsPayload { FiveHour = five, SevenDay = seven };
            }
        }

        string? model = null;
        if (root.TryGetProperty("model", out var modelEl))
        {
            if (modelEl.ValueKind == JsonValueKind.String)
            {
                model = modelEl.GetString();
            }
            else if (modelEl.ValueKind == JsonValueKind.Object)
            {
                if (modelEl.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String)
                    model = dn.GetString();
                else if (modelEl.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    model = id.GetString();
            }
        }

        string? sessionId = root.TryGetProperty("session_id", out var sidEl) && sidEl.ValueKind == JsonValueKind.String
            ? sidEl.GetString()
            : existing.SessionId;

        double? costUsd = existing.CostUsd;
        if (root.TryGetProperty("cost", out var costEl) &&
            costEl.ValueKind == JsonValueKind.Object &&
            costEl.TryGetProperty("total_cost_usd", out var totalEl) &&
            totalEl.ValueKind == JsonValueKind.Number)
        {
            costUsd = totalEl.GetDouble();
        }

        var next = new ClaudeRateLimitsCache
        {
            UpdatedAtMs = rl is not null ? now : existing.UpdatedAtMs,
            LastSeenAtMs = now,
            Model = string.IsNullOrWhiteSpace(model) ? existing.Model : model,
            SessionId = sessionId,
            CostUsd = costUsd,
            RateLimits = rl ?? existing.RateLimits
        };

        Directory.CreateDirectory(ClaudeProvider.DataDirectory);
        var tmp = $"{ClaudeProvider.CacheFilePath}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(next, WriteIndentedOpts), Utf8NoBom);
        File.Move(tmp, ClaudeProvider.CacheFilePath, overwrite: true);
    }

    private static ClaudeWindowLimit? ParseWindow(JsonElement rl, string key)
    {
        if (!rl.TryGetProperty(key, out var win) || win.ValueKind != JsonValueKind.Object) return null;
        if (!win.TryGetProperty("used_percentage", out var usedEl) || usedEl.ValueKind != JsonValueKind.Number) return null;
        var used = usedEl.GetDouble();
        if (!double.IsFinite(used)) return null;

        long? resets = null;
        if (win.TryGetProperty("resets_at", out var rEl) && rEl.ValueKind == JsonValueKind.Number && rEl.TryGetInt64(out var rv))
        {
            resets = rv;
        }

        return new ClaudeWindowLimit
        {
            UsedPercentage = Math.Clamp(used, 0.0, 100.0),
            ResetsAt = resets
        };
    }

    private static void RunChainedCommand(string command, byte[] stdinBytes)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /s /c \"{command}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            }
        };
        proc.StartInfo.Environment["AI_USAGE_WIDGET_HOOK"] = "1";
        proc.Start();
        proc.StandardInput.BaseStream.Write(stdinBytes, 0, stdinBytes.Length);
        proc.StandardInput.BaseStream.Flush();
        proc.StandardInput.Close();
        proc.WaitForExit(5000);
    }

    private static List<string> FindClaudeSettingsFiles()
    {
        var files = new List<string>();
        var homeSettings = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".claude", "settings.json");
        if (File.Exists(homeSettings)) files.Add(homeSettings);

        var orcaProfiles = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "orca", "claude-profiles");
        if (Directory.Exists(orcaProfiles))
        {
            foreach (var dir in Directory.EnumerateDirectories(orcaProfiles))
            {
                var candidate = Path.Combine(dir, "home", "settings.json");
                if (File.Exists(candidate)) files.Add(candidate);
            }
        }
        return files;
    }

    private static string? TryResolveAgentDashboardOrigFile(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var match = OfficeStatusLineRegex.Match(command);
        if (!match.Success) return null;
        var rootDir = match.Groups[1].Value;
        return Path.Combine(rootDir, "office", "data", "statusline.json");
    }

    private static bool IsAnyWidgetCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        return command.Contains(StatusLineArg, StringComparison.OrdinalIgnoreCase) ||
               command.Contains(LegacyHookMark, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsActiveWidgetCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        if (command.Contains(StatusLineArg, StringComparison.OrdinalIgnoreCase))
        {
            var exe = ExtractQuotedOrFirstPath(command);
            return exe is null || File.Exists(exe);
        }
        if (command.Contains(LegacyHookMark, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static string? ExtractQuotedOrFirstPath(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end > 1) return trimmed[1..end];
        }
        return trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    private static string? ReadStatusLineCommand(string settingsPath)
    {
        var root = ReadJsonObjectSafe(settingsPath);
        return root?["statusLine"]?["command"]?.GetValue<string>();
    }

    private static string? ReadCommandFromStandaloneFile(string path)
    {
        var node = ReadJsonNodeSafe(path);
        return node is JsonValue v ? v.GetValue<string>() : node?["command"]?.GetValue<string>();
    }

    private static void SavePreviousStatusLine(JsonNode? node)
    {
        if (node is null) return;
        Directory.CreateDirectory(ClaudeProvider.DataDirectory);
        WriteRawJsonAtomic(PrevStatusLineFilePath, node.ToJsonString(WriteIndentedOpts));
    }

    private static JsonObject? ReadJsonObjectSafe(string path) => ReadJsonNodeSafe(path) as JsonObject;

    private static JsonNode? ReadJsonNodeSafe(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
        }
        catch
        {
            return null;
        }
    }

    private static void WriteJsonAtomic(string path, JsonNode node) =>
        WriteRawJsonAtomic(path, node.ToJsonString(WriteIndentedOpts) + Environment.NewLine);

    private static void WriteRawJsonAtomic(string path, string content)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, content, Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }
}
