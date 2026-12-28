using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AiUsageWidget.Models;

namespace AiUsageWidget.Services;

public sealed class UsageAggregator : IDisposable
{
    private readonly AntigravityProvider _antigravity = new();
    private readonly CodexProvider _codex = new();
    private readonly ClaudeProvider _claude = new();
    private readonly FileSystemWatcher? _claudeWatcher;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _claudeLock = new(1, 1);

    public event Action<ProviderUsage>? ClaudeUpdated;

    public UsageAggregator()
    {
        try
        {
            Directory.CreateDirectory(ClaudeProvider.DataDirectory);
            _claudeWatcher = new FileSystemWatcher(ClaudeProvider.DataDirectory, "claude-rate-limits.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            _claudeWatcher.Changed += OnClaudeFileChanged;
            _claudeWatcher.Created += OnClaudeFileChanged;
            _claudeWatcher.Renamed += OnClaudeFileChanged;
        }
        catch
        {
            // Polling timer will still pick up updates
        }
    }

    private async void OnClaudeFileChanged(object sender, FileSystemEventArgs e)
    {
        if (!await _claudeLock.WaitAsync(0)) return;
        try
        {
            await Task.Delay(120);
            var usage = await _claude.FetchAsync(CancellationToken.None);
            ClaudeUpdated?.Invoke(usage);
        }
        catch
        {
            // Ignore transient read errors
        }
        finally
        {
            _claudeLock.Release();
        }
    }

    public async Task<IReadOnlyList<ProviderUsage>?> RefreshAllAsync(WidgetSettings settings, CancellationToken ct)
    {
        if (!await _refreshLock.WaitAsync(0, ct)) return null;
        try
        {
            var tasks = new List<Task<ProviderUsage>>(3);
            if (settings.ShowAntigravity) tasks.Add(_antigravity.FetchAsync(ct));
            if (settings.ShowCodex) tasks.Add(_codex.FetchAsync(ct));
            if (settings.ShowClaude) tasks.Add(_claude.FetchAsync(ct));
            if (tasks.Count == 0) return Array.Empty<ProviderUsage>();

            return await Task.WhenAll(tasks);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void Dispose()
    {
        _claudeWatcher?.Dispose();
        _refreshLock.Dispose();
        _claudeLock.Dispose();
    }
}
