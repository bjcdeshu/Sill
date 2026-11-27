#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Sill.App.Branding;
using Sill.App.Hotkeys;
using Sill.App.Platform;
using Sill.App.Services;
using Sill.Contracts;

namespace Sill.App.Tray;

public sealed record TrayMenuSnapshot(
    string TooltipText,
    string CurrentSongHeader,
    bool HasActiveSession,
    bool IsPlaying,
    string FlushTabShapeLabel,
    string MicroGapPillShapeLabel,
    string SlideIntoBezelVanishLabel,
    string OpticalDissolveVanishLabel,
    string ToggleVisibleLabel,
    bool IsIslandManuallyVisible,
    string OffsetMenuLabel,
    string RefreshLyricsLabel,
    bool TwoLinesEnabled,
    bool HideTranslation,
    bool HideRomanization,
    SecondLineMode SecondaryMode,
    bool ShowTrackInfoOnly,
    bool LaunchAtLogin);

public static class TrayMenuSnapshotBuilder
{
    public static TrayMenuSnapshot Build(OverlayScene scene, IReadOnlyList<HotkeyBindingStatus> hotkeys)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(hotkeys);

        TrackMetadata? track = scene.Media.Track;
        bool hasTrack = track is not null && !string.IsNullOrWhiteSpace(track.Title);
        bool hasSession = !string.IsNullOrWhiteSpace(scene.Media.SelectedSessionId);
        bool isPlaying = scene.Media.Clock.State == PlayState.Playing;

        string songHeader;
        string tooltip;
        if (hasTrack && track is not null)
        {
            string artist = string.IsNullOrWhiteSpace(track.PrimaryArtist) ? "未知歌手" : track.PrimaryArtist;
            string stateBadge = isPlaying ? "♪" : "⏸";
            songHeader = Truncate($"{stateBadge} {track.Title} — {artist}", 44);
            tooltip = Truncate($"Sill · {track.Title} — {artist}", 120);
        }
        else
        {
            songHeader = "♪ Sill · 等待音乐播放";
            tooltip = "Sill · 底框液态玻璃灵动词岛";
        }

        GlassShape shape = scene.Settings.Appearance.Shape;
        string flushLabel = $"{(shape == GlassShape.FlushBottomTab ? "●" : "○")} 齐底无耳玻璃坞 (A · 默认)";
        string pillLabel = $"{(shape == GlassShape.MicroGapPill ? "●" : "○")} 磁吸微缝胶囊 (B)";

        VanishStyle vanish = scene.Settings.Appearance.Vanish;
        string slideLabel = $"{(vanish == VanishStyle.SlideIntoBezel ? "●" : "○")} 缩回底边隐身";
        string dissolveLabel = $"{(vanish == VanishStyle.OpticalDissolve ? "●" : "○")} 原位雾化渐隐";

        HotkeyBindingStatus? toggleHk = hotkeys.FirstOrDefault(h => h.Command == AppCommandKind.ToggleVisible);
        string toggleSuffix = toggleHk?.FormatTrayLabelSuffix() ?? "Alt+Shift+D";
        string toggleLabel = $"显示灵动词岛 ({toggleSuffix})";

        HotkeyBindingStatus? refreshHk = hotkeys.FirstOrDefault(h => h.Command == AppCommandKind.RefreshLyrics);
        string refreshSuffix = refreshHk?.FormatTrayLabelSuffix() ?? "Alt+Shift+R";
        string refreshLabel = $"重新匹配歌词 ({refreshSuffix})";

        double offsetSeconds = scene.TrackOffsetMs / 1000.0;
        string offsetSign = offsetSeconds > 0 ? "+" : string.Empty;
        string offsetText = scene.TrackOffsetMs == 0
            ? "0.0s"
            : string.Create(CultureInfo.InvariantCulture, $"{offsetSign}{offsetSeconds:0.0}s");
        string offsetMenuLabel = $"歌词时间微调 (当前: {offsetText})";

        return new TrayMenuSnapshot(
            TooltipText: tooltip,
            CurrentSongHeader: songHeader,
            HasActiveSession: hasSession,
            IsPlaying: isPlaying,
            FlushTabShapeLabel: flushLabel,
            MicroGapPillShapeLabel: pillLabel,
            SlideIntoBezelVanishLabel: slideLabel,
            OpticalDissolveVanishLabel: dissolveLabel,
            ToggleVisibleLabel: toggleLabel,
            IsIslandManuallyVisible: (scene.Suppression & SuppressionFlags.ManualHidden) == 0,
            OffsetMenuLabel: offsetMenuLabel,
            RefreshLyricsLabel: refreshLabel,
            TwoLinesEnabled: scene.Settings.Appearance.TwoLines,
            HideTranslation: scene.Settings.Appearance.HideTranslation,
            HideRomanization: scene.Settings.Appearance.HideRomanization,
            SecondaryMode: scene.Settings.Appearance.Secondary,
            ShowTrackInfoOnly: scene.Settings.Appearance.ShowTrackInfoOnly,
            LaunchAtLogin: scene.Settings.Behavior.LaunchAtLogin);
    }

    private static string Truncate(string value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
        {
            return value;
        }
        return string.Concat(value.AsSpan(0, maxChars - 1), "…");
    }
}

