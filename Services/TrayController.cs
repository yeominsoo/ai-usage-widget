using System.Drawing;
using System.Drawing.Drawing2D;
using WinForms = System.Windows.Forms;

namespace AiUsageWidget.Services;

public sealed class TrayController : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ToolStripMenuItem _topmostItem;
    private readonly WinForms.ToolStripMenuItem _compactItem;
    private readonly WinForms.ToolStripMenuItem _autoStartItem;
    private readonly Icon _icon;

    public event Action? ToggleVisibilityRequested;
    public event Action? RefreshRequested;
    public event Action<string>? LoginProviderRequested;
    public event Action? InstallClaudeHookRequested;
    public event Action? UninstallClaudeHookRequested;
    public event Action<bool>? TopmostChanged;
    public event Action<bool>? CompactChanged;
    public event Action<double>? OpacityChanged;
    public event Action<int>? RefreshIntervalChanged;
    public event Action<bool>? AutoStartChanged;
    public event Action? OpenGuideRequested;
    public event Action? CheckUpdateRequested;
    public event Action? OpenDataFolderRequested;
    public event Action? ExitRequested;

    public TrayController(bool topmost, bool compact, double opacity, int refreshSeconds, bool autoStart)
    {
        _icon = CreateTrayIcon();

        var menu = new WinForms.ContextMenuStrip();

        var showItem = new WinForms.ToolStripMenuItem("위젯 보이기 / 숨기기");
        showItem.Click += (_, _) => ToggleVisibilityRequested?.Invoke();
        menu.Items.Add(showItem);

        var refreshItem = new WinForms.ToolStripMenuItem("지금 새로고침");
        refreshItem.Click += (_, _) => RefreshRequested?.Invoke();
        menu.Items.Add(refreshItem);

        var accountsMenu = new WinForms.ToolStripMenuItem("계정 로그인 / 연동 설정");
        var agyLogin = new WinForms.ToolStripMenuItem("Antigravity 로그인");
        agyLogin.Click += (_, _) => LoginProviderRequested?.Invoke("antigravity");
        accountsMenu.DropDownItems.Add(agyLogin);

        var codexLogin = new WinForms.ToolStripMenuItem("GPT (Codex) 로그인");
        codexLogin.Click += (_, _) => LoginProviderRequested?.Invoke("codex");
        accountsMenu.DropDownItems.Add(codexLogin);

        var claudeLogin = new WinForms.ToolStripMenuItem("Claude 로그인");
        claudeLogin.Click += (_, _) => LoginProviderRequested?.Invoke("claude");
        accountsMenu.DropDownItems.Add(claudeLogin);

        accountsMenu.DropDownItems.Add(new WinForms.ToolStripSeparator());

        var hookInstall = new WinForms.ToolStripMenuItem("Claude 자동 연동 켜기");
        hookInstall.Click += (_, _) => InstallClaudeHookRequested?.Invoke();
        accountsMenu.DropDownItems.Add(hookInstall);

        var hookRemove = new WinForms.ToolStripMenuItem("Claude 자동 연동 끄기");
        hookRemove.Click += (_, _) => UninstallClaudeHookRequested?.Invoke();
        accountsMenu.DropDownItems.Add(hookRemove);

        menu.Items.Add(accountsMenu);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        _topmostItem = new WinForms.ToolStripMenuItem("항상 위에 고정")
        {
            CheckOnClick = true,
            Checked = topmost
        };
        _topmostItem.Click += (_, _) => TopmostChanged?.Invoke(_topmostItem.Checked);
        menu.Items.Add(_topmostItem);

        _compactItem = new WinForms.ToolStripMenuItem("한 줄 간단 보기")
        {
            CheckOnClick = true,
            Checked = compact
        };
        _compactItem.Click += (_, _) => CompactChanged?.Invoke(_compactItem.Checked);
        menu.Items.Add(_compactItem);

        var opacityMenu = new WinForms.ToolStripMenuItem("투명도");
        foreach (var (label, preset) in new[] { ("100% (진하게)", 1.0), ("94% (기본)", 0.94), ("85%", 0.85), ("72% (연하게)", 0.72) })
        {
            var item = new WinForms.ToolStripMenuItem(label)
            {
                Checked = Math.Abs(opacity - preset) < 0.03
            };
            var captured = preset;
            item.Click += (_, _) =>
            {
                foreach (WinForms.ToolStripMenuItem sibling in opacityMenu.DropDownItems)
                    sibling.Checked = sibling == item;
                OpacityChanged?.Invoke(captured);
            };
            opacityMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(opacityMenu);

        var intervalMenu = new WinForms.ToolStripMenuItem("자동 새로고침 주기");
        foreach (var (label, sec) in new[] { ("30초마다", 30), ("1분마다 (기본)", 60), ("2분마다", 120), ("5분마다", 300) })
        {
            var item = new WinForms.ToolStripMenuItem(label)
            {
                Checked = refreshSeconds == sec
            };
            var captured = sec;
            item.Click += (_, _) =>
            {
                foreach (WinForms.ToolStripMenuItem sibling in intervalMenu.DropDownItems)
                    sibling.Checked = sibling == item;
                RefreshIntervalChanged?.Invoke(captured);
            };
            intervalMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(intervalMenu);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        _autoStartItem = new WinForms.ToolStripMenuItem("컴퓨터 켤 때 자동 실행")
        {
            CheckOnClick = true,
            Checked = autoStart
        };
        _autoStartItem.Click += (_, _) => AutoStartChanged?.Invoke(_autoStartItem.Checked);
        menu.Items.Add(_autoStartItem);

        var guideItem = new WinForms.ToolStripMenuItem("사용 설명서 열기");
        guideItem.Click += (_, _) => OpenGuideRequested?.Invoke();
        menu.Items.Add(guideItem);

        var updateItem = new WinForms.ToolStripMenuItem($"업데이트 확인 ({UpdateService.CurrentVersionTag})");
        updateItem.Click += (_, _) => CheckUpdateRequested?.Invoke();
        menu.Items.Add(updateItem);

        var folderItem = new WinForms.ToolStripMenuItem("설정 폴더 열기");
        folderItem.Click += (_, _) => OpenDataFolderRequested?.Invoke();
        menu.Items.Add(folderItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        var exitItem = new WinForms.ToolStripMenuItem("종료");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();
        menu.Items.Add(exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = "AI 사용량 위젯",
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                ToggleVisibilityRequested?.Invoke();
            }
        };
    }

    public void SyncState(bool topmost, bool compact)
    {
        _topmostItem.Checked = topmost;
        _compactItem.Checked = compact;
    }

    public void UpdateTooltip(string summary)
    {
        var text = summary.Length > 63 ? summary[..63] : summary;
        _notifyIcon.Text = text;
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(240, 20, 25, 36));
        using var borderPen = new Pen(Color.FromArgb(200, 96, 165, 250), 2f);
        g.FillEllipse(bgBrush, 2, 2, 28, 28);
        g.DrawEllipse(borderPen, 2, 2, 28, 28);

        using var blue = new SolidBrush(Color.FromArgb(255, 96, 165, 250));
        using var green = new SolidBrush(Color.FromArgb(255, 16, 185, 129));
        using var amber = new SolidBrush(Color.FromArgb(255, 232, 145, 91));
        g.FillRectangle(blue, 8, 10, 4, 13);
        g.FillRectangle(green, 14, 7, 4, 16);
        g.FillRectangle(amber, 20, 12, 4, 11);

        var hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _icon.Dispose();
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);
    }
}
