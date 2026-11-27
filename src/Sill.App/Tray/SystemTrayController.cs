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
    IslandDockMode DockMode,
    string DockMenuLabel,
    string DockBottomLabel,
    string DockTopLabel,
    string DockFloatingLabel,
    bool FloatingLocked,
    bool FloatingControlsEnabled,
    bool CanResetFloating,
    bool ShapeVanishSelectable,
    string FlushTabShapeLabel,
    string MicroGapPillShapeLabel,
    string SlideIntoBezelVanishLabel,
    string OpticalDissolveVanishLabel,
    int ScalePercent,
    string ScaleMenuLabel,
    IReadOnlyList<(int Percent, string Label)> ScalePresets,
    string? CustomScaleLabel,
    int GlassOpacityPercent,
    string GlassOpacityMenuLabel,
    IReadOnlyList<(int Percent, string Label)> GlassOpacityPresets,
    bool GlassBlurEnabled,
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
    private static readonly (int Percent, string Suffix)[] ScaleTiers =
    {
        (90, "90% 紧凑"),
        (100, "100% 标准（默认）"),
        (110, "110% 适中"),
        (120, "120% 舒展"),
        (135, "135% 醒目"),
        (150, "150% 大号")
    };

    private static readonly (int Percent, string Suffix)[] OpacityTiers =
    {
        (20, "20% 冰晶"),
        (35, "35% 轻透"),
        (54, "54% 默认"),
        (78, "78% 深邃"),
        (100, "100% 纯黑")
    };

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
            tooltip = "Sill · 液态玻璃灵动词岛";
        }

        AppearanceSettings app = scene.Settings.Appearance;
        IslandDockMode dockMode = app.DockMode;
        string dockShort = dockMode switch
        {
            IslandDockMode.Top => "上吸附",
            IslandDockMode.Floating => "自由药丸",
            _ => "下吸附"
        };
        string dockMenuLabel = $"停靠模式 ({dockShort})";
        string dockBottomLabel = $"{(dockMode == IslandDockMode.Bottom ? "●" : "○")} 下吸附（默认）";
        string dockTopLabel = $"{(dockMode == IslandDockMode.Top ? "●" : "○")} 上吸附";
        string dockFloatingLabel = $"{(dockMode == IslandDockMode.Floating ? "●" : "○")} 自由灵动药丸（可拖拽）";

        bool isFloating = dockMode == IslandDockMode.Floating;
        bool canResetFloating = isFloating;

        GlassShape shape = app.Shape;
        string flushLabel = $"{(shape == GlassShape.FlushBottomTab ? "●" : "○")} 齐边无耳玻璃坞 (A · 默认)";
        string pillLabel = $"{(shape == GlassShape.MicroGapPill ? "●" : "○")} 磁吸微缝胶囊 (B)";

        VanishStyle vanish = app.Vanish;
        string slideLabel = $"{(vanish == VanishStyle.SlideIntoBezel ? "●" : "○")} 缩回边框";
        string dissolveLabel = $"{(vanish == VanishStyle.OpticalDissolve ? "●" : "○")} 雾化渐隐";

        int scalePct = Math.Clamp(app.ScalePercent, 85, 160);
        string scaleMenuLabel = $"缩放比例 ({scalePct}%)";
        bool matchedScalePreset = false;
        var scalePresets = new List<(int Percent, string Label)>(ScaleTiers.Length);
        foreach ((int p, string suffix) in ScaleTiers)
        {
            bool active = scalePct == p;
            if (active) matchedScalePreset = true;
            scalePresets.Add((p, $"{(active ? "●" : "○")} {suffix}"));
        }
        string? customScaleLabel = matchedScalePreset ? null : $"● 自定义 ({scalePct}%)…";

        int opacityPct = Math.Clamp((int)Math.Round(((app.GlassTintArgb >> 24) & 0xFFu) * 100.0 / 255.0), 0, 100);
        string opacityMenuLabel = $"背景不透明度 ({opacityPct}%)";
        var opacityPresets = new List<(int Percent, string Label)>(OpacityTiers.Length);
        foreach ((int p, string suffix) in OpacityTiers)
        {
            bool active = opacityPct == p;
            opacityPresets.Add((p, $"{(active ? "●" : "○")} {suffix}"));
        }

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
            DockMode: dockMode,
            DockMenuLabel: dockMenuLabel,
            DockBottomLabel: dockBottomLabel,
            DockTopLabel: dockTopLabel,
            DockFloatingLabel: dockFloatingLabel,
            FloatingLocked: app.FloatingLocked,
            FloatingControlsEnabled: isFloating,
            CanResetFloating: canResetFloating,
            ShapeVanishSelectable: !isFloating,
            FlushTabShapeLabel: flushLabel,
            MicroGapPillShapeLabel: pillLabel,
            SlideIntoBezelVanishLabel: slideLabel,
            OpticalDissolveVanishLabel: dissolveLabel,
            ScalePercent: scalePct,
            ScaleMenuLabel: scaleMenuLabel,
            ScalePresets: scalePresets,
            CustomScaleLabel: customScaleLabel,
            GlassOpacityPercent: opacityPct,
            GlassOpacityMenuLabel: opacityMenuLabel,
            GlassOpacityPresets: opacityPresets,
            GlassBlurEnabled: app.GlassBlurEnabled,
            ToggleVisibleLabel: toggleLabel,
            IsIslandManuallyVisible: (scene.Suppression & SuppressionFlags.ManualHidden) == 0,
            OffsetMenuLabel: offsetMenuLabel,
            RefreshLyricsLabel: refreshLabel,
            TwoLinesEnabled: app.TwoLines,
            HideTranslation: app.HideTranslation,
            HideRomanization: app.HideRomanization,
            SecondaryMode: app.Secondary,
            ShowTrackInfoOnly: app.ShowTrackInfoOnly,
            LaunchAtLogin: scene.Settings.Behavior.LaunchAtLogin);
    }

    public static uint BuildGlassTintWithPercent(uint currentArgb, int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        uint alpha = (uint)Math.Clamp((int)Math.Round(clamped * 255.0 / 100.0), 0, 255);
        uint rgb = currentArgb == 0 ? 0x0016161Au : (currentArgb & 0x00FFFFFFu);
        if (alpha == 0 && rgb == 0)
        {
            rgb = 0x0016161Au;
        }
        return (alpha << 24) | rgb;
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
/// and a clean dark WinShun-styled Chinese management context menu (pure System.Drawing, zero WPF load).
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
            BackColor = Color.FromArgb(0x1E, 0x1E, 0x24),
            ForeColor = Color.FromArgb(0xF2, 0xF2, 0xF5),
            Padding = new Padding(4, 6, 4, 6)
        };
        ApplyDarkDwmChromeOnOpen(menu);

        // 1. Current Song Header & Transport Controls
        var songItem = new ToolStripMenuItem(snap.CurrentSongHeader)
        {
            Font = _menuBoldFont,
            Enabled = snap.HasActiveSession
        };
        songItem.Click += (_, _) => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenLyricSearch));
        menu.Items.Add(songItem);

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

        // 2. Visibility Toggle
        var toggleVisibleItem = CreateActionItem(snap.ToggleVisibleLabel, () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ToggleVisible)));
        toggleVisibleItem.Checked = snap.IsIslandManuallyVisible;
        menu.Items.Add(toggleVisibleItem);

        // 3. 停靠模式 Submenu (Tri-Mode Bottom / Top / Floating + Lock & Reset)
        var dockSubmenu = CreateSubmenu(snap.DockMenuLabel);
        dockSubmenu.DropDownItems.Add(CreateActionItem(snap.DockBottomLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { DockMode = IslandDockMode.Bottom }
            })));
        dockSubmenu.DropDownItems.Add(CreateActionItem(snap.DockTopLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { DockMode = IslandDockMode.Top }
            })));
        dockSubmenu.DropDownItems.Add(CreateActionItem(snap.DockFloatingLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { DockMode = IslandDockMode.Floating }
            })));
        dockSubmenu.DropDownItems.Add(new ToolStripSeparator());

        var lockFloatingItem = CreateActionItem("锁定自由药丸位置", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ToggleFloatingLock)));
        lockFloatingItem.Checked = snap.FloatingLocked;
        lockFloatingItem.Enabled = snap.FloatingControlsEnabled;
        dockSubmenu.DropDownItems.Add(lockFloatingItem);

        var resetFloatingItem = CreateActionItem("重置自由药丸位置", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ResetFloatingPosition)));
        resetFloatingItem.Enabled = snap.CanResetFloating;
        dockSubmenu.DropDownItems.Add(resetFloatingItem);
        menu.Items.Add(dockSubmenu);

        // 4. 形态与闪避 Submenu
        var shapeSubmenu = CreateSubmenu("形态与闪避");
        if (!snap.ShapeVanishSelectable)
        {
            var forcedCaption = new ToolStripMenuItem("自由药丸固定为全胶囊 · 雾化渐隐") { Enabled = false };
            shapeSubmenu.DropDownItems.Add(forcedCaption);
            shapeSubmenu.DropDownItems.Add(new ToolStripSeparator());
        }

        var flushItem = CreateActionItem(snap.FlushTabShapeLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Shape = GlassShape.FlushBottomTab }
            }));
        flushItem.Enabled = snap.ShapeVanishSelectable;
        var microGapItem = CreateActionItem(snap.MicroGapPillShapeLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Shape = GlassShape.MicroGapPill }
            }));
        microGapItem.Enabled = snap.ShapeVanishSelectable;

        var slideItem = CreateActionItem(snap.SlideIntoBezelVanishLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Vanish = VanishStyle.SlideIntoBezel }
            }));
        slideItem.Enabled = snap.ShapeVanishSelectable;
        var dissolveItem = CreateActionItem(snap.OpticalDissolveVanishLabel, () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Vanish = VanishStyle.OpticalDissolve }
            }));
        dissolveItem.Enabled = snap.ShapeVanishSelectable;

        shapeSubmenu.DropDownItems.Add(flushItem);
        shapeSubmenu.DropDownItems.Add(microGapItem);
        shapeSubmenu.DropDownItems.Add(new ToolStripSeparator());
        shapeSubmenu.DropDownItems.Add(slideItem);
        shapeSubmenu.DropDownItems.Add(dissolveItem);
        menu.Items.Add(shapeSubmenu);

        // 5. 缩放比例 Submenu (90% .. 150%)
        var scaleSubmenu = CreateSubmenu(snap.ScaleMenuLabel);
        if (snap.CustomScaleLabel is not null)
        {
            scaleSubmenu.DropDownItems.Add(CreateActionItem(snap.CustomScaleLabel, () =>
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenSettings))));
            scaleSubmenu.DropDownItems.Add(new ToolStripSeparator());
        }
        foreach ((int pct, string label) in snap.ScalePresets)
        {
            int capturedPct = pct;
            scaleSubmenu.DropDownItems.Add(CreateActionItem(label, () =>
                _ = _coordinator.UpdateSettingsAsync(s => s with
                {
                    Appearance = s.Appearance with { ScalePercent = capturedPct }
                })));
        }
        menu.Items.Add(scaleSubmenu);

        // 6. 背景不透明度 Submenu (#61: 20% / 35% / 54% 默认 / 78% / 100% 纯黑 + 毛玻璃模糊开关)
        var opacitySubmenu = CreateSubmenu(snap.GlassOpacityMenuLabel);
        foreach ((int pct, string label) in snap.GlassOpacityPresets)
        {
            int capturedPct = pct;
            opacitySubmenu.DropDownItems.Add(CreateActionItem(label, () =>
                _ = _coordinator.UpdateSettingsAsync(s => s with
                {
                    Appearance = s.Appearance with
                    {
                        GlassTintArgb = TrayMenuSnapshotBuilder.BuildGlassTintWithPercent(s.Appearance.GlassTintArgb, capturedPct)
                    }
                })));
        }
        opacitySubmenu.DropDownItems.Add(new ToolStripSeparator());
        var blurItem = CreateActionItem("液态毛玻璃模糊 (Acrylic)", () =>
            _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { GlassBlurEnabled = !s.Appearance.GlassBlurEnabled }
            }));
        blurItem.Checked = snap.GlassBlurEnabled;
        opacitySubmenu.DropDownItems.Add(blurItem);
        menu.Items.Add(opacitySubmenu);

        // 7. 双行/翻译显示 Submenu
        var linesSubmenu = CreateSubmenu("双行/翻译显示");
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

        menu.Items.Add(new ToolStripSeparator());

        // 8. 歌词时间微调 / 重新匹配 / 手动搜词
        var offsetSubmenu = CreateSubmenu(snap.OffsetMenuLabel);
        offsetSubmenu.DropDownItems.Add(CreateActionItem("-0.5s (-500ms)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetMinus500))));
        offsetSubmenu.DropDownItems.Add(CreateActionItem("-0.1s (-100ms)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetMinus100))));
        offsetSubmenu.DropDownItems.Add(CreateActionItem("重置偏移 (0.0s)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetReset))));
        offsetSubmenu.DropDownItems.Add(CreateActionItem("+0.1s (+100ms)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus100))));
        offsetSubmenu.DropDownItems.Add(CreateActionItem("+0.5s (+500ms)", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus500))));
        menu.Items.Add(offsetSubmenu);

        menu.Items.Add(CreateActionItem(snap.RefreshLyricsLabel, () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.RefreshLyrics))));
        menu.Items.Add(CreateActionItem("手动搜词与绑定...", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenLyricSearch))));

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

    private ToolStripMenuItem CreateSubmenu(string text)
    {
        var item = new ToolStripMenuItem(text)
        {
            Padding = new Padding(4, 3, 4, 3)
        };
        ApplyDarkDwmChromeOnOpen(item.DropDown);
        item.DropDown.Renderer = _menuRenderer;
        item.DropDown.BackColor = Color.FromArgb(0x1E, 0x1E, 0x24);
        item.DropDown.ForeColor = Color.FromArgb(0xF2, 0xF2, 0xF5);
        return item;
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
