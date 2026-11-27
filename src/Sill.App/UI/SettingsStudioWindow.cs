#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using Sill.App.Branding;
using Sill.App.Hotkeys;
using Sill.App.Services;
using Sill.Contracts;

using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfPoint = System.Windows.Point;
using WpfButton = System.Windows.Controls.Button;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfComboBox = System.Windows.Controls.ComboBox;

namespace Sill.App.UI;

/// <summary>
/// WinShun-aligned dark neutral tokens (#202020 window, #2C2C2C cards, 10px radius,
/// 1px rgba(255,255,255,0.12) borders, #38383E segmented active pills).
/// </summary>
public static class WinShunStudioTokens
{
    public static readonly WpfColor WindowBackgroundColor = WpfColor.FromRgb(0x20, 0x20, 0x20);
    public static readonly WpfColor CardSurfaceColor = WpfColor.FromRgb(0x2C, 0x2C, 0x2C);
    public static readonly WpfColor CardBorderColor = WpfColor.FromArgb(0x1F, 0xFF, 0xFF, 0xFF); // ~0.12 alpha
    public static readonly WpfColor PillTrackColor = WpfColor.FromRgb(0x19, 0x19, 0x1C);
    public static readonly WpfColor PillActiveColor = WpfColor.FromRgb(0x38, 0x38, 0x3E);
    public static readonly WpfColor PillActiveBorderColor = WpfColor.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor PrimaryTextColor = WpfColor.FromRgb(0xF2, 0xF2, 0xF5);
    public static readonly WpfColor SecondaryTextColor = WpfColor.FromRgb(0xA3, 0xA3, 0xAA);
    public static readonly WpfColor AccentCyanColor = WpfColor.FromRgb(0x7D, 0xD3, 0xFC);
    public static readonly double CardCornerRadiusDip = 10.0;
}

