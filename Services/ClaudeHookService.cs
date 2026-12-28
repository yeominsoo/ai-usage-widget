using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AiUsageWidget.Services;

public sealed class HookOperationResult
{
    public bool Success { get; }
    public string Message { get; }
    public HookOperationResult(bool success, string message) { Success = success; Message = message; }
}

public static class ClaudeHookService
{
    private const string StatusLineArg = "--statusline";
    private const string LegacyHookMark = "claude-statusline.mjs";
    private static readonly Regex OfficeStatusLineRegex = new(
        @"([A-Za-z]:[\\/][^""'\r\n]+?)[\\/]office[\\/]statusline\.mjs",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string PrevStatusLineFilePath =>
        Path.Combine(ClaudeProvider.DataDirectory, "prev-statusline.json");

    public static string GetHookCommand() => $"\"{RuntimeCompat.ExecutablePath}\" {StatusLineArg}";

    public static HookOperationResult Install()
    {
        try
        {
            var hookCommand = GetHookCommand();
            var hookObj = new Dictionary<string, object?>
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
                var fresh = new Dictionary<string, object?> { ["statusLine"] = hookObj };
                RuntimeCompat.WriteTextAtomic(defaultSettings, SimpleJson.SerializePretty(fresh) + Environment.NewLine);
                return new HookOperationResult(true, "Claude 자동 연동을 켰습니다.");
            }

            var updatedDirect = 0;
            var officeOrigTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                var root = ReadJsonObjectSafe(file) ?? new Dictionary<string, object?>();
                var statusLine = SimpleJson.GetObj(root, "statusLine");
                var currentCmd = SimpleJson.GetString(statusLine, "command") ?? "";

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
                        SavePreviousStatusLine(statusLine);
                    }
                    root["statusLine"] = hookObj;
                    RuntimeCompat.WriteTextAtomic(file, SimpleJson.SerializePretty(root) + Environment.NewLine);
                    updatedDirect++;
                }
            }

            var updatedOffice = 0;
            foreach (var origFile in officeOrigTargets)
            {
                var dir = Path.GetDirectoryName(origFile);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;

                var existing = ReadJsonSafe(origFile);
                var existingCmd = existing is Dictionary<string, object?> d
                    ? SimpleJson.GetString(d, "command") ?? ""
                    : (existing as string ?? "");

                if (!string.Equals(existingCmd, hookCommand, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(existingCmd) && !IsAnyWidgetCommand(existingCmd) && !File.Exists(PrevStatusLineFilePath))
                    {
                        SavePreviousStatusLine(existing);
                    }
                    RuntimeCompat.WriteTextAtomic(origFile, SimpleJson.SerializePretty(hookObj) + Environment.NewLine);
                    updatedOffice++;
                }
            }

            return new HookOperationResult(true,
                updatedDirect + updatedOffice == 0
                    ? "Claude 자동 연동이 이미 켜져 있습니다."
                    : "Claude 자동 연동을 켰습니다.");
        }
        catch (Exception ex)
        {
            return new HookOperationResult(false, $"Claude 연동 설정 실패: {ex.Message}");
        }
    }

    public static HookOperationResult Uninstall()
    {
        try
        {
            var prev = ReadJsonSafe(PrevStatusLineFilePath);
            var restored = 0;

            foreach (var file in FindClaudeSettingsFiles())
            {
                var root = ReadJsonObjectSafe(file);
                if (root is null) continue;
                var cmd = SimpleJson.GetString(SimpleJson.GetObj(root, "statusLine"), "command") ?? "";

                var officeOrig = TryResolveAgentDashboardOrigFile(cmd);
                if (officeOrig is not null && File.Exists(officeOrig))
                {
                    var origObj = ReadJsonSafe(officeOrig);
                    var origCmd = origObj is Dictionary<string, object?> d
                        ? SimpleJson.GetString(d, "command") ?? ""
                        : (origObj as string ?? "");
                    if (IsAnyWidgetCommand(origCmd))
                    {
                        RuntimeCompat.WriteTextAtomic(officeOrig, prev is not null ? SimpleJson.SerializePretty(prev) : "null");
                        restored++;
                    }
                    continue;
                }

                if (IsAnyWidgetCommand(cmd))
                {
                    if (prev is Dictionary<string, object?> prevObj && !string.IsNullOrWhiteSpace(SimpleJson.GetString(prevObj, "command")))
                    {
                        root["statusLine"] = prevObj;
                    }
                    else
                    {
                        root.Remove("statusLine");
                    }
                    RuntimeCompat.WriteTextAtomic(file, SimpleJson.SerializePretty(root) + Environment.NewLine);
                    restored++;
                }
            }

            return new HookOperationResult(true,
                restored > 0 ? "Claude 자동 연동을 해제했습니다." : "해제할 Claude 연동 설정이 없습니다.");
        }
        catch (Exception ex)
        {
            return new HookOperationResult(false, $"Claude 연동 해제 실패: {ex.Message}");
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
                var root = SimpleJson.ParseObject(Encoding.UTF8.GetString(rawInput));
                if (root is not null) UpdateCacheFromPayload(root);
            }
        }
        catch
        {
            // Never disrupt Claude Code statusLine output
        }

        if (!string.Equals(Environment.GetEnvironmentVariable("AI_USAGE_WIDGET_HOOK"), "1", StringComparison.Ordinal))
        {
            try
            {
                var prev = ReadJsonSafe(PrevStatusLineFilePath);
                var cmd = prev is string s ? s : SimpleJson.GetString(prev as Dictionary<string, object?>, "command");
                if (!string.IsNullOrWhiteSpace(cmd) &&
                    !IsAnyWidgetCommand(cmd) &&
                    !OfficeStatusLineRegex.IsMatch(cmd!))
                {
                    RunChainedCommand(cmd!, rawInput);
                }
            }
            catch
            {
                // Ignore chained command failures
            }
        }

        return 0;
    }

    private static void UpdateCacheFromPayload(Dictionary<string, object?> root)
    {
        var existing = ReadJsonObjectSafe(ClaudeProvider.CacheFilePath) ?? new Dictionary<string, object?>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        Dictionary<string, object?>? rlOut = null;
        var rlIn = SimpleJson.GetObj(root, "rate_limits");
        if (rlIn is not null)
        {
            var five = NormalizeWindow(SimpleJson.GetObj(rlIn, "five_hour"));
            var seven = NormalizeWindow(SimpleJson.GetObj(rlIn, "seven_day"));
            if (five is not null || seven is not null)
            {
                rlOut = new Dictionary<string, object?>();
                if (five is not null) rlOut["five_hour"] = five;
                if (seven is not null) rlOut["seven_day"] = seven;
            }
        }

        string? model = SimpleJson.GetString(root, "model")
            ?? SimpleJson.GetString(SimpleJson.GetObj(root, "model"), "display_name", "id")
            ?? SimpleJson.GetString(existing, "model");

        var next = new Dictionary<string, object?>
        {
            ["updated_at"] = rlOut is not null ? now : (SimpleJson.GetLong(existing, "updated_at") ?? 0L),
            ["last_seen_at"] = now,
            ["model"] = model,
            ["session_id"] = SimpleJson.GetString(root, "session_id") ?? SimpleJson.GetString(existing, "session_id"),
            ["cost_usd"] = SimpleJson.GetDouble(SimpleJson.GetObj(root, "cost"), "total_cost_usd") ?? SimpleJson.GetDouble(existing, "cost_usd"),
            ["rate_limits"] = rlOut ?? (object?)SimpleJson.GetObj(existing, "rate_limits")
        };

        RuntimeCompat.WriteTextAtomic(ClaudeProvider.CacheFilePath, SimpleJson.SerializePretty(next));
    }

    private static Dictionary<string, object?>? NormalizeWindow(Dictionary<string, object?>? win)
    {
        if (win is null) return null;
        var used = SimpleJson.GetDouble(win, "used_percentage");
        if (!used.HasValue) return null;

        var map = new Dictionary<string, object?>
        {
            ["used_percentage"] = RuntimeCompat.Clamp(used.Value, 0.0, 100.0)
        };
        var resets = SimpleJson.GetLong(win, "resets_at");
        if (resets.HasValue) map["resets_at"] = resets.Value;
        return map;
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
        proc.StartInfo.EnvironmentVariables["AI_USAGE_WIDGET_HOOK"] = "1";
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
        var match = OfficeStatusLineRegex.Match(command!);
        if (!match.Success) return null;
        return Path.Combine(match.Groups[1].Value, "office", "data", "statusline.json");
    }

    private static bool IsAnyWidgetCommand(string? command) =>
        RuntimeCompat.ContainsIgnoreCase(command, StatusLineArg) ||
        RuntimeCompat.ContainsIgnoreCase(command, LegacyHookMark);

    private static void SavePreviousStatusLine(object? node)
    {
        if (node is null) return;
        RuntimeCompat.WriteTextAtomic(PrevStatusLineFilePath, SimpleJson.SerializePretty(node));
    }

    private static Dictionary<string, object?>? ReadJsonObjectSafe(string path) =>
        ReadJsonSafe(path) as Dictionary<string, object?>;

    private static object? ReadJsonSafe(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return SimpleJson.Parse(File.ReadAllText(path, Encoding.UTF8));
        }
        catch
        {
            return null;
        }
    }
}
