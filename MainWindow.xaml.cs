using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using AiUsageWidget.Models;
using AiUsageWidget.Services;

namespace AiUsageWidget;

public partial class MainWindow : Window
{
    private const double LowQuotaThresholdPercent = 20.0;
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly UsageAggregator _aggregator = new();
    private readonly UpdateService _updater = new();
    private readonly WidgetSettings _settings;
    private readonly TrayController _tray;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _noticeTimer;
    private readonly DispatcherTimer _updateCheckTimer;

    private readonly Dictionary<string, ProviderUsage> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _notifiedLowBuckets = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _activeRefreshCts;
    private UpdateInfo? _availableUpdate;
    private DateTimeOffset _lastRefreshAt = DateTimeOffset.MinValue;
    private string _lastRenderSignature = "";
    private bool _isRefreshing;
    private bool _isUpdating;

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsStore.Load();
        if (!_settings.ShowAntigravity && !_settings.ShowCodex && !_settings.ShowClaude)
        {
            _settings.ShowAntigravity = true;
            _settings.ShowCodex = true;
            _settings.ShowClaude = true;
        }
        ApplySettingsToWindow();

        _providers["antigravity"] = LoadingCard("antigravity", "Antigravity", "#60A5FA");
        _providers["codex"] = LoadingCard("codex", "GPT (Codex)", "#10B981");
        _providers["claude"] = LoadingCard("claude", "Claude", "#E8915B");
        RenderProviders(force: true);

        _tray = new TrayController(_settings, SettingsStore.IsAutoStartEnabled());

        _tray.ToggleVisibilityRequested += () => Dispatcher.Invoke(ToggleVisibility);
        _tray.RefreshRequested += () => Dispatcher.Invoke(() => _ = RefreshAsync());
        _tray.LoginProviderRequested += key => Dispatcher.Invoke(() => LaunchProviderLogin(key));
        _tray.ToggleProviderRequested += key => Dispatcher.Invoke(() => ToggleProviderVisibility(key));
        _tray.TopmostChanged += val => Dispatcher.Invoke(() => SetTopmost(val));
        _tray.CompactChanged += val => Dispatcher.Invoke(() => SetCompact(val));
        _tray.NotifyLowQuotaChanged += val => Dispatcher.Invoke(() => SetNotifyLowQuota(val));
        _tray.OpacityChanged += val => Dispatcher.Invoke(() => SetOpacity(val));
        _tray.RefreshIntervalChanged += sec => Dispatcher.Invoke(() => SetRefreshInterval(sec));
        _tray.AutoStartChanged += val => Dispatcher.Invoke(() => SetAutoStart(val));
        _tray.OpenGuideRequested += () => Dispatcher.Invoke(OpenGuide);
        _tray.CheckUpdateRequested += () => Dispatcher.Invoke(() => _ = CheckForUpdateAsync(userInitiated: true));
        _tray.OpenDataFolderRequested += () => Dispatcher.Invoke(OpenDataFolder);
        _tray.ExitRequested += () => Dispatcher.Invoke(ExitApplication);

