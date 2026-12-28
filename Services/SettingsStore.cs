using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Win32;
using AiUsageWidget.Models;

namespace AiUsageWidget.Services;

public static class SettingsStore
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "AiUsageWidget";

    public static string SettingsFilePath => Path.Combine(ClaudeProvider.DataDirectory, "settings.json");

    public static WidgetSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var root = SimpleJson.ParseObject(File.ReadAllText(SettingsFilePath, Encoding.UTF8));
                if (root is not null)
                {
                    return new WidgetSettings
                    {
                        Left = SimpleJson.GetDouble(root, "left"),
                        Top = SimpleJson.GetDouble(root, "top"),
                        Topmost = SimpleJson.GetBool(root, "topmost") ?? true,
                        Compact = SimpleJson.GetBool(root, "compact") ?? false,
                        Opacity = RuntimeCompat.Clamp(SimpleJson.GetDouble(root, "opacity") ?? 0.94, 0.55, 1.0),
                        RefreshSeconds = RuntimeCompat.Clamp(SimpleJson.GetInt(root, "refreshSeconds") ?? 120, 30, 600),
                        ShowAntigravity = SimpleJson.GetBool(root, "showAntigravity") ?? true,
                        ShowCodex = SimpleJson.GetBool(root, "showCodex") ?? true,
                        ShowClaude = SimpleJson.GetBool(root, "showClaude") ?? true,
                        NotifyLowQuota = SimpleJson.GetBool(root, "notifyLowQuota") ?? true
                    };
                }
            }
        }
        catch
        {
            // Fall back to defaults
        }

        return new WidgetSettings();
    }

    public static void Save(WidgetSettings settings)
    {
        try
        {
            var map = new Dictionary<string, object?>
            {
                ["left"] = settings.Left,
                ["top"] = settings.Top,
                ["topmost"] = settings.Topmost,
                ["compact"] = settings.Compact,
                ["opacity"] = settings.Opacity,
                ["refreshSeconds"] = settings.RefreshSeconds,
                ["showAntigravity"] = settings.ShowAntigravity,
                ["showCodex"] = settings.ShowCodex,
                ["showClaude"] = settings.ShowClaude,
                ["notifyLowQuota"] = settings.NotifyLowQuota
            };
            RuntimeCompat.WriteTextAtomic(SettingsFilePath, SimpleJson.SerializePretty(map));
        }
        catch
        {
            // Ignore persistence errors
        }
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStartEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key is null) return;
            if (enabled)
            {
                var exePath = RuntimeCompat.ExecutablePath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(RunValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry errors
        }
    }
}
