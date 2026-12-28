using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AiUsageWidget.Models;

namespace AiUsageWidget.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW tray controller with balloon alerts and native menus.
/// Avoids loading System.Windows.Forms and System.Drawing to save ~15-25 MB RAM.
/// </summary>
public sealed class TrayController : IDisposable
{
    private const int WmUser = 0x0400;
    private const int WmTrayCallback = WmUser + 0x101;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint NifMessage = 0x01;
    private const uint NifIcon = 0x02;
    private const uint NifTip = 0x04;
    private const uint NifInfo = 0x10;
    private const uint NiifWarning = 0x02;
    private const uint NimAdd = 0x00;
    private const uint NimModify = 0x01;
    private const uint NimDelete = 0x02;

    private const uint MfString = 0x0000;
    private const uint MfChecked = 0x0008;
    private const uint MfPopup = 0x0010;
    private const uint MfSeparator = 0x0800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const uint CmdToggle = 1001;
    private const uint CmdRefresh = 1002;
    private const uint CmdLoginAgy = 1010;
    private const uint CmdLoginCodex = 1011;
    private const uint CmdLoginClaude = 1012;
    private const uint CmdShowAgy = 1015;
    private const uint CmdShowCodex = 1016;
    private const uint CmdShowClaude = 1017;
    private const uint CmdTopmost = 1020;
    private const uint CmdCompact = 1021;
    private const uint CmdNotifyLow = 1022;
    private const uint CmdOpacity100 = 1030;
    private const uint CmdOpacity94 = 1031;
    private const uint CmdOpacity85 = 1032;
    private const uint CmdOpacity72 = 1033;
    private const uint CmdInt60 = 1040;
    private const uint CmdInt120 = 1041;
    private const uint CmdInt180 = 1042;
    private const uint CmdInt300 = 1043;
    private const uint CmdInt600 = 1044;
    private const uint CmdAutoStart = 1050;
    private const uint CmdGuide = 1051;
    private const uint CmdCheckUpdate = 1052;
    private const uint CmdOpenData = 1053;
    private const uint CmdExit = 1099;

    private readonly IntPtr _iconHandle;
    private readonly uint _taskbarCreatedMsg;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _added;
    private bool _disposed;

    private bool _topmost;
    private bool _compact;
    private double _opacity;
    private int _refreshSeconds;
    private bool _showAgy;
    private bool _showCodex;
    private bool _showClaude;
    private bool _notifyLowQuota;
    private bool _autoStart;
    private string _tooltip = "AI 사용량 위젯";

    public event Action? ToggleVisibilityRequested;
    public event Action? RefreshRequested;
    public event Action<string>? LoginProviderRequested;
    public event Action<string>? ToggleProviderRequested;
    public event Action<bool>? TopmostChanged;
    public event Action<bool>? CompactChanged;
    public event Action<bool>? NotifyLowQuotaChanged;
    public event Action<double>? OpacityChanged;
    public event Action<int>? RefreshIntervalChanged;
    public event Action<bool>? AutoStartChanged;
    public event Action? OpenGuideRequested;
    public event Action? CheckUpdateRequested;
    public event Action? OpenDataFolderRequested;
    public event Action? ExitRequested;

    public TrayController(WidgetSettings settings, bool autoStart)
    {
        SyncState(settings, autoStart);
        _iconHandle = CreateTrayIcon32();
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
    }

    public void Attach(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        AddNotifyIcon();
    }

    public void SyncState(WidgetSettings settings, bool autoStart)
    {
        _topmost = settings.Topmost;
        _compact = settings.Compact;
        _opacity = settings.Opacity;
        _refreshSeconds = settings.RefreshSeconds;
        _showAgy = settings.ShowAntigravity;
        _showCodex = settings.ShowCodex;
        _showClaude = settings.ShowClaude;
        _notifyLowQuota = settings.NotifyLowQuota;
        _autoStart = autoStart;
    }

