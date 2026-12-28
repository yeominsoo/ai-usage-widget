using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using AiUsageWidget.Models;

namespace AiUsageWidget.Services;

public static class SettingsStore
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "AiUsageWidget";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string SettingsFilePath => Path.Combine(ClaudeProvider.DataDirectory, "settings.json");

    public static WidgetSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<WidgetSettings>(json);
                if (loaded is not null)
                {
                    loaded.Opacity = Math.Clamp(loaded.Opacity, 0.55, 1.0);
                    loaded.RefreshSeconds = Math.Clamp(loaded.RefreshSeconds, 15, 600);
                    return loaded;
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
            Directory.CreateDirectory(ClaudeProvider.DataDirectory);
            var tmp = SettingsFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOpts), new System.Text.UTF8Encoding(false));
            File.Move(tmp, SettingsFilePath, overwrite: true);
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
                var exePath = Environment.ProcessPath;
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