public sealed class SettingsStudioWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    private static readonly WpfFontFamily UiFont = new("Segoe UI Variable Text, Microsoft YaHei UI");

    private readonly SolidColorBrush _bgBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.WindowBackgroundColor));
    private readonly SolidColorBrush _cardBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.CardSurfaceColor));
    private readonly SolidColorBrush _borderBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.CardBorderColor));
    private readonly SolidColorBrush _pillTrackBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.PillTrackColor));
    private readonly SolidColorBrush _pillActiveBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.PillActiveColor));
    private readonly SolidColorBrush _pillActiveBorderBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.PillActiveBorderColor));
    private readonly SolidColorBrush _primaryTextBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.PrimaryTextColor));
    private readonly SolidColorBrush _secondaryTextBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.SecondaryTextColor));
    private readonly SolidColorBrush _accentBrush = Freeze(new SolidColorBrush(WinShunStudioTokens.AccentCyanColor));

    private readonly SceneCoordinator _coordinator;
    private readonly GlobalHotkeyManager _hotkeyManager;

    private readonly WpfButton[] _navPillButtons = new WpfButton[4];
    private readonly UIElement[] _tabPages = new UIElement[4];
    private StudioInitialTab _selectedTab;

    // Live reactive UI elements
    private TextBlock? _hotkeyStatusSummaryText;
    private TextBlock? _importResultText;
    private TextBlock? _currentTrackBannerText;
    private TextBlock? _trackOffsetValueText;
    private WpfTextBox? _searchQueryBox;
    private StackPanel? _searchCandidatesPanel;
    private TextBlock? _searchStatusText;
    private CancellationTokenSource? _searchCts;
    private bool _bindingsDisposed;

    public SettingsStudioWindow(
        SceneCoordinator coordinator,
        GlobalHotkeyManager hotkeyManager,
        StudioInitialTab initialTab)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _hotkeyManager = hotkeyManager ?? throw new ArgumentNullException(nameof(hotkeyManager));

        Title = "Sill 设置与词库工作台";
        Width = 680;
        Height = 610;
        MinWidth = 580;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = _bgBrush;
        Foreground = _primaryTextBrush;
        FontFamily = UiFont;
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Icon = CreateFrozenWindowIcon();

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 42,
            CornerRadius = new CornerRadius(10),
            GlassFrameThickness = new Thickness(1),
            ResizeBorderThickness = new Thickness(6),
            UseAeroCaptionButtons = false
        });

        Content = BuildRootVisualTree();
        SelectTab(initialTab);

        SourceInitialized += OnWindowSourceInitialized;
        _coordinator.ScenePublished += OnCoordinatorScenePublished;
        _coordinator.LyricifyImported += OnCoordinatorLyricifyImported;
        _hotkeyManager.StatusChanged += OnHotkeyStatusChanged;

        RefreshDynamicLabels(_coordinator.CurrentScene, _hotkeyManager.GetStatuses());
    }

    public void SelectTab(StudioInitialTab tab)
    {
        _selectedTab = tab;
        int targetIdx = (int)tab;
        for (int i = 0; i < _tabPages.Length; i++)
        {
            bool active = i == targetIdx;
            _tabPages[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            StyleSegmentedButton(_navPillButtons[i], active);
        }

        if (tab == StudioInitialTab.LyricSearch && _searchQueryBox is not null)
        {
            TrackMetadata? track = _coordinator.CurrentScene.Media.Track;
            if (track is not null && string.IsNullOrWhiteSpace(_searchQueryBox.Text))
            {
                _searchQueryBox.Text = $"{track.Title} {track.PrimaryArtist}".Trim();
            }
        }
    }

    public void DisposeBindings()
    {
        if (_bindingsDisposed)
        {
            return;
        }
        _bindingsDisposed = true;

        SourceInitialized -= OnWindowSourceInitialized;
        _coordinator.ScenePublished -= OnCoordinatorScenePublished;
        _coordinator.LyricifyImported -= OnCoordinatorLyricifyImported;
        _hotkeyManager.StatusChanged -= OnHotkeyStatusChanged;

        if (_searchCts is not null)
        {
            try { _searchCts.Cancel(); } catch { }
            _searchCts.Dispose();
            _searchCts = null;
        }
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }
    }

    private void OnCoordinatorScenePublished(OverlayScene scene)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_bindingsDisposed)
            {
                RefreshDynamicLabels(scene, _hotkeyManager.GetStatuses());
            }
        }));
    }

    private void OnHotkeyStatusChanged(IReadOnlyList<HotkeyBindingStatus> statuses)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_bindingsDisposed)
            {
                RefreshDynamicLabels(_coordinator.CurrentScene, statuses);
            }
        }));
    }

    private void OnCoordinatorLyricifyImported(LyricifyImportOutcome outcome)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_bindingsDisposed && _importResultText is not null)
            {
                _importResultText.Text = outcome.Message;
            }
        }));
    }

    private UIElement BuildRootVisualTree()
    {
        var outerBorder = new Border
        {
            Background = _bgBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10)
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Row 0: Custom Dark Title Bar
        var titleGrid = new Grid { Margin = new Thickness(16, 0, 10, 0) };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleStack.Children.Add(new TextBlock
        {
            Text = "Sill",
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Foreground = _primaryTextBrush,
            Margin = new Thickness(0, 0, 8, 0)
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "底框液态玻璃灵动词岛 · 设置工作台",
            FontSize = 12,
            Foreground = _secondaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(titleStack, 0);
        titleGrid.Children.Add(titleStack);

        var closeBtn = CreateActionPillButton("✕", () => Close(), width: 32);
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        Grid.SetColumn(closeBtn, 1);
        titleGrid.Children.Add(closeBtn);

        Grid.SetRow(titleGrid, 0);
        rootGrid.Children.Add(titleGrid);

        // Row 1: Top Segmented Pill Navigation Bar
        var navTrack = new Border
        {
            Background = _pillTrackBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3),
            Margin = new Thickness(18, 4, 18, 10)
        };
        var navUniform = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Columns = 4 };
        string[] navTitles = { "外观与光学", "交互与守护", "音源与热键", "手动搜词与微调" };
        for (int i = 0; i < 4; i++)
        {
            StudioInitialTab tab = (StudioInitialTab)i;
            var btn = CreateBasePillButton(navTitles[i], () => SelectTab(tab));
            _navPillButtons[i] = btn;
            navUniform.Children.Add(btn);
        }
        navTrack.Child = navUniform;
        Grid.SetRow(navTrack, 1);
        rootGrid.Children.Add(navTrack);

        // Row 2: Scrollable Content Host
        var scrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(18, 2, 18, 18)
        };

        var pagesHost = new Grid();
        _tabPages[0] = BuildAppearancePage();
        _tabPages[1] = BuildBehaviorPage();
        _tabPages[2] = BuildSourcesAndHotkeysPage();
        _tabPages[3] = BuildLyricSearchPage();
        foreach (UIElement page in _tabPages)
        {
            pagesHost.Children.Add(page);
        }

        scrollViewer.Content = pagesHost;
        Grid.SetRow(scrollViewer, 2);
        rootGrid.Children.Add(scrollViewer);

        outerBorder.Child = rootGrid;
        return outerBorder;
    }

    private UIElement BuildAppearancePage()
    {
        AppSettings initial = _coordinator.CurrentScene.Settings;
        var stack = new StackPanel();

        // Card 1: Bottom Glass Silhouette (A & B ONLY)
        stack.Children.Add(CreateSectionCard(
            "底框液态玻璃形态 (WinShun Liquid Glass)",
            "选择紧贴屏幕物理底边的无耳玻璃坞，或带 1px 底沿微光锚线的磁吸微缝胶囊",
            BuildSegmentedChoiceRow(
                new (string Label, GlassShape Value)[]
                {
                    ("齐底无耳玻璃坞 (A · 默认)", GlassShape.FlushBottomTab),
                    ("磁吸微缝胶囊 (B)", GlassShape.MicroGapPill)
                },
                initial.Appearance.Shape,
                val => _ = _coordinator.UpdateSettingsAsync(s => s with
                {
                    Appearance = s.Appearance with { Shape = val }
                }))));

        // Card 2: Hover Vanish Animation
        stack.Children.Add(CreateSectionCard(
            "鼠标移入避让动效 (0.0ms 物理直穿)",
            "词岛视觉层永久保持跨进程点击/滚轮直穿，移入时同步触发退避动画",
            BuildSegmentedChoiceRow(
                new (string Label, VanishStyle Value)[]
                {
                    ("向下缩回底边隐身 (默认)", VanishStyle.SlideIntoBezel),
                    ("原位雾化渐隐", VanishStyle.OpticalDissolve)
                },
                initial.Appearance.Vanish,
                val => _ = _coordinator.UpdateSettingsAsync(s => s with
                {
                    Appearance = s.Appearance with { Vanish = val }
                }))));

        // Card 3: Scale & Width
        var scaleBody = new StackPanel();
        scaleBody.Children.Add(BuildSegmentedChoiceRow(
            new (string Label, int Value)[]
            {
                ("90% 紧凑", 90),
                ("100% 标准 (默认)", 100),
                ("110% 适中", 110),
                ("120% 舒展", 120),
                ("135% 醒目", 135),
                ("150% 大号", 150)
            },
            initial.Appearance.ScalePercent,
            val => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { ScalePercent = val }
            })));

        scaleBody.Children.Add(CreateToggleRow(
            "启用 240Hz 逐字卡拉OK扫词、微浮与柔光",
            initial.Appearance.KaraokeEnabled,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with
                {
                    KaraokeEnabled = on,
                    KaraokeFloat = on,
                    KaraokeWordShine = on
                }
            })));

        scaleBody.Children.Add(CreateToggleRow(
            "左侧显示圆角专辑封面",
            initial.Appearance.ShowCoverArt,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { ShowCoverArt = on }
            })));

        scaleBody.Children.Add(CreateToggleRow(
            "右侧显示 5 柱封面取色实时音频频谱",
            initial.Appearance.ShowSpectrum,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { ShowSpectrum = on }
            })));

        scaleBody.Children.Add(CreateToggleRow(
            "隐藏翻译和音译 (保持纯粹单行原词)",
            initial.Appearance.HideTranslation && initial.Appearance.HideRomanization,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with
                {
                    HideTranslation = on,
                    HideRomanization = on,
                    TwoLines = on ? false : s.Appearance.TwoLines,
                    Secondary = on ? SecondLineMode.None : SecondLineMode.Translation
                }
            })));

        stack.Children.Add(CreateSectionCard("尺寸比例与内容排布", "继承 75% 紧凑单行习惯，拒绝喧宾夺主", scaleBody));
        return stack;
    }

    private UIElement BuildBehaviorPage()
    {
        AppSettings initial = _coordinator.CurrentScene.Settings;
        var stack = new StackPanel();

        var hoverStack = new StackPanel();
        hoverStack.Children.Add(CreateToggleRow(
            "鼠标移入词岛自动隐身避让",
            initial.Behavior.HoverHide,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Behavior = s.Behavior with { HoverHide = on }
            })));

        hoverStack.Children.Add(new TextBlock
        {
            Text = "按住修饰键移入词岛时上浮纯切歌栏（仅显示曲名与 ⏮ / ⏯ / ⏭）：",
            Foreground = _secondaryTextBrush,
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 6)
        });

        hoverStack.Children.Add(BuildSegmentedChoiceRow(
            new (string Label, HotModifiers Value)[]
            {
                ("Ctrl + 移入 (默认 · 不抢编辑器菜单焦点)", HotModifiers.Control),
                ("Alt + 移入", HotModifiers.Alt)
            },
            initial.Behavior.MiniPlayerModifier,
            val => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Behavior = s.Behavior with { MiniPlayerModifier = val }
            })));

        stack.Children.Add(CreateSectionCard("悬停避让与上浮切歌栏", "岛面保持零设置按钮，全部配置归入系统托盘", hoverStack));

        var guardStack = new StackPanel();
        guardStack.Children.Add(BuildSegmentedChoiceRow(
            new (string Label, PauseMode Value)[]
            {
                ("8s 暗化 · 20s 隐身 (默认)", PauseMode.HideAfterDelay),
                ("暂停折叠紧凑态", PauseMode.CollapseCompact),
                ("暂停保持常显", PauseMode.KeepVisible)
            },
            initial.Behavior.OnPause,
            val => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Behavior = s.Behavior with { OnPause = val }
            })));

        guardStack.Children.Add(CreateToggleRow(
            "全屏游戏与视频时自动隐藏 (无畏契约 / StartAllBack 顶栏兼容)",
            initial.Behavior.HideInFullscreen,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Behavior = s.Behavior with { HideInFullscreen = on }
            })));

        guardStack.Children.Add(CreateToggleRow(
            "240Hz WOLED 防烧屏曲间微幅像素位移",
            initial.Behavior.WoledPixelDrift,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Behavior = s.Behavior with { WoledPixelDrift = on }
            })));

        guardStack.Children.Add(CreateToggleRow(
            "开机自动启动 Sill",
            initial.Behavior.LaunchAtLogin,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Behavior = s.Behavior with { LaunchAtLogin = on }
            })));

        stack.Children.Add(CreateSectionCard("暂停休眠与 WOLED 屏幕守护", "暂停无播放时自动释放音频采集与渲染唤醒", guardStack));
        return stack;
    }

    private UIElement BuildSourcesAndHotkeysPage()
    {
        AppSettings initial = _coordinator.CurrentScene.Settings;
        var stack = new StackPanel();

        // Hotkey status card
        var hkBody = new StackPanel();
        _hotkeyStatusSummaryText = new TextBlock
        {
            Foreground = _primaryTextBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Margin = new Thickness(0, 0, 0, 8)
        };
        hkBody.Children.Add(_hotkeyStatusSummaryText);

        var reclaimBtn = CreateActionPillButton("立即重试夺回默认热键 (Alt+Shift+D / R)", () =>
        {
            _hotkeyManager.TryReclaimConflictedHotkeys();
            RefreshDynamicLabels(_coordinator.CurrentScene, _hotkeyManager.GetStatuses());
        });
        reclaimBtn.HorizontalAlignment = WpfHorizontalAlignment.Left;
        hkBody.Children.Add(reclaimBtn);

        stack.Children.Add(CreateSectionCard(
            "全局静默快捷键 (冲突自动避让 1409)",
            "若 Lyricify Fusion 仍在运行占用 Alt+Shift+D / R，将无感回退至 Alt+Shift+L / F5（不抢占 VS Code 调试键）并在其退出后自动恢复",
            hkBody));

        // Media & Lyricify Import card
        var mediaBody = new StackPanel();
        mediaBody.Children.Add(CreateToggleRow(
            "启用网易云音乐 3.x 时间轴只读校准探针",
            initial.Media.EnableNetEaseUiaProbe,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Media = s.Media with { EnableNetEaseUiaProbe = on }
            })));

        mediaBody.Children.Add(CreateToggleRow(
            "允许浏览器媒体会话 (Chrome / Edge)",
            initial.Media.AllowBrowsers,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Media = s.Media with { AllowBrowsers = on }
            })));

        mediaBody.Children.Add(CreateToggleRow(
            "繁体歌词与曲目自动转换为简体中文 (OS 原生 LCMapStringEx)",
            initial.Lyrics.PreferSimplifiedChinese,
            on => _ = _coordinator.UpdateSettingsAsync(s => s with
            {
                Lyrics = s.Lyrics with { PreferSimplifiedChinese = on }
            })));

        var importRow = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var importBtn = CreateActionPillButton("从 Lyricify Fusion 只读导入习惯与缓存", () =>
            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ImportLyricifyBaseline)));
        importBtn.HorizontalAlignment = WpfHorizontalAlignment.Left;
        importRow.Children.Add(importBtn);

        _importResultText = new TextBlock
        {
            Foreground = _accentBrush,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        };
        importRow.Children.Add(_importResultText);
        mediaBody.Children.Add(importRow);

        stack.Children.Add(CreateSectionCard("媒体会话过滤与 Lyricify 迁移", "默认优先识别网易云音乐、Apple Music、PotPlayer，拦截夸克网盘与聊天软件杂音", mediaBody));
        return stack;
    }

    private UIElement BuildLyricSearchPage()
    {
        var stack = new StackPanel();

        // Offset & Current Track Card
        var offsetBody = new StackPanel();
        _currentTrackBannerText = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            Foreground = _primaryTextBrush,
            Margin = new Thickness(0, 0, 0, 8)
        };
        offsetBody.Children.Add(_currentTrackBannerText);

        var offsetBar = new WrapPanel { Orientation = WpfOrientation.Horizontal };
        offsetBar.Children.Add(CreateActionPillButton("-0.5s", () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetMinus500)), 64));
        offsetBar.Children.Add(CreateActionPillButton("-0.1s", () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetMinus100)), 64));
        offsetBar.Children.Add(CreateActionPillButton("重置 0.0s", () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetReset)), 86));
        offsetBar.Children.Add(CreateActionPillButton("+0.1s", () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus100)), 64));
        offsetBar.Children.Add(CreateActionPillButton("+0.5s", () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus500)), 64));

        _trackOffsetValueText = new TextBlock
        {
            Foreground = _accentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        offsetBar.Children.Add(_trackOffsetValueText);
        offsetBody.Children.Add(offsetBar);

        stack.Children.Add(CreateSectionCard("当前曲目时间轴微调", "针对单曲保存毫秒级同步偏移", offsetBody));

        // Manual Lyric Search Card
        var searchBody = new StackPanel();
        var inputGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _searchQueryBox = new WpfTextBox
        {
            Background = _pillTrackBrush,
            Foreground = _primaryTextBrush,
            CaretBrush = _primaryTextBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _searchQueryBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                _ = ExecuteManualSearchAsync();
            }
        };
        Grid.SetColumn(_searchQueryBox, 0);
        inputGrid.Children.Add(_searchQueryBox);

        var searchBtn = CreateActionPillButton("搜索词源", () => _ = ExecuteManualSearchAsync(), 88);
        Grid.SetColumn(searchBtn, 1);
        inputGrid.Children.Add(searchBtn);

        var clearBindBtn = CreateActionPillButton("恢复自动匹配", () =>
        {
            TrackMetadata? track = _coordinator.CurrentScene.Media.Track;
            if (track is not null)
            {
                _ = _coordinator.BindManualLyricAsync(track.Key, null);
            }
        }, 106);
        clearBindBtn.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(clearBindBtn, 2);
        inputGrid.Children.Add(clearBindBtn);

        searchBody.Children.Add(inputGrid);

        _searchStatusText = new TextBlock
        {
            Foreground = _secondaryTextBrush,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 6),
            Text = "输入「歌名 歌手」检索网易云 YRC、QQ音乐 QRC、酷狗 KRC 与 LRCLIB 候选词源。"
        };
        searchBody.Children.Add(_searchStatusText);

        _searchCandidatesPanel = new StackPanel();
        searchBody.Children.Add(_searchCandidatesPanel);

        stack.Children.Add(CreateSectionCard("手动搜词与精确绑定", "支持多词源并行检索并为当前曲目永久绑定指定版本", searchBody));
        return stack;
    }

    private async Task ExecuteManualSearchAsync()
    {
        if (_searchQueryBox is null || _searchStatusText is null || _searchCandidatesPanel is null)
        {
            return;
        }

        string query = _searchQueryBox.Text.Trim();
        TrackMetadata track = _coordinator.CurrentScene.Media.Track
                              ?? new TrackMetadata(new TrackKey($"manual:{query}"), query, Array.Empty<string>(), string.Empty, null);

        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(track.Title))
        {
            _searchStatusText.Text = "请先播放曲目或输入搜索关键词。";
            return;
        }

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _searchCts = cts;

        _searchStatusText.Text = "正在并行检索网易云 / QQ音乐 / 酷狗 / LRCLIB ...";
        _searchCandidatesPanel.Children.Clear();

        try
        {
            IReadOnlyList<LyricCandidate> results = await _coordinator.SearchLyricsAsync(track, query, cts.Token);
            if (_bindingsDisposed || cts.IsCancellationRequested)
            {
                return;
            }

            if (results.Count == 0)
            {
                _searchStatusText.Text = "未找到匹配候选歌词，请尝试精简关键词。";
                return;
            }

            _searchStatusText.Text = $"共找到 {results.Count} 条候选歌词：";
            foreach (LyricCandidate cand in results.Take(15))
            {
                _searchCandidatesPanel.Children.Add(BuildCandidateRow(track.Key, cand));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _searchStatusText.Text = $"检索失败：{ex.Message}";
        }
    }

    private UIElement BuildCandidateRow(TrackKey targetKey, LyricCandidate cand)
    {
        var rowBorder = new Border
        {
            Background = _pillTrackBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoStack = new StackPanel();
        string syncBadge = cand.Sync == SyncLevel.SyllableSynced ? "[逐字]" : "[逐行]";
        infoStack.Children.Add(new TextBlock
        {
            Text = $"{syncBadge} {cand.Title} — {cand.Artist}",
            Foreground = _primaryTextBrush,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        string durText = cand.DurationMs is long ms and > 0
            ? $"{ms / 60000}:{(ms / 1000) % 60:00}"
            : "--:--";
        infoStack.Children.Add(new TextBlock
        {
            Text = $"来源: {cand.Source.Provider} · 专辑: {(string.IsNullOrWhiteSpace(cand.Album) ? "-" : cand.Album)} · 时长: {durText} · 匹配度: {cand.MatchScore * 100:0}%",
            Foreground = _secondaryTextBrush,
            FontSize = 11.5,
            Margin = new Thickness(0, 2, 0, 0)
        });

        Grid.SetColumn(infoStack, 0);
        grid.Children.Add(infoStack);

        var bindBtn = CreateActionPillButton("绑定此词", () =>
        {
            _ = _coordinator.BindManualLyricAsync(targetKey, cand.Source);
            if (_searchStatusText is not null)
            {
                _searchStatusText.Text = $"已绑定：{cand.Title} ({cand.Source.Provider})";
            }
        }, 78);
        bindBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(bindBtn, 1);
        grid.Children.Add(bindBtn);

        rowBorder.Child = grid;
        return rowBorder;
    }

    private void RefreshDynamicLabels(OverlayScene scene, IReadOnlyList<HotkeyBindingStatus> hotkeys)
    {
        if (_hotkeyStatusSummaryText is not null)
        {
            if (hotkeys.Count == 0)
            {
                _hotkeyStatusSummaryText.Text = "未配置全局快捷键。";
            }
            else
            {
                var lines = hotkeys.Select(h =>
                {
                    string actionName = h.Command == AppCommandKind.ToggleVisible ? "显示/隐藏灵动词岛" : "刷新当前歌词";
                    return h.State switch
                    {
                        HotkeyRegistrationState.RegisteredPreferred => $"• {actionName}：{h.EffectiveChordText} (已生效)",
                        HotkeyRegistrationState.FallbackActive => $"• {actionName}：当前生效 {h.EffectiveChordText}（原 {h.PreferredChordText} 正被其他应用占用，退出后自动恢复）",
                        _ => $"• {actionName}：{h.PreferredChordText} 注册失败 (Win32={h.LastWin32Error})"
                    };
                });
                _hotkeyStatusSummaryText.Text = string.Join(Environment.NewLine, lines);
            }
        }

        if (_currentTrackBannerText is not null)
        {
            TrackMetadata? track = scene.Media.Track;
            _currentTrackBannerText.Text = track is not null && !string.IsNullOrWhiteSpace(track.Title)
                ? $"当前播放：{track.Title} — {track.PrimaryArtist}"
                : "当前播放：暂无活动曲目（支持手动输入关键词预检词源）";
        }

        if (_trackOffsetValueText is not null)
        {
            double sec = scene.TrackOffsetMs / 1000.0;
            string sign = sec > 0 ? "+" : string.Empty;
            _trackOffsetValueText.Text = string.Create(CultureInfo.InvariantCulture, $"当前偏移: {sign}{sec:0.0}s ({scene.TrackOffsetMs} ms)");
        }
    }

    private Border CreateSectionCard(string title, string subtitle, UIElement content)
    {
        var card = new Border
        {
            Background = _cardBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(WinShunStudioTokens.CardCornerRadiusDip),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10)
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Foreground = _primaryTextBrush
        });
        stack.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11.5,
            Foreground = _secondaryTextBrush,
            Margin = new Thickness(0, 2, 0, 10),
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(content);

        card.Child = stack;
        return card;
    }

    private UIElement BuildSegmentedChoiceRow<T>(
        IReadOnlyList<(string Label, T Value)> choices,
        T initialValue,
        Action<T> onSelected)
    {
        var track = new Border
        {
            Background = _pillTrackBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 6)
        };

        var grid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Rows = 1,
            Columns = choices.Count
        };

        var buttons = new List<WpfButton>(choices.Count);
        for (int i = 0; i < choices.Count; i++)
        {
            int capturedIndex = i;
            T capturedVal = choices[i].Value;
            WpfButton btn = CreateBasePillButton(choices[i].Label, () =>
            {
                for (int j = 0; j < buttons.Count; j++)
                {
                    StyleSegmentedButton(buttons[j], j == capturedIndex);
                }
                onSelected(capturedVal);
            });
            StyleSegmentedButton(btn, EqualityComparer<T>.Default.Equals(capturedVal, initialValue));
            buttons.Add(btn);
            grid.Children.Add(btn);
        }

        track.Child = grid;
        return track;
    }

    private UIElement CreateToggleRow(string label, bool initialChecked, Action<bool> onToggled)
    {
        var checkBox = new WpfCheckBox
        {
            Content = new TextBlock
            {
                Text = label,
                Foreground = _primaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 0, 0, 0)
            },
            IsChecked = initialChecked,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 5, 0, 3),
            Cursor = System.Windows.Input.Cursors.Hand
        };

        checkBox.Checked += (_, _) => onToggled(true);
        checkBox.Unchecked += (_, _) => onToggled(false);
        return checkBox;
    }

    private WpfButton CreateBasePillButton(string text, Action onClick)
    {
        var contentBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12.5
            }
        };

        var btn = new WpfButton
        {
            Content = contentBorder,
            Background = WpfBrushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = CreateBorderlessButtonTemplate()
        };
        btn.Click += (_, _) => onClick();
        StyleSegmentedButton(btn, active: false);
        return btn;
    }

    private WpfButton CreateActionPillButton(string text, Action onClick, double? width = null)
    {
        var border = new Border
        {
            Background = _pillActiveBrush,
            BorderBrush = _pillActiveBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 5, 10, 5),
            Child = new TextBlock
            {
                Text = text,
                Foreground = _primaryTextBrush,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12
            }
        };

        var btn = new WpfButton
        {
            Content = border,
            Margin = new Thickness(0, 0, 6, 4),
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = CreateBorderlessButtonTemplate()
        };
        if (width.HasValue)
        {
            btn.Width = width.Value;
        }
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void StyleSegmentedButton(WpfButton btn, bool active)
    {
        if (btn.Content is not Border b || b.Child is not TextBlock tb)
        {
            return;
        }

        b.Background = active ? _pillActiveBrush : WpfBrushes.Transparent;
        b.BorderBrush = active ? _pillActiveBorderBrush : WpfBrushes.Transparent;
        tb.Foreground = active ? _primaryTextBrush : _secondaryTextBrush;
        tb.FontWeight = active ? FontWeights.Medium : FontWeights.Normal;
    }

    private static ControlTemplate CreateBorderlessButtonTemplate()
    {
        var template = new ControlTemplate(typeof(WpfButton));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, WpfHorizontalAlignment.Stretch);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Stretch);
        template.VisualTree = presenter;
        return template;
    }

    private static BitmapSource? CreateFrozenWindowIcon()
    {
        try
        {
            using System.Drawing.Bitmap bmp = SillVectorIconFactory.RenderVectorBitmap(48, dimmed: false);
            using var ms = new System.IO.MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            ms.Position = 0;

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = ms;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