    public void UpdateTooltip(string summary)
    {
        _tooltip = summary.Length > 120 ? summary.Substring(0, 120) : summary;
        if (!_added || _hwnd == IntPtr.Zero) return;

        var nid = CreateData();
        nid.uFlags = NifTip;
        Shell_NotifyIcon(NimModify, ref nid);
    }

    public void ShowBalloon(string title, string message)
    {
        if (!_added || _hwnd == IntPtr.Zero) return;

        var nid = CreateData();
        nid.uFlags = NifInfo;
        nid.szInfoTitle = title.Length > 60 ? title.Substring(0, 60) : title;
        nid.szInfo = message.Length > 250 ? message.Substring(0, 250) : message;
        nid.dwInfoFlags = NiifWarning;
        nid.uTimeoutOrVersion = 6000;
        Shell_NotifyIcon(NimModify, ref nid);
    }

    private void AddNotifyIcon()
    {
        if (_hwnd == IntPtr.Zero) return;
        var nid = CreateData();
        nid.uFlags = NifMessage | NifIcon | NifTip;
        _added = Shell_NotifyIcon(NimAdd, ref nid);
    }

    private NotifyIconData CreateData() => new()
    {
        cbSize = (uint)Marshal.SizeOf(typeof(NotifyIconData)),
        hWnd = _hwnd,
        uID = 1,
        uCallbackMessage = WmTrayCallback,
        hIcon = _iconHandle,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = ""
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            AddNotifyIcon();
            return IntPtr.Zero;
        }

