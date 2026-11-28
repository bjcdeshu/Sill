#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Sill.App.Branding;
using Sill.App.Hotkeys;
using Sill.App.Platform;
using Sill.App.Services;
using Sill.Contracts;

namespace Sill.App.Tray;

/// <summary>
/// Win32 <c>Shell_NotifyIconW</c> System Tray controller with StartAllBack/Explorer <c>TaskbarCreated</c>
/// &amp; DPI change icon recovery, hosting the zero-idle-WPF Direct2D1 <see cref="TrayFlyoutWindow"/>
/// (with 250ms re-click toggle debounce and a minimal 4-item Win32 <c>TrackPopupMenu</c> fallback).
/// </summary>
public sealed class SystemTrayController : IDisposable
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_SHOWTIP = 0x00000080;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_CONTEXTMENU = 0x007B;

    private const int SM_CXSMICON = 49;
    private const uint TrayIconId = 1;
    private const long ReclickToggleDebounceMs = 250;

    // Minimal Win32 fallback menu flags & command IDs
    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_CHECKED = 0x00000008;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;

    private const int CmdToggleVisible = 1001;
    private const int CmdRefreshLyrics = 1002;
    private const int CmdOpenSettings = 1003;
    private const int CmdQuit = 1004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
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
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out StaMessageWindow.POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    private readonly StaMessageWindow _messageWindow;
    private readonly SceneCoordinator _coordinator;
    private readonly GlobalHotkeyManager _hotkeyManager;

    private SafeIconHandle _activeIcon;
    private SafeIconHandle _dimmedIcon;
    private int _renderedIconSizePx;

    private TrayFlyoutWindow? _activeFlyout;
    private long _lastDeactivatedCloseTick = -10_000;
    private long _lastCheckedEnvRevision = -1;
    private bool _suppressNextLeftButtonUp;
    private bool _iconAdded;
    private bool _lastDimmedState;
    private string _lastTooltip = string.Empty;
    private bool _disposed;

    public SystemTrayController(
        StaMessageWindow messageWindow,
        SceneCoordinator coordinator,
        GlobalHotkeyManager hotkeyManager)
    {
        _messageWindow = messageWindow ?? throw new ArgumentNullException(nameof(messageWindow));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _hotkeyManager = hotkeyManager ?? throw new ArgumentNullException(nameof(hotkeyManager));

        _lastCheckedEnvRevision = _coordinator.CurrentScene.Environment.Revision;
        _renderedIconSizePx = QuerySmallIconSizePx();
        _activeIcon = SillVectorIconFactory.CreateTrayIcon(_renderedIconSizePx, dimmed: false);
        _dimmedIcon = SillVectorIconFactory.CreateTrayIcon(_renderedIconSizePx, dimmed: true);

        _messageWindow.TrayMessageReceived += OnTrayMessageReceived;
        _messageWindow.TaskbarCreated += OnTaskbarCreated;
        _messageWindow.DisplayMetricsChanged += OnDisplayMetricsChanged;
        _coordinator.ScenePublished += OnScenePublished;
        _hotkeyManager.StatusChanged += OnHotkeyStatusChanged;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _messageWindow.Invoke(() =>
        {
            AddOrModifyTrayIcon(forceReAdd: true);
            return true;
        });
    }

    private static int QuerySmallIconSizePx()
    {
        const uint MONITOR_DEFAULTTOPRIMARY = 1;
        const int MDT_EFFECTIVE_DPI = 0;

        try
        {
            IntPtr taskbarHwnd = FindWindowW("Shell_TrayWnd", null);
            IntPtr hMon = MonitorFromWindow(taskbarHwnd, MONITOR_DEFAULTTOPRIMARY);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
            {
                int forDpi = GetSystemMetricsForDpi(SM_CXSMICON, dpiX);
                if (forDpi > 0)
                {
                    return Math.Clamp(forDpi, 16, 64);
                }
            }
        }
        catch
        {
        }

        return Math.Clamp(GetSystemMetrics(SM_CXSMICON), 16, 64);
    }

    private void OnTaskbarCreated()
    {
        if (_disposed)
        {
            return;
        }
        _iconAdded = false;
        EnsureIconsMatchCurrentDpi(out _);
        AddOrModifyTrayIcon(forceReAdd: true);
    }

    private void OnDisplayMetricsChanged()
    {
        if (_disposed)
        {
            return;
        }

        if (EnsureIconsMatchCurrentDpi(out SafeIconHandle[]? staleHandles))
        {
            AddOrModifyTrayIcon(forceReAdd: false, forceIconRefresh: true);
            if (staleHandles is not null)
            {
                foreach (SafeIconHandle h in staleHandles)
                {
                    h.Dispose();
                }
            }
        }
    }

    private bool EnsureIconsMatchCurrentDpi(out SafeIconHandle[]? staleHandles)
    {
        staleHandles = null;
        int currentPx = QuerySmallIconSizePx();
        if (currentPx == _renderedIconSizePx)
        {
            return false;
        }

        SafeIconHandle nextActive = SillVectorIconFactory.CreateTrayIcon(currentPx, dimmed: false);
        SafeIconHandle nextDimmed = SillVectorIconFactory.CreateTrayIcon(currentPx, dimmed: true);
        staleHandles = new[] { _activeIcon, _dimmedIcon };
        _activeIcon = nextActive;
        _dimmedIcon = nextDimmed;
        _renderedIconSizePx = currentPx;
        return true;
    }

    private void OnScenePublished(OverlayScene scene)
    {
        if (_disposed)
        {
            return;
        }
        long envRev = scene.Environment.Revision;
        _messageWindow.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            bool dpiChanged = false;
            SafeIconHandle[]? stale = null;
            if (envRev != _lastCheckedEnvRevision)
            {
                _lastCheckedEnvRevision = envRev;
                dpiChanged = EnsureIconsMatchCurrentDpi(out stale);
            }
            AddOrModifyTrayIcon(forceReAdd: false, forceIconRefresh: dpiChanged);
            if (stale is not null)
            {
                foreach (SafeIconHandle h in stale) h.Dispose();
            }
        });
    }

    private void OnHotkeyStatusChanged(IReadOnlyList<HotkeyBindingStatus> _)
    {
        if (_disposed)
        {
            return;
        }
        _messageWindow.Post(() => AddOrModifyTrayIcon(forceReAdd: false));
    }

    private void AddOrModifyTrayIcon(bool forceReAdd, bool forceIconRefresh = false)
    {
        if (_disposed || _messageWindow.Handle == IntPtr.Zero)
        {
            return;
        }

        OverlayScene scene = _coordinator.CurrentScene;
        IReadOnlyList<HotkeyBindingStatus> hotkeys = _hotkeyManager.GetStatuses();
        TrayFlyoutModel model = TrayFlyoutModel.Build(scene, hotkeys);

        bool dimmed = !model.IsIslandVisible;
        if (!forceReAdd &&
            !forceIconRefresh &&
            _iconAdded &&
            dimmed == _lastDimmedState &&
            string.Equals(model.TooltipText, _lastTooltip, StringComparison.Ordinal))
        {
            return;
        }

        SafeIconHandle chosenIcon = dimmed ? _dimmedIcon : _activeIcon;
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageWindow.Handle,
            uID = TrayIconId,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP,
            uCallbackMessage = StaMessageWindow.WM_TRAYICON,
            hIcon = chosenIcon.DangerousGetHandle(),
            szTip = model.TooltipText,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

        if (!_iconAdded || forceReAdd)
        {
            if (forceReAdd && _iconAdded)
            {
                Shell_NotifyIconW(NIM_DELETE, ref nid);
            }

            _iconAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
        }
        else
        {
            if (!Shell_NotifyIconW(NIM_MODIFY, ref nid))
            {
                _iconAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
            }
        }

        _lastDimmedState = dimmed;
        _lastTooltip = model.TooltipText;
    }

    private void OnTrayMessageReceived(IntPtr wParam, IntPtr lParam)
    {
        if (_disposed)
        {
            return;
        }

        int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
        switch (mouseMsg)
        {
            case WM_LBUTTONDBLCLK:
                _suppressNextLeftButtonUp = true;
                CloseActiveFlyout();
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenSettings));
                break;

            case WM_MBUTTONUP:
                _suppressNextLeftButtonUp = false;
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.PlayPause));
                break;

            case WM_LBUTTONUP:
                if (_suppressNextLeftButtonUp)
                {
                    _suppressNextLeftButtonUp = false;
                    break;
                }
                ToggleOrOpenFlyout();
                break;

            case WM_RBUTTONUP:
            case WM_CONTEXTMENU:
                _suppressNextLeftButtonUp = false;
                ToggleOrOpenFlyout();
                break;
        }
    }

    private void ToggleOrOpenFlyout()
    {
        if (_disposed)
        {
            return;
        }

        if (_activeFlyout is { IsOpen: true })
        {
            CloseActiveFlyout();
            return;
        }

        long nowTick = Environment.TickCount64;
        if (nowTick - _lastDeactivatedCloseTick < ReclickToggleDebounceMs)
        {
            return;
        }

        CloseActiveFlyout();

        try
        {
            RectPx bounds = TrayFlyoutPlacement.ComputeLiveBounds(_messageWindow.Handle, TrayIconId, out uint dpi);
            var flyout = new TrayFlyoutWindow(
                _messageWindow,
                _coordinator,
                _hotkeyManager,
                bounds,
                dpi,
                reason =>
                {
                    if (reason == TrayFlyoutCloseReason.Deactivated)
                    {
                        _lastDeactivatedCloseTick = Environment.TickCount64;
                    }
                    _activeFlyout = null;
                });
            _activeFlyout = flyout;
            flyout.ShowInteractive();
        }
        catch
        {
            _activeFlyout = null;
            ShowMinimalWin32FallbackMenu();
        }
    }

    private void CloseActiveFlyout()
    {
        TrayFlyoutWindow? existing = _activeFlyout;
        _activeFlyout = null;
        existing?.Close(TrayFlyoutCloseReason.Explicit);
        existing?.Dispose();
    }

    private void ShowMinimalWin32FallbackMenu()
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            OverlayScene scene = _coordinator.CurrentScene;
            bool visible = (scene.Suppression & SuppressionFlags.ManualHidden) == 0;

            AppendMenuW(hMenu, MF_STRING | (visible ? MF_CHECKED : 0u), (UIntPtr)CmdToggleVisible, "显示灵动词岛");
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdRefreshLyrics, "重新匹配歌词");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdOpenSettings, "打开设置");
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdQuit, "退出");

            if (!GetCursorPos(out StaMessageWindow.POINT pt))
            {
                pt = new StaMessageWindow.POINT { X = 1280, Y = 40 };
            }

            SetForegroundWindow(_messageWindow.Handle);
            int selected = TrackPopupMenuEx(
                hMenu,
                TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                pt.X,
                pt.Y,
                _messageWindow.Handle,
                IntPtr.Zero);
            PostMessageW(_messageWindow.Handle, StaMessageWindow.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            switch (selected)
            {
                case CmdToggleVisible:
                    _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ToggleVisible));
                    break;
                case CmdRefreshLyrics:
                    _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.RefreshLyrics));
                    break;
                case CmdOpenSettings:
                    _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenSettings));
                    break;
                case CmdQuit:
                    _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Quit));
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _messageWindow.TrayMessageReceived -= OnTrayMessageReceived;
        _messageWindow.TaskbarCreated -= OnTaskbarCreated;
        _messageWindow.DisplayMetricsChanged -= OnDisplayMetricsChanged;
        _coordinator.ScenePublished -= OnScenePublished;
        _hotkeyManager.StatusChanged -= OnHotkeyStatusChanged;

        try
        {
            _messageWindow.Invoke(() =>
            {
                CloseActiveFlyout();

                if (_iconAdded && _messageWindow.Handle != IntPtr.Zero)
                {
                    var nid = new NOTIFYICONDATAW
                    {
                        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                        hWnd = _messageWindow.Handle,
                        uID = TrayIconId,
                        szTip = string.Empty,
                        szInfo = string.Empty,
                        szInfoTitle = string.Empty
                    };
                    Shell_NotifyIconW(NIM_DELETE, ref nid);
                    _iconAdded = false;
                }
                return true;
            });
        }
        catch
        {
        }

        _activeIcon.Dispose();
        _dimmedIcon.Dispose();
    }
}