        _aggregator.ClaudeUpdated += usage => Dispatcher.Invoke(() =>
        {
            if (!_settings.ShowClaude) return;
            _providers["claude"] = usage;
            RenderProviders();
            UpdateTrayTooltip();
            CheckLowQuotaNotifications();
        });

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(_settings.RefreshSeconds)
        };
        _refreshTimer.Tick += (_, _) =>
        {
            if (IsVisible) _ = RefreshAsync();
        };

        _countdownTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(60)
        };
        _countdownTimer.Tick += (_, _) => OnCountdownTick();

        _noticeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            NoticeBanner.Visibility = Visibility.Collapsed;
        };

        _updateCheckTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromHours(6)
        };
        _updateCheckTimer.Tick += (_, _) => _ = CheckForUpdateAsync(userInitiated: false);

        SourceInitialized += (_, _) => _tray.Attach(this);
        Loaded += MainWindow_Loaded;
        LocationChanged += MainWindow_LocationChanged;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        PositionWindowSafely();
        _refreshTimer.Start();
        UpdateCountdownTimerState();
        _updateCheckTimer.Start();
        _ = RefreshAsync();
        _ = DelayedInitialUpdateCheckAsync();
    }

    private void MainWindow_LocationChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        _settings.Left = Left;
        _settings.Top = Top;
        SettingsStore.Save(_settings);
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _refreshTimer.Stop();
        _countdownTimer.Stop();
        _noticeTimer.Stop();
        _updateCheckTimer.Stop();
        _activeRefreshCts?.Cancel();
        _aggregator.Dispose();
        _tray.Dispose();
    }

    private void ApplySettingsToWindow()
    {
        Topmost = _settings.Topmost;
        Opacity = _settings.Opacity;
        UpdatePinButtonVisual();
        UpdateCompactButtonVisual();
    }

    private void SyncTrayState()
    {
        _tray.SyncState(_settings, SettingsStore.IsAutoStartEnabled());
    }

    private void UpdateCountdownTimerState()
    {
        if (IsVisible && !_settings.Compact)
        {
            if (!_countdownTimer.IsEnabled) _countdownTimer.Start();
        }
        else
        {
            if (_countdownTimer.IsEnabled) _countdownTimer.Stop();
        }
    }

    private void PositionWindowSafely()
    {
        var work = SystemParameters.WorkArea;
        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vRight = vLeft + SystemParameters.VirtualScreenWidth;
        var vBottom = vTop + SystemParameters.VirtualScreenHeight;

        var width = ActualWidth > 0 ? ActualWidth : Width;
        if (_settings.Left is double savedLeft &&
            _settings.Top is double savedTop &&
            savedLeft >= vLeft - 40 &&
            savedLeft <= vRight - 80 &&
            savedTop >= vTop - 10 &&
            savedTop <= vBottom - 60)
        {
            Left = savedLeft;
            Top = savedTop;
        }
        else
        {
            Left = work.Right - width - 16;
            Top = work.Top + 16;
        }
    }

    public void BringToFront()
    {
        if (!IsVisible)
        {
            Show();
            UpdateCountdownTimerState();
            if (DateTimeOffset.Now - _lastRefreshAt > TimeSpan.FromSeconds(30))
            {
                _ = RefreshAsync();
            }
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void HideToTray()
    {
        Hide();
        UpdateCountdownTimerState();
        RuntimeCompat.TrimWorkingSet();
    }

    private void ToggleVisibility()
    {
        if (IsVisible) HideToTray();
        else BringToFront();
    }

    private void ShowNotice(string message, bool isError = false)
    {
        NoticeText.Text = message;
        NoticeText.Foreground = BrushFromHex(isError ? "#FCA5A5" : "#BAE6FD");
        NoticeBanner.Background = BrushFromHex(isError ? "#24F87171" : "#1F38BDF8");
        NoticeBanner.BorderBrush = BrushFromHex(isError ? "#55F87171" : "#4438BDF8");
        NoticeBanner.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private async Task DelayedInitialUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(5000);
            await CheckForUpdateAsync(userInitiated: false);
        }
        catch
        {
            // Ignore
        }
    }

    private async Task CheckForUpdateAsync(bool userInitiated)
    {
        if (_isUpdating) return;
        if (userInitiated)
        {
            ShowNotice($"업데이트 확인 중... (현재 {UpdateService.CurrentVersionTag})");
        }

        var found = await _updater.CheckForUpdateAsync(CancellationToken.None);
        if (found is not null)
        {
            _availableUpdate = found;
            UpdateBannerText.Text = $"새 버전 {found.TagName} 업데이트 가능";
            UpdateNowBtn.Content = "지금 업데이트";
            UpdateNowBtn.IsEnabled = true;
            UpdateBanner.Visibility = Visibility.Visible;
            if (userInitiated)
            {
                ShowNotice($"새 버전 {found.TagName}을 찾았습니다. 아래 버튼을 눌러 업데이트하세요.");
            }
        }
        else if (userInitiated)
        {
            ShowNotice($"현재 최신 버전({UpdateService.CurrentVersionTag})을 사용 중입니다.");
        }
    }

    private async Task ApplyUpdateAsync()
    {
        if (_isUpdating || _availableUpdate is null) return;
        _isUpdating = true;
        UpdateNowBtn.IsEnabled = false;
        UpdateNowBtn.Content = "준비 중...";
        UpdateBannerText.Text = $"{_availableUpdate.TagName} 다운로드 중...";

        var (ok, error) = await _updater.DownloadAndApplyAsync(
            _availableUpdate,
            pct => Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateBannerText.Text = $"{_availableUpdate.TagName} 다운로드 중... {pct}%";
            })),
            CancellationToken.None);

        if (ok)
        {
            UpdateBannerText.Text = "업데이트 적용 중 - 잠시 후 자동 재실행됩니다";
            await Task.Delay(300);
            ExitApplication();
            return;
        }

        _isUpdating = false;
        UpdateNowBtn.IsEnabled = true;
        UpdateNowBtn.Content = "다시 시도";
        ShowNotice(error ?? "업데이트에 실패했습니다.", isError: true);
    }

    private async Task RefreshAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        LiveDot.Fill = BrushFromHex("#38BDF8");
        RefreshBtn.IsEnabled = false;

        _activeRefreshCts?.Cancel();
        _activeRefreshCts = new CancellationTokenSource();

        try
        {
            var results = await _aggregator.RefreshAllAsync(_settings, _activeRefreshCts.Token);
            if (results is not null)
            {
                foreach (var p in results)
                {
                    _providers[p.Key] = p;
                }
                _lastRefreshAt = DateTimeOffset.Now;
                UpdatedText.Text = DateTime.Now.ToString("HH:mm");
                RenderProviders();
                UpdateTrayTooltip();
                CheckLowQuotaNotifications();
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on exit
        }
        finally
        {
            _isRefreshing = false;
            RefreshBtn.IsEnabled = true;
            var needsAttention = _providers.Values
                .Where(p => _settings.IsProviderVisible(p.Key))
                .Any(p => p.Status is ProviderStatus.Error or ProviderStatus.NeedsLogin or ProviderStatus.NeedsSetup);
            LiveDot.Fill = BrushFromHex(needsAttention ? "#FBBF24" : "#34D399");
            RuntimeCompat.TrimWorkingSet();
        }
    }

    private void CheckLowQuotaNotifications()
    {
        if (!_settings.NotifyLowQuota) return;

        var alerts = new List<string>();
        foreach (var key in new[] { "antigravity", "codex", "claude" })
        {
            if (!_settings.IsProviderVisible(key)) continue;
            if (!_providers.TryGetValue(key, out var p) || p.Status != ProviderStatus.Ok) continue;

            foreach (var b in p.Buckets)
            {
                var resetEpoch = b.ResetsAt?.ToUnixTimeSeconds() ?? 0;
                var alertKey = $"{key}:{b.Id}:{resetEpoch}";

                if (b.RemainingPercent > LowQuotaThresholdPercent + 5.0)
                {
                    _notifiedLowBuckets.Remove(alertKey);
                    continue;
                }

                if (b.RemainingPercent <= LowQuotaThresholdPercent && _notifiedLowBuckets.Add(alertKey))
                {
                    var resetSuffix = b.ResetsAt.HasValue ? $" (초기화 {FormatCountdown(b.ResetsAt.Value)})" : "";
                    alerts.Add($"{p.DisplayName} {b.Label}: {Math.Round(b.RemainingPercent):0}% 남음{resetSuffix}");
                }
            }
        }

        if (alerts.Count > 0)
        {
            _tray.ShowBalloon("AI 잔여 사용량 부족 알림", string.Join("\n", alerts));
        }
    }

    private void OnCountdownTick()
    {
        if (!IsVisible || _settings.Compact) return;

        var now = DateTimeOffset.Now;
        var anyExpired = _providers.Values
            .Where(p => _settings.IsProviderVisible(p.Key))
            .SelectMany(p => p.Buckets)
            .Any(b => b.ResetsAt is DateTimeOffset r && r <= now && b.RemainingPercent < 99.5);

        if (anyExpired)
        {
            _ = RefreshAsync();
        }
        else
        {
            RenderProviders();
        }
    }

    private string ComputeRenderSignature()
    {
        var sb = new StringBuilder(256);
        sb.Append(_settings.Compact ? "C|" : "F|");
        foreach (var key in new[] { "antigravity", "codex", "claude" })
        {
            if (!_settings.IsProviderVisible(key)) continue;
            if (!_providers.TryGetValue(key, out var p)) continue;
            sb.Append(key).Append(':').Append((int)p.Status).Append(':').Append(p.Badge ?? "").Append(':')
              .Append(p.StatusMessage ?? "").Append(':').Append(p.Action?.Label ?? "").Append(';');
            foreach (var b in p.Buckets)
            {
                sb.Append(b.Label).Append('=').Append(Math.Round(b.RemainingPercent));
                if (!_settings.Compact && b.ResetsAt.HasValue)
                {
                    sb.Append('@').Append(FormatCountdown(b.ResetsAt.Value));
                }
                sb.Append(',');
            }
        }
        return sb.ToString();
    }

    private void RenderProviders(bool force = false)
    {
        var sig = ComputeRenderSignature();
        if (!force && string.Equals(sig, _lastRenderSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastRenderSignature = sig;

        ProvidersPanel.Children.Clear();
        var visibleKeys = new[] { "antigravity", "codex", "claude" }
            .Where(k => _settings.IsProviderVisible(k) && _providers.ContainsKey(k))
            .ToList();

        for (var i = 0; i < visibleKeys.Count; i++)
        {
            var usage = _providers[visibleKeys[i]];
            var element = _settings.Compact ? BuildCompactRow(usage) : BuildFullCard(usage);
            if (element is FrameworkElement fe && i < visibleKeys.Count - 1)
            {
                fe.Margin = new Thickness(0, 0, 0, _settings.Compact ? 5 : 7);
            }
            ProvidersPanel.Children.Add(element);
        }
    }

    private UIElement BuildCompactRow(ProviderUsage usage)
    {
        var border = new Border
        {
            Background = BrushFromHex("#12FFFFFF"),
            BorderBrush = BrushFromHex("#18FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 6, 10, 6)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = BrushFromHex(usage.AccentHex),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        left.Children.Add(new TextBlock
        {
            Text = usage.DisplayName,
            Foreground = BrushFromHex("#E2E8F0"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        var primaryBuckets = usage.Buckets.Where(b => !b.IsSecondaryGroup).Take(2).ToList();
        if (primaryBuckets.Count == 0) primaryBuckets = usage.Buckets.Take(2).ToList();

        if (primaryBuckets.Count > 0)
        {
            for (var i = 0; i < primaryBuckets.Count; i++)
            {
                var b = primaryBuckets[i];
                var shortLabel = b.Label.Replace("Gemini ", "");
                if (i > 0)
                {
                    right.Children.Add(new TextBlock
                    {
                        Text = " | ",
                        Foreground = BrushFromHex("#475569"),
                        FontSize = 11,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                right.Children.Add(new TextBlock
                {
                    Text = $"{shortLabel} ",
                    Foreground = BrushFromHex("#94A3B8"),
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                right.Children.Add(new TextBlock
                {
                    Text = $"{Math.Round(b.RemainingPercent):0}%",
                    Foreground = HealthBrush(b.RemainingPercent),
                    FontSize = 11.5,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
        }
        else if (usage.Action is { Kind: not ProviderActionKind.None } action)
        {
            right.Children.Add(BuildActionButton(action, usage.AccentHex, compact: true));
        }
        else
        {
            right.Children.Add(new TextBlock
            {
                Text = usage.Status == ProviderStatus.Loading ? "..." : "--",
                Foreground = BrushFromHex("#64748B"),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        border.Child = grid;
        return border;
    }

    private UIElement BuildFullCard(ProviderUsage usage)
    {
        var border = new Border
        {
            Background = BrushFromHex("#12FFFFFF"),
            BorderBrush = BrushFromHex("#1CFFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8, 10, 8)
        };

        var stack = new StackPanel();

        var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = BrushFromHex(usage.AccentHex),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = usage.DisplayName,
            Foreground = BrushFromHex("#F1F5F9"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(titleStack, 0);
        header.Children.Add(titleStack);

        var rightMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (usage.Key == "claude" && usage.Badge == "cache" && usage.UpdatedAt is DateTimeOffset claudeAt)
        {
            rightMeta.Children.Add(new TextBlock
            {
                Text = FormatAge(claudeAt),
                Foreground = BrushFromHex("#64748B"),
                FontSize = 10,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        if (!string.IsNullOrWhiteSpace(usage.Badge))
        {
            var isWarnBadge = usage.Status is ProviderStatus.NeedsLogin or ProviderStatus.NeedsSetup;
            rightMeta.Children.Add(new Border
            {
                Background = BrushFromHex(isWarnBadge ? "#28FBBF24" : "#18FFFFFF"),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Child = new TextBlock
                {
                    Text = usage.Badge,
                    Foreground = BrushFromHex(isWarnBadge ? "#FDE68A" : "#94A3B8"),
                    FontSize = 9.5,
                    FontWeight = FontWeights.Medium
                }
            });
        }
        Grid.SetColumn(rightMeta, 1);
        header.Children.Add(rightMeta);
        stack.Children.Add(header);

        if (usage.Buckets.Count > 0)
        {
            for (var i = 0; i < usage.Buckets.Count; i++)
            {
                var bucket = usage.Buckets[i];
                var row = BuildBucketRow(bucket);
                if (i < usage.Buckets.Count - 1)
                {
                    row.Margin = new Thickness(0, 0, 0, 6);
                }
                stack.Children.Add(row);
            }

            if (usage.Action is { Kind: not ProviderActionKind.None } extraAction)
            {
                var actionWrap = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 6, 0, 0)
                };
                actionWrap.Children.Add(BuildActionButton(extraAction, usage.AccentHex, compact: false));
                stack.Children.Add(actionWrap);
            }
        }
        else
        {
            var msgColor = usage.Status switch
            {
                ProviderStatus.Error => "#F87171",
                ProviderStatus.NeedsLogin => "#FDE68A",
                _ => "#94A3B8"
            };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var msg = new TextBlock
            {
                Text = usage.Status == ProviderStatus.Loading
                    ? "불러오는 중..."
                    : (usage.StatusMessage ?? "데이터 없음"),
                Foreground = BrushFromHex(msgColor),
                FontSize = 10.5,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(msg, 0);
            row.Children.Add(msg);

            if (usage.Action is { Kind: not ProviderActionKind.None } action)
            {
                var btn = BuildActionButton(action, usage.AccentHex, compact: false);
                btn.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(btn, 1);
                row.Children.Add(btn);
            }

            stack.Children.Add(row);
        }

        border.Child = stack;
        return border;
    }

    private Button BuildActionButton(ProviderAction action, string accentHex, bool compact)
    {
        var accent = (Color)ColorConverter.ConvertFromString(accentHex);
        var bg = BrushFromArgb(46, accent.R, accent.G, accent.B);
        var bd = BrushFromArgb(140, accent.R, accent.G, accent.B);
        var fg = BrushFromHex("#F8FAFC");

        var btn = new Button
        {
            Content = action.Label,
            Foreground = fg,
            Background = bg,
            BorderBrush = bd,
            BorderThickness = new Thickness(1),
            FontSize = compact ? 10 : 10.5,
            FontWeight = FontWeights.SemiBold,
            Padding = compact ? new Thickness(7, 2, 7, 2) : new Thickness(9, 3, 9, 3),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };

        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

        var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        contentFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        contentFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(contentFactory);

        btn.Template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            ExecuteProviderAction(action);
        };
        return btn;
    }

    private void ExecuteProviderAction(ProviderAction action)
    {
        switch (action.Kind)
        {
            case ProviderActionKind.Login:
                if (!string.IsNullOrWhiteSpace(action.Executable) && !string.IsNullOrWhiteSpace(action.Arguments))
                {
                    LaunchLoginTerminal(action.Executable!, action.Arguments!);
                }
                break;

            case ProviderActionKind.InstallCli:
                if (!string.IsNullOrWhiteSpace(action.Url))
                {
                    OpenUrl(action.Url!);
                }
                break;

            case ProviderActionKind.InstallClaudeHook:
                var res = ClaudeHookService.Install();
                ShowNotice(res.Message, isError: !res.Success);
                _ = RefreshAsync();
                break;
        }
    }

    private void LaunchProviderLogin(string providerKey)
    {
        string? exe;
        string args;
        string docsUrl;
        string name;

        switch (providerKey.ToLowerInvariant())
        {
            case "antigravity":
                exe = AntigravityProvider.ResolveExecutable();
                args = "login";
                docsUrl = AntigravityProvider.InstallDocsUrl;
                name = "Antigravity (agy)";
                break;
            case "codex":
                exe = CodexProvider.ResolveExecutable();
                args = "login";
                docsUrl = CodexProvider.InstallDocsUrl;
                name = "GPT (codex)";
                break;
            case "claude":
                exe = ClaudeProvider.ResolveExecutable();
                args = "auth login";
                docsUrl = ClaudeProvider.InstallDocsUrl;
                name = "Claude";
                break;
            default:
                return;
        }

        if (exe is null)
        {
            ShowNotice($"{name}가 설치되어 있지 않아 설치 페이지를 엽니다.", isError: true);
            OpenUrl(docsUrl);
            return;
        }

        LaunchLoginTerminal(exe, args);
    }

    private void LaunchLoginTerminal(string executable, string arguments)
    {
        try
        {
            var cmdArgs = $"/c \"\"{executable}\" {arguments} & echo. & echo 로그인 완료 후 아무 키나 누르면 위젯이 자동 갱신됩니다. & pause\"";
            var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = cmdArgs,
                    UseShellExecute = true
                },
                EnableRaisingEvents = true
            };
            proc.Exited += (_, _) =>
            {
                proc.Dispose();
                Dispatcher.BeginInvoke(new Action(() => _ = RefreshAsync()));
            };
            proc.Start();
            ShowNotice("로그인 창을 열었습니다. 완료 후 자동 갱신됩니다.");
        }
        catch (Exception ex)
        {
            ShowNotice($"로그인 실행 실패: {ex.Message}", isError: true);
        }
    }

    private void ToggleProviderVisibility(string key)
    {
        var nextAgy = _settings.ShowAntigravity;
        var nextCodex = _settings.ShowCodex;
        var nextClaude = _settings.ShowClaude;
        var turnedOn = false;

        switch (key.ToLowerInvariant())
        {
            case "antigravity": nextAgy = !nextAgy; turnedOn = nextAgy; break;
            case "codex": nextCodex = !nextCodex; turnedOn = nextCodex; break;
            case "claude": nextClaude = !nextClaude; turnedOn = nextClaude; break;
            default: return;
        }

        if (!nextAgy && !nextCodex && !nextClaude)
        {
            ShowNotice("최소 1개 서비스는 표시되어야 합니다.", isError: true);
            return;
        }

        _settings.ShowAntigravity = nextAgy;
        _settings.ShowCodex = nextCodex;
        _settings.ShowClaude = nextClaude;
        SyncTrayState();
        SettingsStore.Save(_settings);
        RenderProviders(force: true);
        UpdateTrayTooltip();

        if (turnedOn)
        {
            _ = RefreshAsync();
        }
    }

    private void SetNotifyLowQuota(bool enabled)
    {
        _settings.NotifyLowQuota = enabled;
        SyncTrayState();
        SettingsStore.Save(_settings);
        ShowNotice(enabled ? "잔여량 20% 이하 시 알림을 켰습니다." : "잔여량 부족 알림을 껐습니다.");
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            // Ignore browser launch failures
        }
    }

    private static StackPanel BuildBucketRow(QuotaBucket bucket)
    {
        var container = new StackPanel();
        var pct = RuntimeCompat.Clamp(bucket.RemainingPercent, 0.0, 100.0);
        var health = HealthBrush(pct);

        var top = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        top.Children.Add(new TextBlock
        {
            Text = bucket.Label,
            Foreground = BrushFromHex(bucket.IsSecondaryGroup ? "#94A3B8" : "#CBD5E1"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        });

        var stats = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (bucket.ResetsAt is DateTimeOffset reset)
        {
            var resetLabel = FormatCountdown(reset);
            if (!string.IsNullOrWhiteSpace(resetLabel))
            {
                stats.Children.Add(new TextBlock
                {
                    Text = $"초기화 {resetLabel}",
                    Foreground = BrushFromHex("#64748B"),
                    FontSize = 10,
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "초기화 예정: " + reset.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                });
            }
        }
        stats.Children.Add(new TextBlock
        {
            Text = $"{Math.Round(pct):0}%",
            Foreground = health,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            MinWidth = 34,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        });

        Grid.SetColumn(stats, 1);
        top.Children.Add(stats);
        container.Children.Add(top);

        var barGrid = new Grid { Height = bucket.IsSecondaryGroup ? 4.5 : 6 };
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.01, pct), GridUnitType.Star) });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.01, 100.0 - pct), GridUnitType.Star) });

        var track = new Border
        {
            Background = BrushFromHex("#1AFFFFFF"),
            CornerRadius = new CornerRadius(3)
        };
        Grid.SetColumnSpan(track, 2);
        barGrid.Children.Add(track);

        if (pct > 0.2)
        {
            var fill = new Border
            {
                Background = health,
                CornerRadius = new CornerRadius(3)
            };
            Grid.SetColumn(fill, 0);
            barGrid.Children.Add(fill);
        }

        container.Children.Add(barGrid);
        return container;
    }

    private void UpdateTrayTooltip()
    {
        var parts = new List<string>(3);
        void TryAdd(string key, string tag)
        {
            if (!_settings.IsProviderVisible(key)) return;
            if (!_providers.TryGetValue(key, out var p) || p.Buckets.Count == 0)
            {
                parts.Add($"{tag}:--");
                return;
            }
            var b = p.Buckets.First();
            parts.Add($"{tag}:{Math.Round(b.RemainingPercent):0}%");
        }

        TryAdd("antigravity", "AGY");
        TryAdd("codex", "GPT");
        TryAdd("claude", "CLD");

        _tray.UpdateTooltip(parts.Count > 0 ? $"AI Usage | {string.Join(" ", parts)}" : "AI 사용량 위젯");
    }

    private static string FormatCountdown(DateTimeOffset resetAt)
    {
        var diff = resetAt - DateTimeOffset.Now;
        if (diff <= TimeSpan.Zero) return "곧";
        if (diff.TotalDays >= 1) return $"{(int)diff.TotalDays}d {diff.Hours}h";
        if (diff.TotalHours >= 1) return $"{(int)diff.TotalHours}h {diff.Minutes}m";
        return $"{Math.Max(1, (int)Math.Ceiling(diff.TotalMinutes))}m";
    }

    private static string FormatAge(DateTimeOffset at)
    {
        var diff = DateTimeOffset.Now - at;
        if (diff.TotalMinutes < 1) return "방금";
        if (diff.TotalHours < 1) return $"{(int)diff.TotalMinutes}분 전";
        if (diff.TotalDays < 1) return $"{(int)diff.TotalHours}시간 전";
        return $"{(int)diff.TotalDays}일 전";
    }

    private static Brush HealthBrush(double remainingPct)
    {
        if (remainingPct >= 50) return BrushFromHex("#34D399");
        if (remainingPct >= 20) return BrushFromHex("#FBBF24");
        return BrushFromHex("#F87171");
    }

    private static SolidColorBrush BrushFromHex(string hex)
    {
        if (BrushCache.TryGetValue(hex, out var cached)) return cached;
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        BrushCache[hex] = brush;
        return brush;
    }

    private static SolidColorBrush BrushFromArgb(byte a, byte r, byte g, byte b)
    {
        var key = $"#{a:X2}{r:X2}{g:X2}{b:X2}";
        if (BrushCache.TryGetValue(key, out var cached)) return cached;
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        BrushCache[key] = brush;
        return brush;
    }

    private static ProviderUsage LoadingCard(string key, string name, string accent) => new()
    {
        Key = key,
        DisplayName = name,
        AccentHex = accent,
        Status = ProviderStatus.Loading
    };

    private void SetTopmost(bool value)
    {
        _settings.Topmost = value;
        Topmost = value;
        UpdatePinButtonVisual();
        SyncTrayState();
        SettingsStore.Save(_settings);
    }

    private void SetCompact(bool value)
    {
        _settings.Compact = value;
        UpdateCompactButtonVisual();
        UpdateCountdownTimerState();
        SyncTrayState();
        SettingsStore.Save(_settings);
        RenderProviders(force: true);
    }

    private void SetOpacity(double value)
    {
        _settings.Opacity = RuntimeCompat.Clamp(value, 0.55, 1.0);
        Opacity = _settings.Opacity;
        SyncTrayState();
        SettingsStore.Save(_settings);
    }

    private void SetRefreshInterval(int seconds)
    {
        _settings.RefreshSeconds = RuntimeCompat.Clamp(seconds, 30, 600);
        _refreshTimer.Interval = TimeSpan.FromSeconds(_settings.RefreshSeconds);
        SyncTrayState();
        SettingsStore.Save(_settings);
    }

    private void SetAutoStart(bool enabled)
    {
        SettingsStore.SetAutoStartEnabled(enabled);
        SyncTrayState();
    }

    private void UpdatePinButtonVisual()
    {
        PinBtn.Foreground = _settings.Topmost ? BrushFromHex("#60A5FA") : BrushFromHex("#64748B");
        PinBtn.ToolTip = _settings.Topmost ? "항상 위에 고정: 켜짐" : "항상 위에 고정: 꺼짐";
    }

    private void UpdateCompactButtonVisual()
    {
        CompactBtn.Foreground = _settings.Compact ? BrushFromHex("#60A5FA") : BrushFromHex("#94A3B8");
        CompactBtn.ToolTip = _settings.Compact ? "자세히 보기" : "한 줄 간단 보기";
    }

    private void OpenGuide()
    {
        var dir = System.IO.Path.GetDirectoryName(RuntimeCompat.ExecutablePath) ?? AppContext.BaseDirectory;
        var candidates = new[]
        {
            System.IO.Path.Combine(dir, "사용설명서.html"),
            System.IO.Path.Combine(dir, "README.txt"),
            System.IO.Path.Combine(dir, "..", "..", "dist-templates", "사용설명서.html")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                return;
            }
        }

        ShowNotice("같은 폴더에 사용설명서.html 파일이 없습니다.", isError: true);
    }

    private void OpenDataFolder()
    {
        Directory.CreateDirectory(ClaudeProvider.DataDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{ClaudeProvider.DataDirectory}\"",
            UseShellExecute = true
        });
    }

    private void ExitApplication()
    {
        Close();
        Application.Current.Shutdown();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            SetCompact(!_settings.Compact);
            e.Handled = true;
        }
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.ClickCount == 1)
        {
            DragMove();
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            _ = RefreshAsync();
        }
    }

    private void RefreshBtn_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync();
    private void PinBtn_Click(object sender, RoutedEventArgs e) => SetTopmost(!_settings.Topmost);
    private void CompactBtn_Click(object sender, RoutedEventArgs e) => SetCompact(!_settings.Compact);
    private void HideBtn_Click(object sender, RoutedEventArgs e) => HideToTray();
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void CardContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        MenuShowAntigravity.IsChecked = _settings.ShowAntigravity;
        MenuShowCodex.IsChecked = _settings.ShowCodex;
        MenuShowClaude.IsChecked = _settings.ShowClaude;
        MenuTopmost.IsChecked = _settings.Topmost;
        MenuCompact.IsChecked = _settings.Compact;
        MenuNotifyLowQuota.IsChecked = _settings.NotifyLowQuota;
        MenuAutoStart.IsChecked = SettingsStore.IsAutoStartEnabled();
        MenuCheckUpdate.Header = _availableUpdate is not null
            ? $"업데이트 ({_availableUpdate.TagName} 가능)"
            : $"업데이트 확인 ({UpdateService.CurrentVersionTag})";

        foreach (var child in MenuOpacityRoot.Items.OfType<MenuItem>())
        {
            if (double.TryParse(child.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var preset))
            {
                child.IsChecked = Math.Abs(_settings.Opacity - preset) < 0.03;
            }
        }

        foreach (var child in MenuIntervalRoot.Items.OfType<MenuItem>())
        {
            if (int.TryParse(child.Tag?.ToString(), out var sec))
            {
                child.IsChecked = _settings.RefreshSeconds == sec;
            }
        }
    }

    private void MenuRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync();
    private void MenuTopmost_Click(object sender, RoutedEventArgs e) => SetTopmost(MenuTopmost.IsChecked);
    private void MenuCompact_Click(object sender, RoutedEventArgs e) => SetCompact(MenuCompact.IsChecked);
    private void MenuNotifyLowQuota_Click(object sender, RoutedEventArgs e) => SetNotifyLowQuota(MenuNotifyLowQuota.IsChecked);
    private void MenuAutoStart_Click(object sender, RoutedEventArgs e) => SetAutoStart(MenuAutoStart.IsChecked);
    private void MenuOpenGuide_Click(object sender, RoutedEventArgs e) => OpenGuide();
    private void MenuCheckUpdate_Click(object sender, RoutedEventArgs e) => _ = CheckForUpdateAsync(userInitiated: true);
    private void UpdateNowBtn_Click(object sender, RoutedEventArgs e) => _ = ApplyUpdateAsync();
    private void MenuOpenData_Click(object sender, RoutedEventArgs e) => OpenDataFolder();
    private void MenuHide_Click(object sender, RoutedEventArgs e) => HideToTray();
    private void MenuExit_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void MenuToggleProvider_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string key)
        {
            ToggleProviderVisibility(key);
        }
    }

    private void MenuLoginProvider_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string key)
        {
            LaunchProviderLogin(key);
        }
    }

    private void MenuOpacity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && double.TryParse(item.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
        {
            SetOpacity(val);
        }
    }

    private void MenuInterval_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && int.TryParse(item.Tag?.ToString(), out var sec))
        {
            SetRefreshInterval(sec);
        }
    }
}