        if (msg == WmTrayCallback)
        {
            var mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == WmLButtonUp)
            {
                ToggleVisibilityRequested?.Invoke();
                handled = true;
            }
            else if (mouseMsg == WmRButtonUp || mouseMsg == WmContextMenu)
            {
                ShowNativeContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowNativeContextMenu()
    {
        var menu = CreatePopupMenu();
        var accountsMenu = CreatePopupMenu();
        var providersMenu = CreatePopupMenu();
        var opacityMenu = CreatePopupMenu();
        var intervalMenu = CreatePopupMenu();

        try
        {
            AppendMenu(menu, MfString, (UIntPtr)CmdToggle, "위젯 보이기 / 숨기기");
            AppendMenu(menu, MfString, (UIntPtr)CmdRefresh, "지금 새로고침");

            AppendMenu(accountsMenu, MfString, (UIntPtr)CmdLoginAgy, "Antigravity 로그인");
            AppendMenu(accountsMenu, MfString, (UIntPtr)CmdLoginCodex, "GPT (Codex) 로그인");
            AppendMenu(accountsMenu, MfString, (UIntPtr)CmdLoginClaude, "Claude 로그인");
            AppendMenu(menu, MfPopup, (UIntPtr)(ulong)accountsMenu.ToInt64(), "계정 로그인");

            AppendMenu(providersMenu, MfString | (_showAgy ? MfChecked : 0), (UIntPtr)CmdShowAgy, "Antigravity");
            AppendMenu(providersMenu, MfString | (_showCodex ? MfChecked : 0), (UIntPtr)CmdShowCodex, "GPT (Codex)");
            AppendMenu(providersMenu, MfString | (_showClaude ? MfChecked : 0), (UIntPtr)CmdShowClaude, "Claude");
            AppendMenu(menu, MfPopup, (UIntPtr)(ulong)providersMenu.ToInt64(), "표시할 서비스");

            AppendMenu(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenu(menu, MfString | (_topmost ? MfChecked : 0), (UIntPtr)CmdTopmost, "항상 위에 고정");
            AppendMenu(menu, MfString | (_compact ? MfChecked : 0), (UIntPtr)CmdCompact, "한 줄 간단 보기");
            AppendMenu(menu, MfString | (_notifyLowQuota ? MfChecked : 0), (UIntPtr)CmdNotifyLow, "잔여량 부족 알림 (20% 이하)");

            AppendMenu(opacityMenu, MfString | (Math.Abs(_opacity - 1.0) < 0.03 ? MfChecked : 0), (UIntPtr)CmdOpacity100, "100% (진하게)");
            AppendMenu(opacityMenu, MfString | (Math.Abs(_opacity - 0.94) < 0.03 ? MfChecked : 0), (UIntPtr)CmdOpacity94, "94% (기본)");
            AppendMenu(opacityMenu, MfString | (Math.Abs(_opacity - 0.85) < 0.03 ? MfChecked : 0), (UIntPtr)CmdOpacity85, "85%");
            AppendMenu(opacityMenu, MfString | (Math.Abs(_opacity - 0.72) < 0.03 ? MfChecked : 0), (UIntPtr)CmdOpacity72, "72% (연하게)");
            AppendMenu(menu, MfPopup, (UIntPtr)(ulong)opacityMenu.ToInt64(), "투명도");

            AppendMenu(intervalMenu, MfString | (_refreshSeconds == 60 ? MfChecked : 0), (UIntPtr)CmdInt60, "1분마다");
            AppendMenu(intervalMenu, MfString | (_refreshSeconds == 120 ? MfChecked : 0), (UIntPtr)CmdInt120, "2분마다 (기본)");
            AppendMenu(intervalMenu, MfString | (_refreshSeconds == 180 ? MfChecked : 0), (UIntPtr)CmdInt180, "3분마다");
            AppendMenu(intervalMenu, MfString | (_refreshSeconds == 300 ? MfChecked : 0), (UIntPtr)CmdInt300, "5분마다");
            AppendMenu(intervalMenu, MfString | (_refreshSeconds == 600 ? MfChecked : 0), (UIntPtr)CmdInt600, "10분마다");
            AppendMenu(menu, MfPopup, (UIntPtr)(ulong)intervalMenu.ToInt64(), "자동 새로고침 주기");

            AppendMenu(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenu(menu, MfString | (_autoStart ? MfChecked : 0), (UIntPtr)CmdAutoStart, "컴퓨터 켤 때 자동 실행");
            AppendMenu(menu, MfString, (UIntPtr)CmdGuide, "사용 설명서 열기");
            AppendMenu(menu, MfString, (UIntPtr)CmdCheckUpdate, $"업데이트 확인 ({UpdateService.CurrentVersionTag})");
            AppendMenu(menu, MfString, (UIntPtr)CmdOpenData, "설정 폴더 열기");
            AppendMenu(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenu(menu, MfString, (UIntPtr)CmdExit, "종료");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            var cmd = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);

            DispatchCommand(cmd);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void DispatchCommand(uint cmd)
    {
        switch (cmd)
        {
            case CmdToggle: ToggleVisibilityRequested?.Invoke(); break;
            case CmdRefresh: RefreshRequested?.Invoke(); break;
            case CmdLoginAgy: LoginProviderRequested?.Invoke("antigravity"); break;
            case CmdLoginCodex: LoginProviderRequested?.Invoke("codex"); break;
            case CmdLoginClaude: LoginProviderRequested?.Invoke("claude"); break;
            case CmdShowAgy: ToggleProviderRequested?.Invoke("antigravity"); break;
            case CmdShowCodex: ToggleProviderRequested?.Invoke("codex"); break;
            case CmdShowClaude: ToggleProviderRequested?.Invoke("claude"); break;
            case CmdTopmost: TopmostChanged?.Invoke(!_topmost); break;
            case CmdCompact: CompactChanged?.Invoke(!_compact); break;
            case CmdNotifyLow: NotifyLowQuotaChanged?.Invoke(!_notifyLowQuota); break;
            case CmdOpacity100: OpacityChanged?.Invoke(1.0); break;
            case CmdOpacity94: OpacityChanged?.Invoke(0.94); break;
            case CmdOpacity85: OpacityChanged?.Invoke(0.85); break;
            case CmdOpacity72: OpacityChanged?.Invoke(0.72); break;
            case CmdInt60: RefreshIntervalChanged?.Invoke(60); break;
            case CmdInt120: RefreshIntervalChanged?.Invoke(120); break;
            case CmdInt180: RefreshIntervalChanged?.Invoke(180); break;
            case CmdInt300: RefreshIntervalChanged?.Invoke(300); break;
            case CmdInt600: RefreshIntervalChanged?.Invoke(600); break;
            case CmdAutoStart: AutoStartChanged?.Invoke(!_autoStart); break;
            case CmdGuide: OpenGuideRequested?.Invoke(); break;
            case CmdCheckUpdate: CheckUpdateRequested?.Invoke(); break;
            case CmdOpenData: OpenDataFolderRequested?.Invoke(); break;
            case CmdExit: ExitRequested?.Invoke(); break;
        }
    }

    private static IntPtr CreateTrayIcon32()
    {
        const int size = 32;
        var pixels = new uint[size * size];

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x - 15.5;
                var dy = y - 15.5;
                var dist = Math.Sqrt(dx * dx + dy * dy);

                uint col = 0x00000000;
                if (dist <= 13.0)
                {
                    col = 0xF0141924;
                }
                else if (dist <= 14.8)
                {
                    col = 0xD860A5FA;
                }

                if (x >= 8 && x <= 11 && y >= 10 && y <= 22) col = 0xFF60A5FA;
                else if (x >= 14 && x <= 17 && y >= 7 && y <= 22) col = 0xFF10B981;
                else if (x >= 20 && x <= 23 && y >= 12 && y <= 22) col = 0xFFE8915B;

                pixels[y * size + x] = col;
            }
        }

        var bmi = new BitmapV5Header
        {
            bV5Size = (uint)Marshal.SizeOf(typeof(BitmapV5Header)),
            bV5Width = size,
            bV5Height = -size,
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = 3,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000
        };

        var hdc = GetDC(IntPtr.Zero);
        IntPtr colorBmp = IntPtr.Zero;
        IntPtr maskBmp = IntPtr.Zero;
        try
        {
            colorBmp = CreateDIBSection(hdc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
            if (colorBmp == IntPtr.Zero || bits == IntPtr.Zero) return IntPtr.Zero;

            var rawBytes = new byte[pixels.Length * 4];
            Buffer.BlockCopy(pixels, 0, rawBytes, 0, rawBytes.Length);
            Marshal.Copy(rawBytes, 0, bits, rawBytes.Length);

            maskBmp = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            var ii = new IconInfo
            {
                fIcon = true,
                hbmMask = maskBmp,
                hbmColor = colorBmp
            };
            return CreateIconIndirect(ref ii);
        }
        finally
        {
            if (colorBmp != IntPtr.Zero) DeleteObject(colorBmp);
            if (maskBmp != IntPtr.Zero) DeleteObject(maskBmp);
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_added && _hwnd != IntPtr.Zero)
        {
            var nid = CreateData();
            Shell_NotifyIcon(NimDelete, ref nid);
            _added = false;
        }

        _hwndSource?.RemoveHook(WndProc);
        if (_iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapV5Header
    {
        public uint bV5Size;
        public int bV5Width;
        public int bV5Height;
        public ushort bV5Planes;
        public ushort bV5BitCount;
        public uint bV5Compression;
        public uint bV5SizeImage;
        public int bV5XPelsPerMeter;
        public int bV5YPelsPerMeter;
        public uint bV5ClrUsed;
        public uint bV5ClrImportant;
        public uint bV5RedMask;
        public uint bV5GreenMask;
        public uint bV5BlueMask;
        public uint bV5AlphaMask;
        public uint bV5CSType;
        public int bV5EndpointsR_X, bV5EndpointsR_Y, bV5EndpointsR_Z;
        public int bV5EndpointsG_X, bV5EndpointsG_Y, bV5EndpointsG_Z;
        public int bV5EndpointsB_X, bV5EndpointsB_Y, bV5EndpointsB_Z;
        public uint bV5GammaRed;
        public uint bV5GammaGreen;
        public uint bV5GammaBlue;
        public uint bV5Intent;
        public uint bV5ProfileData;
        public uint bV5ProfileSize;
        public uint bV5Reserved;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NotifyIconData lpdata);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo piconinfo);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapV5Header pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint cPlanes, uint cBitsPerPel, IntPtr lpvBits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