/// <summary>
/// Win32 Shell_NotifyIconW System Tray controller with StartAllBack/Explorer TaskbarCreated recovery
/// and a clean dark WinShun-styled Chinese management context menu.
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
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUNDSMALL = 3;

    private const uint TrayIconId = 1;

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out StaMessageWindow.POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    private readonly StaMessageWindow _messageWindow;
    private readonly SceneCoordinator _coordinator;
    private readonly GlobalHotkeyManager _hotkeyManager;
    private readonly SafeIconHandle _activeIcon;
    private readonly SafeIconHandle _dimmedIcon;
    private readonly Font _menuRegularFont;
    private readonly Font _menuBoldFont;
    private readonly DarkWinShunMenuRenderer _menuRenderer = new();

    private ContextMenuStrip? _activeMenu;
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

        int iconSize = Math.Clamp(GetSystemMetrics(SM_CXSMICON), 16, 64);
        _activeIcon = SillVectorIconFactory.CreateTrayIcon(iconSize, dimmed: false);
        _dimmedIcon = SillVectorIconFactory.CreateTrayIcon(iconSize, dimmed: true);
        _menuRegularFont = new Font("Microsoft YaHei UI", 9.25f, FontStyle.Regular, GraphicsUnit.Point);
        _menuBoldFont = new Font("Microsoft YaHei UI", 9.25f, FontStyle.Bold, GraphicsUnit.Point);

        _messageWindow.TrayMessageReceived += OnTrayMessageReceived;
        _messageWindow.TaskbarCreated += OnTaskbarCreated;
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

    private void OnTaskbarCreated()
    {
        if (_disposed)
        {
            return;
        }
        _iconAdded = false;
        AddOrModifyTrayIcon(forceReAdd: true);
    }

    private void OnScenePublished(OverlayScene _)
    {
        if (_disposed)
        {
            return;
        }
        _messageWindow.Post(() => AddOrModifyTrayIcon(forceReAdd: false));
    }

    private void OnHotkeyStatusChanged(IReadOnlyList<HotkeyBindingStatus> _)
    {
        if (_disposed)
        {
            return;
        }
        _messageWindow.Post(() => AddOrModifyTrayIcon(forceReAdd: false));
    }

    private void AddOrModifyTrayIcon(bool forceReAdd)
    {
        if (_disposed || _messageWindow.Handle == IntPtr.Zero)
        {
            return;
        }

        OverlayScene scene = _coordinator.CurrentScene;
        IReadOnlyList<HotkeyBindingStatus> hotkeys = _hotkeyManager.GetStatuses();
        TrayMenuSnapshot snap = TrayMenuSnapshotBuilder.Build(scene, hotkeys);

        bool dimmed = !snap.IsIslandManuallyVisible;
        if (!forceReAdd && _iconAdded && dimmed == _lastDimmedState && string.Equals(snap.TooltipText, _lastTooltip, StringComparison.Ordinal))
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
            szTip = snap.TooltipText,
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
        _lastTooltip = snap.TooltipText;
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
            case WM_RBUTTONUP:
            case WM_CONTEXTMENU:
                ShowDarkTrayMenu();
                break;

            case WM_LBUTTONDBLCLK:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenSettings));
                break;

            case WM_MBUTTONUP:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.PlayPause));
                break;

            case WM_LBUTTONUP:
                ShowDarkTrayMenu();
                break;
        }
    }

    private void ShowDarkTrayMenu()
    {
        if (_disposed)
        {
            return;
        }

        _activeMenu?.Dispose();
        _activeMenu = BuildDarkContextMenu();

        if (!GetCursorPos(out StaMessageWindow.POINT pt))
        {
            pt = new StaMessageWindow.POINT { X = 1280, Y = 1400 };
        }

        // Standard Win32 Shell_NotifyIconW menu dismissal pattern
        SetForegroundWindow(_messageWindow.Handle);
        _activeMenu.Show(new Point(pt.X, pt.Y), ToolStripDropDownDirection.AboveLeft);
        PostMessageW(_messageWindow.Handle, StaMessageWindow.WM_NULL, IntPtr.Zero, IntPtr.Zero);
    }

    private ContextMenuStrip BuildDarkContextMenu()
    {
        OverlayScene scene = _coordinator.CurrentScene;
        IReadOnlyList<HotkeyBindingStatus> hotkeys = _hotkeyManager.GetStatuses();
        TrayMenuSnapshot snap = TrayMenuSnapshotBuilder.Build(scene, hotkeys);

        var menu = new ContextMenuStrip
        {
            Renderer = _menuRenderer,
            ShowImageMargin = true,
            ShowCheckMargin = true,
            Font = _menuRegularFont,
            BackColor = Color.FromArgb(0x20, 0x20, 0x20),
            ForeColor = Color.FromArgb(0xF2, 0xF2, 0xF5),
            Padding = new Padding(4, 6, 4, 6)
        };
        ApplyDarkDwmChromeOnOpen(menu);

        // 1. Current Song Header
        var songItem = new ToolStripMenuItem(snap.CurrentSongHeader)
        {
            Font = _menuBoldFont,
            Enabled = snap.HasActiveSession
        };
        songItem.Click += (_, _) => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenLyricSearch));
        menu.Items.Add(songItem);

        // Transport Controls: ⏮ 上一首 / ⏯ 播放·暂停 / ⏭ 下一首
        var prevItem = CreateActionItem("⏮ 上一首", () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Previous)));
        prevItem.Enabled = snap.HasActiveSession;
        var playPauseItem = CreateActionItem(
            snap.IsPlaying ? "⏯ 播放·暂停 (播放中)" : "⏯ 播放·暂停",
            () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.PlayPause)));
        playPauseItem.Enabled = snap.HasActiveSession;
        var nextItem = CreateActionItem("⏭ 下一首", () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Next)));
        nextItem.Enabled = snap.HasActiveSession;

        menu.Items.Add(prevItem);
        menu.Items.Add(playPauseItem);
        menu.Items.Add(nextItem);
        menu.Items.Add(new ToolStripSeparator());

        // 2. 形态一键切换 (Candidate A vs Candidate B; NO Candidate C!)
        menu.Items.Add(CreateActionItem(snap.FlushTabShapeLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Shape = GlassShape.FlushBottomTab }
            })));
        menu.Items.Add(CreateActionItem(snap.MicroGapPillShapeLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Shape = GlassShape.MicroGapPill }
            })));

        menu.Items.Add(new ToolStripSeparator());

        // 3. 悬停动效切换 (SlideIntoBezel vs OpticalDissolve)
        menu.Items.Add(CreateActionItem(snap.SlideIntoBezelVanishLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Vanish = VanishStyle.SlideIntoBezel }
            })));
        menu.Items.Add(CreateActionItem(snap.OpticalDissolveVanishLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Vanish = VanishStyle.OpticalDissolve }
            })));

        menu.Items.Add(new ToolStripSeparator());

        // 4. Quick Toggles & Submenus
        var toggleVisibleItem = CreateActionItem(snap.ToggleVisibleLabel, () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ToggleVisible)));
        toggleVisibleItem.Checked = snap.IsIslandManuallyVisible;
        menu.Items.Add(toggleVisibleItem);

        // 双行/翻译显示 submenu
        var linesSubmenu = new ToolStripMenuItem("双行/翻译显示");
        ApplyDarkDwmChromeOnOpen(linesSubmenu.DropDown);
        linesSubmenu.DropDown.Renderer = _menuRenderer;

        var singleLineItem = CreateActionItem(
            $"{(!snap.TwoLinesEnabled ? "●" : "○")} 单行极简显示 (默认)",
            () => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { TwoLines = false, Secondary = SecondLineMode.None }
            }));
        var twoLineTransItem = CreateActionItem(
            $"{(snap.TwoLinesEnabled && !snap.HideTranslation && snap.SecondaryMode == SecondLineMode.Translation ? "●" : "○")} 双行 · 显示中文翻译",
            () => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with
                {
                    TwoLines = true,
                    HideTranslation = false,
                    Secondary = SecondLineMode.Translation
                }
            }));
        var twoLineRomaItem = CreateActionItem(
            $"{(snap.TwoLinesEnabled && !snap.HideRomanization && snap.SecondaryMode == SecondLineMode.Romanization ? "●" : "○")} 双行 · 显示罗马音/音译",
            () => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with
                {
                    TwoLines = true,
                    HideRomanization = false,
                    Secondary = SecondLineMode.Romanization
                }
            }));
        var twoLineNextItem = CreateActionItem(
            $"{(snap.TwoLinesEnabled && snap.SecondaryMode == SecondLineMode.NextLyricLine ? "●" : "○")} 双行 · 预显下一句原词",
            () => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with
                {
                    TwoLines = true,
                    Secondary = SecondLineMode.NextLyricLine
                }
            }));
        var hideTransToggle = CreateActionItem("隐藏翻译和音译", () =>
            _ = _coordinator.UpdateSettingsAsync(s =>
            {
                bool nextHide = !s.Appearance.HideTranslation;
                return s with
                {
                    Appearance = s.Appearance with
                    {
                        HideTranslation = nextHide,
                        HideRomanization = nextHide
                    }
                };
            }));
        hideTransToggle.Checked = snap.HideTranslation && snap.HideRomanization;

        var trackOnlyToggle = CreateActionItem("仅显示歌曲信息", () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { ShowTrackInfoOnly = !s.Appearance.ShowTrackInfoOnly }
            }));
        trackOnlyToggle.Checked = snap.ShowTrackInfoOnly;

        linesSubmenu.DropDownItems.Add(singleLineItem);
        linesSubmenu.DropDownItems.Add(twoLineTransItem);
        linesSubmenu.DropDownItems.Add(twoLineRomaItem);
        linesSubmenu.DropDownItems.Add(twoLineNextItem);
        linesSubmenu.DropDownItems.Add(new ToolStripSeparator());
        linesSubmenu.DropDownItems.Add(hideTransToggle);
        linesSubmenu.DropDownItems.Add(trackOnlyToggle);
        menu.Items.Add(linesSubmenu);

        // 歌词时间微调 (-0.5s / -0.1s / 重置 / +0.1s / +0.5s)
        var offsetSubmenu = new ToolStripMenuItem(snap.OffsetMenuLabel);
        ApplyDarkDwmChromeOnOpen(offsetSubmenu.DropDown);
        offsetSubmenu.DropDown.Renderer = _menuRenderer;
        offsetSubmenu.DropDownItems.Add(CreateActionItem("-0.5s (提前半秒)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetMinus500))));
        offsetSubmenu.DropDownItems.Add(CreateActionItem("-0.1s (微幅提前)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetMinus100))));
        offsetSubmenu.DropDownItems.Add(CreateActionItem("重置偏移 (0.0s)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetReset))));
        offsetSubmenu.DropDownItems.Add(CreateActionItem("+0.1s (微幅延后)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus100))));
        offsetSubmenu.DropDownItems.Add(CreateActionItem("+0.5s (延后半秒)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus500))));
        menu.Items.Add(offsetSubmenu);

        // 重新匹配歌词 / 手动搜词
        menu.Items.Add(CreateActionItem(snap.RefreshLyricsLabel, () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.RefreshLyrics))));
        menu.Items.Add(CreateActionItem("手动搜词与绑定...", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenLyricSearch))));
        menu.Items.Add(CreateActionItem("从 Lyricify Fusion 导入习惯与缓存", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ImportLyricifyBaseline))));

        var startupItem = CreateActionItem("开机自动启动", () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Behavior = s.Behavior with { LaunchAtLogin = !s.Behavior.LaunchAtLogin }
            }));
        startupItem.Checked = snap.LaunchAtLogin;
        menu.Items.Add(startupItem);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(CreateActionItem("打开 Sill 设置...", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenSettings))));
        menu.Items.Add(CreateActionItem("退出 Sill", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Quit))));

        return menu;
    }

    private static ToolStripMenuItem CreateActionItem(string text, Action onClick)
    {
        var item = new ToolStripMenuItem(text)
        {
            Padding = new Padding(4, 3, 4, 3)
        };
        item.Click += (_, _) => onClick();
        return item;
    }

    private static void ApplyDarkDwmChromeOnOpen(ToolStripDropDown dropDown)
    {
        dropDown.Opened += (_, _) =>
        {
            IntPtr hwnd = dropDown.Handle;
            if (hwnd != IntPtr.Zero)
            {
                int dark = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                int corner = DWMWCP_ROUNDSMALL;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            }
        };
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
        _coordinator.ScenePublished -= OnScenePublished;
        _hotkeyManager.StatusChanged -= OnHotkeyStatusChanged;

        try
        {
            _messageWindow.Invoke(() =>
            {
                _activeMenu?.Dispose();
                _activeMenu = null;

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

        _menuRegularFont.Dispose();
        _menuBoldFont.Dispose();
        _activeIcon.Dispose();
        _dimmedIcon.Dispose();
    }
}
