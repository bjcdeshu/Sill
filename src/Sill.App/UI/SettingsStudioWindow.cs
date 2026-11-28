#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using Sill.App.Branding;
using Sill.App.Hotkeys;
using Sill.App.Services;
using Sill.App.UI.Controls;
using Sill.App.UI.Pages;
using Sill.Contracts;

using ThemeMode = Sill.Contracts.ThemeMode;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Sill.App.UI;

/// <summary>
/// Sill v0.2.0 Flagship Settings Studio Window (WinShun dark neutral architecture:
/// #16161A window base, #1E1E24 left 204px navigation rail, #23232A grouped 10px cards,
/// custom zero-plastic controls, coalesced background scene pump, and clean STA disposal).
/// </summary>
public sealed class SettingsStudioWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;
    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CXPADDEDBORDER = 92;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_THEMECHANGED = 0x031A;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    private static readonly (StudioInitialTab Tab, string Title, Geometry Icon)[] NavItems =
    {
        (StudioInitialTab.Appearance, "外观与停靠", StudioIcons.NavAppearance),
        (StudioInitialTab.LyricsAndMotion, "歌词与律动", StudioIcons.NavLyrics),
        (StudioInitialTab.PlayersAndFiltering, "播放器与过滤", StudioIcons.NavPlayers),
        (StudioInitialTab.HotkeysAndBehavior, "快捷键与行为", StudioIcons.NavHotkeys),
        (StudioInitialTab.SearchAndMigration, "搜词与迁移", StudioIcons.NavSearch),
        (StudioInitialTab.About, "关于 Sill", StudioIcons.NavAbout)
    };

    private readonly SceneCoordinator _coordinator;
    private readonly GlobalHotkeyManager _hotkeyManager;
    private readonly StudioSettingsWriter _writer;
    private readonly StudioPalette _palette;
    private HwndSource? _hwndSource;
    private bool _appliedIsLight;

    private readonly Border[] _navItemBorders = new Border[NavItems.Length];
    private readonly Path[] _navItemIcons = new Path[NavItems.Length];
    private readonly TextBlock[] _navItemLabels = new TextBlock[NavItems.Length];
    private readonly Border[] _navActiveBars = new Border[NavItems.Length];
    private readonly IStudioPage?[] _pages = new IStudioPage?[NavItems.Length];

    private Grid _rootShellGrid = null!;
    private Grid _pageHostGrid = null!;
    private TextBlock _pageTitleHeader = null!;
    private Path _maximizeGlyphPath = null!;
    private Ellipse _footerPlayStateDot = null!;
    private TextBlock _footerTrackText = null!;
    private Border _toastBanner = null!;
    private TextBlock _toastBannerText = null!;
    private DispatcherTimer? _toastHideTimer;

    private StudioInitialTab _selectedTab;
    private OverlayScene _appliedScene;
    private IReadOnlyList<HotkeyBindingStatus> _latestHotkeys;
    private LyricifyImportOutcome? _lastImportOutcome;
    private int _scenePumpQueued;
    private bool _bindingsDisposed;

    public SettingsStudioWindow(
        SceneCoordinator coordinator,
        GlobalHotkeyManager hotkeyManager,
        StudioInitialTab initialTab)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _hotkeyManager = hotkeyManager ?? throw new ArgumentNullException(nameof(hotkeyManager));

        _appliedScene = _coordinator.CurrentScene;
        _latestHotkeys = _hotkeyManager.GetStatuses();
        _appliedIsLight = SillTheme.IsLight(_appliedScene.Settings.Appearance, _appliedScene.Environment, ThemeSurface.Studio);
        _palette = StudioPalette.CreateForCurrentThread(_appliedIsLight);

        _writer = new StudioSettingsWriter(
            _coordinator,
            Dispatcher,
            onReconcileReady: () =>
            {
                if (!_bindingsDisposed)
                {
                    ApplyCoalescedScene(_coordinator.CurrentScene, StudioDirtyFlags.Settings);
                }
            },
            onWriteError: ShowTransientToast);

        Rect workArea = SystemParameters.WorkArea;
        double clampedHeight = Math.Clamp(
            WinShunStudioTokens.WindowDefaultHeightDip,
            WinShunStudioTokens.WindowMinHeightDip,
            Math.Max(WinShunStudioTokens.WindowMinHeightDip, workArea.Height - 28.0));
        double clampedWidth = Math.Clamp(
            WinShunStudioTokens.WindowDefaultWidthDip,
            WinShunStudioTokens.WindowMinWidthDip,
            Math.Max(WinShunStudioTokens.WindowMinWidthDip, workArea.Width - 32.0));

        Title = "Sill 设置";
        Width = clampedWidth;
        Height = clampedHeight;
        MinWidth = WinShunStudioTokens.WindowMinWidthDip;
        MinHeight = WinShunStudioTokens.WindowMinHeightDip;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = WinShunStudioTokens.WindowBackgroundBrush;
        Foreground = WinShunStudioTokens.PrimaryTextBrush;
        FontFamily = WinShunStudioTokens.UiFont;
        FontSize = 13;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FocusVisualStyle = null;
        Icon = CreateFrozenWindowIcon();

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = WinShunStudioTokens.CaptionHeightDip,
            CornerRadius = new CornerRadius(8),
            GlassFrameThickness = new Thickness(1),
            ResizeBorderThickness = new Thickness(6),
            UseAeroCaptionButtons = false
        });

        Content = BuildShellVisualTree();

        SourceInitialized += OnWindowSourceInitialized;
        StateChanged += OnWindowStateChanged;
        Activated += OnWindowActivatedChanged;
        Deactivated += OnWindowActivatedChanged;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewMouseDown += OnWindowPreviewMouseDown;

        _coordinator.ScenePublished += OnCoordinatorScenePublished;
        _coordinator.LyricifyImported += OnCoordinatorLyricifyImported;
        _hotkeyManager.StatusChanged += OnHotkeyStatusChanged;

        UpdateFooterStatus(_appliedScene);
        SelectTab(initialTab);
    }

    public StudioInitialTab SelectedTab => _selectedTab;
    public bool IsLightTheme => _appliedIsLight;

    public void ApplyTheme(bool isLight)
    {
        _appliedIsLight = isLight;
        _palette.ApplyTheme(isLight);

        // Refresh nav item stroke/background bindings and footer status dot
        for (int i = 0; i < NavItems.Length; i++)
        {
            StyleNavItem(i, (int)_selectedTab == i, hovered: false);
        }
        UpdateFooterStatus(_appliedScene);

        // Invalidate custom OnRender controls across shell and all constructed pages (even collapsed tabs)
        InvalidateVisualTreeRecursive(this);
        for (int i = 0; i < _pages.Length; i++)
        {
            if (_pages[i] is IStudioPage page)
            {
                InvalidateVisualTreeRecursive(page.RootElement);
            }
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ApplyWindowDwmThemeAttributes(hwnd, isLight);
        }
    }

    private static void InvalidateVisualTreeRecursive(DependencyObject? root)
    {
        if (root is null)
        {
            return;
        }

        if (root is UIElement uie)
        {
            uie.InvalidateVisual();
        }

        if (root is Visual || root is System.Windows.Media.Media3D.Visual3D)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                InvalidateVisualTreeRecursive(VisualTreeHelper.GetChild(root, i));
            }
        }
    }

    public void SelectTab(StudioInitialTab tab)
    {
        int targetIdx = Math.Clamp((int)tab, 0, NavItems.Length - 1);
        _selectedTab = (StudioInitialTab)targetIdx;
        _pageTitleHeader.Text = NavItems[targetIdx].Title;

        // Lazily construct the target page on first visit
        if (_pages[targetIdx] is null)
        {
            IStudioPage created = CreatePage((StudioInitialTab)targetIdx);
            _pages[targetIdx] = created;
            _pageHostGrid.Children.Add(created.RootElement);
            created.Apply(new StudioSceneSnapshot(_appliedScene, _latestHotkeys, _lastImportOutcome), StudioDirtyFlags.All);
        }

        for (int i = 0; i < NavItems.Length; i++)
        {
            bool active = i == targetIdx;
            if (_pages[i] is IStudioPage page)
            {
                page.RootElement.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                page.SetPageActive(active && IsActive && WindowState != WindowState.Minimized);
                if (active)
                {
                    page.Apply(new StudioSceneSnapshot(_appliedScene, _latestHotkeys, _lastImportOutcome), StudioDirtyFlags.All);
                }
            }
            StyleNavItem(i, active, hovered: false);
        }
    }

    public void DisposeBindings()
    {
        if (_bindingsDisposed)
        {
            return;
        }
        _bindingsDisposed = true;

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(OnWindowMessageHook);
            _hwndSource = null;
        }

        SourceInitialized -= OnWindowSourceInitialized;
        StateChanged -= OnWindowStateChanged;
        Activated -= OnWindowActivatedChanged;
        Deactivated -= OnWindowActivatedChanged;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        PreviewMouseDown -= OnWindowPreviewMouseDown;

        _coordinator.ScenePublished -= OnCoordinatorScenePublished;
        _coordinator.LyricifyImported -= OnCoordinatorLyricifyImported;
        _hotkeyManager.StatusChanged -= OnHotkeyStatusChanged;

        _toastHideTimer?.Stop();
        _writer.Dispose();

        for (int i = 0; i < _pages.Length; i++)
        {
            try { _pages[i]?.Dispose(); } catch { }
            _pages[i] = null;
        }
    }

    private IStudioPage CreatePage(StudioInitialTab tab) => tab switch
    {
        StudioInitialTab.Appearance => new AppearancePage(_coordinator, _writer, SelectTab, _appliedScene),
        StudioInitialTab.LyricsAndMotion => new LyricsAndMotionPage(_writer, SelectTab, _appliedScene),
        StudioInitialTab.PlayersAndFiltering => new PlayersAndFilteringPage(_writer, _appliedScene),
        StudioInitialTab.HotkeysAndBehavior => new HotkeysAndBehaviorPage(_hotkeyManager, _writer, _appliedScene, _latestHotkeys),
        StudioInitialTab.SearchAndMigration => new SearchAndMigrationPage(_coordinator, _writer, _appliedScene),
        _ => new AboutPage(_coordinator, _appliedScene)
    };

    private UIElement BuildShellVisualTree()
    {
        var outerFrame = new Border
        {
            Background = WinShunStudioTokens.WindowBackgroundBrush,
            BorderBrush = WinShunStudioTokens.CardBorderBrush,
            BorderThickness = new Thickness(1)
        };

        _rootShellGrid = new Grid();
        _rootShellGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(WinShunStudioTokens.RailWidthDip) });
        _rootShellGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // --- Column 0: 204px Left Navigation Rail (#1E1E24) ---
        var railBorder = new Border
        {
            Background = WinShunStudioTokens.RailSurfaceBrush,
            BorderBrush = WinShunStudioTokens.RailDividerBrush,
            BorderThickness = new Thickness(0, 0, 1, 0)
        };

        var railGrid = new Grid();
        railGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(WinShunStudioTokens.CaptionHeightDip + 8) });
        railGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        railGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Brand Header inside Rail
        var brandRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 6, 12, 0)
        };
        brandRow.Children.Add(new SillEmblemVisual(22.0) { Margin = new Thickness(0, 0, 9, 0) });
        brandRow.Children.Add(new TextBlock
        {
            Text = "Sill",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = WinShunStudioTokens.PrimaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        });
        brandRow.Children.Add(new StudioBadge($"v{AboutPage.ResolveDisplayVersion()}", StudioBadgeKind.Neutral));
        Grid.SetRow(brandRow, 0);
        railGrid.Children.Add(brandRow);

        // 6 Navigation Items
        var navStack = new StackPanel { Margin = new Thickness(8, 6, 8, 8) };
        for (int i = 0; i < NavItems.Length; i++)
        {
            int capturedIdx = i;
            StudioInitialTab capturedTab = NavItems[i].Tab;

            var activeBar = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = WinShunStudioTokens.AccentCyanBrush,
                HorizontalAlignment = WpfHorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Hidden
            };
            _navActiveBars[i] = activeBar;

            Path icon = StudioIcons.CreateIconPath(NavItems[i].Icon, WinShunStudioTokens.SecondaryTextBrush, boxSize: 20, strokeThickness: 1.5);
            icon.Margin = new Thickness(10, 0, 10, 0);
            _navItemIcons[i] = icon;

            var label = new TextBlock
            {
                Text = NavItems[i].Title,
                FontSize = 13,
                Foreground = WinShunStudioTokens.SecondaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            _navItemLabels[i] = label;

            var itemRow = new Grid { Height = 36 };
            itemRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            itemRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            itemRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(activeBar, 0);
            Grid.SetColumn(icon, 1);
            Grid.SetColumn(label, 2);
            itemRow.Children.Add(activeBar);
            itemRow.Children.Add(icon);
            itemRow.Children.Add(label);

            var itemBorder = new Border
            {
                CornerRadius = new CornerRadius(7),
                Margin = new Thickness(0, 2, 0, 2),
                Background = WpfBrushes.Transparent,
                Child = itemRow
            };
            _navItemBorders[i] = itemBorder;

            var navBtn = new WpfButton
            {
                Content = itemBorder,
                Cursor = WpfCursors.Hand,
                FocusVisualStyle = null,
                Template = StudioWidgets.CreateBareButtonTemplate()
            };
            WindowChrome.SetIsHitTestVisibleInChrome(navBtn, true);
            navBtn.Click += (_, _) => SelectTab(capturedTab);
            navBtn.MouseEnter += (_, _) => StyleNavItem(capturedIdx, (int)_selectedTab == capturedIdx, hovered: true);
            navBtn.MouseLeave += (_, _) => StyleNavItem(capturedIdx, (int)_selectedTab == capturedIdx, hovered: false);

            navStack.Children.Add(navBtn);
        }
        Grid.SetRow(navStack, 1);
        railGrid.Children.Add(navStack);

        // Rail Bottom Live Now-Playing Footer (clicking jumps to Page 5 SearchAndMigration)
        var footerGrid = new Grid { Height = 40 };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _footerPlayStateDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = WinShunStudioTokens.TertiaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 8, 0)
        };
        Grid.SetColumn(_footerPlayStateDot, 0);
        footerGrid.Children.Add(_footerPlayStateDot);

        _footerTrackText = new TextBlock
        {
            Text = "等待音乐播放",
            FontSize = 11.5,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 10, 0)
        };
        Grid.SetColumn(_footerTrackText, 1);
        footerGrid.Children.Add(_footerTrackText);

        var footerBorder = new Border
        {
            BorderBrush = WinShunStudioTokens.RailDividerBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = WpfBrushes.Transparent,
            Child = footerGrid
        };
        var footerBtn = new WpfButton
        {
            Content = footerBorder,
            Cursor = WpfCursors.Hand,
            FocusVisualStyle = null,
            Template = StudioWidgets.CreateBareButtonTemplate()
        };
        StudioWidgets.AttachToolTip(footerBtn, "点击前往「搜词与迁移」查看当前曲目");
        footerBtn.MouseEnter += (_, _) => footerBorder.Background = WinShunStudioTokens.RowHoverBrush;
        footerBtn.MouseLeave += (_, _) => footerBorder.Background = WpfBrushes.Transparent;
        footerBtn.Click += (_, _) => SelectTab(StudioInitialTab.SearchAndMigration);

        Grid.SetRow(footerBtn, 2);
        railGrid.Children.Add(footerBtn);

        railBorder.Child = railGrid;
        Grid.SetColumn(railBorder, 0);
        _rootShellGrid.Children.Add(railBorder);

        // --- Column 1: Right Content Host + Caption Bar ---
        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(WinShunStudioTokens.CaptionHeightDip) });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top Caption Row (Page Title on left, Minimize/Maximize/Close on right)
        var captionGrid = new Grid();
        captionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        captionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _pageTitleHeader = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = WinShunStudioTokens.PrimaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 2, 16, 0),
            IsHitTestVisible = false
        };
        Grid.SetColumn(_pageTitleHeader, 0);
        captionGrid.Children.Add(_pageTitleHeader);

        var captionBtns = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = WpfHorizontalAlignment.Right
        };
        captionBtns.Children.Add(CreateCaptionButton(StudioIcons.WindowMinimize, "最小化", () => WindowState = WindowState.Minimized, isClose: false, out _));
        captionBtns.Children.Add(CreateCaptionButton(StudioIcons.WindowMaximize, "最大化 / 还原", ToggleMaximizeRestore, isClose: false, out _maximizeGlyphPath));
        captionBtns.Children.Add(CreateCaptionButton(StudioIcons.WindowClose, "关闭设置工作台", Close, isClose: true, out _));

        Grid.SetColumn(captionBtns, 1);
        captionGrid.Children.Add(captionBtns);

        Grid.SetRow(captionGrid, 0);
        rightGrid.Children.Add(captionGrid);

        // Centered MaxWidth Content Column + Bottom Error Toast
        var contentHostWrapper = new Grid();
        _pageHostGrid = new Grid
        {
            MaxWidth = WinShunStudioTokens.ContentMaxWidthDip,
            HorizontalAlignment = WpfHorizontalAlignment.Stretch
        };
        contentHostWrapper.Children.Add(_pageHostGrid);

        _toastBannerText = new TextBlock
        {
            FontSize = 12,
            Foreground = WinShunStudioTokens.DangerBrush
        };
        _toastBanner = new Border
        {
            Background = WinShunStudioTokens.PopupSurfaceBrush,
            BorderBrush = WinShunStudioTokens.DangerBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(24, 0, 24, 16),
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            Child = _toastBannerText
        };
        contentHostWrapper.Children.Add(_toastBanner);

        Grid.SetRow(contentHostWrapper, 1);
        rightGrid.Children.Add(contentHostWrapper);

        Grid.SetColumn(rightGrid, 1);
        _rootShellGrid.Children.Add(rightGrid);

        outerFrame.Child = _rootShellGrid;
        return outerFrame;
    }

    private static WpfButton CreateCaptionButton(Geometry glyph, string tooltip, Action onClick, bool isClose, out Path glyphPath)
    {
        Path path = StudioIcons.CreateIconPath(glyph, WinShunStudioTokens.SecondaryTextBrush, boxSize: 10, strokeThickness: 1.0, roundCaps: false);
        glyphPath = path;

        var border = new Border
        {
            Width = 46,
            Height = 32,
            Background = WpfBrushes.Transparent,
            Child = path
        };

        var btn = new WpfButton
        {
            Content = border,
            Cursor = WpfCursors.Arrow,
            FocusVisualStyle = null,
            Template = StudioWidgets.CreateBareButtonTemplate()
        };
        WindowChrome.SetIsHitTestVisibleInChrome(btn, true);
        StudioWidgets.AttachToolTip(btn, tooltip);

        btn.MouseEnter += (_, _) =>
        {
            border.Background = isClose
                ? WinShunStudioTokens.CaptionCloseHoverBrush
                : WinShunStudioTokens.RowHoverBrush;
            path.Stroke = isClose
                ? WinShunStudioTokens.CaptionCloseHoverForegroundBrush
                : WinShunStudioTokens.PrimaryTextBrush;
        };
        btn.MouseLeave += (_, _) =>
        {
            border.Background = WpfBrushes.Transparent;
            path.Stroke = WinShunStudioTokens.SecondaryTextBrush;
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void StyleNavItem(int idx, bool active, bool hovered)
    {
        _navActiveBars[idx].Visibility = active ? Visibility.Visible : Visibility.Hidden;
        _navItemBorders[idx].Background = active
            ? WinShunStudioTokens.NavSelectedBrush
            : (hovered ? WinShunStudioTokens.RowHoverBrush : WpfBrushes.Transparent);
        _navItemIcons[idx].Stroke = active
            ? WinShunStudioTokens.AccentCyanBrush
            : (hovered ? WinShunStudioTokens.PrimaryTextBrush : WinShunStudioTokens.SecondaryTextBrush);
        _navItemLabels[idx].Foreground = active || hovered
            ? WinShunStudioTokens.PrimaryTextBrush
            : WinShunStudioTokens.SecondaryTextBrush;
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(OnWindowMessageHook);

            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            ApplyWindowDwmThemeAttributes(hwnd, _appliedIsLight);
        }
    }

    private static void ApplyWindowDwmThemeAttributes(IntPtr hwnd, bool isLight)
    {
        int dark = isLight ? 0 : 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int borderColorRef = isLight ? 0x00DFD8D5 : 0x00342B2B;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
    }

    private IntPtr OnWindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!_bindingsDisposed && (msg == WM_SETTINGCHANGE || msg == WM_THEMECHANGED))
        {
            OverlayScene latest = _coordinator.CurrentScene;
            bool shouldBeLight = SillTheme.IsLight(latest.Settings.Appearance, latest.Environment, ThemeSurface.Studio);
            if (shouldBeLight != _appliedIsLight)
            {
                ApplyTheme(shouldBeLight);
            }
        }
        return IntPtr.Zero;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        _maximizeGlyphPath.Data = maximized ? StudioIcons.WindowRestore : StudioIcons.WindowMaximize;

        if (maximized)
        {
            double dpi = StudioRender.GetDpiScale(this);
            uint nativeDpi = (uint)Math.Clamp((int)Math.Round(dpi * 96.0), 96, 480);
            double framePx = GetSystemMetricsForDpi(SM_CXSIZEFRAME, nativeDpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, nativeDpi);
            double insetDip = Math.Max(6.0, Math.Ceiling(framePx / dpi));
            _rootShellGrid.Margin = new Thickness(insetDip);
        }
        else
        {
            _rootShellGrid.Margin = new Thickness(0);
        }

        NotifyActivePageVisibility();
    }

    private void OnWindowActivatedChanged(object? sender, EventArgs e) => NotifyActivePageVisibility();

    private void NotifyActivePageVisibility()
    {
        int idx = (int)_selectedTab;
        if (idx >= 0 && idx < _pages.Length && _pages[idx] is IStudioPage page)
        {
            page.SetPageActive(IsActive && WindowState != WindowState.Minimized);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (e.Key == Key.Tab)
        {
            StudioRender.SetIsKeyboardFocusMode(this, true);
        }

        // Never intercept chords when a StudioHotkeyRecorder has keyboard focus
        if (StudioHotkeyRecorder.IsFocusInsideRecorder(Keyboard.FocusedElement as DependencyObject))
        {
            return;
        }

        // Exact Ctrl+1..6 quick page navigation (ignore Ctrl+Shift / Ctrl+Alt chords)
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            int target = e.Key switch
            {
                Key.D1 or Key.NumPad1 => 0,
                Key.D2 or Key.NumPad2 => 1,
                Key.D3 or Key.NumPad3 => 2,
                Key.D4 or Key.NumPad4 => 3,
                Key.D5 or Key.NumPad5 => 4,
                Key.D6 or Key.NumPad6 => 5,
                _ => -1
            };
            if (target >= 0)
            {
                SelectTab((StudioInitialTab)target);
                e.Handled = true;
            }
        }
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        StudioRender.SetIsKeyboardFocusMode(this, false);
    }

    private void OnCoordinatorScenePublished(OverlayScene _)
    {
        if (Interlocked.Exchange(ref _scenePumpQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(PumpCoalescedScene));
        }
    }

    private void PumpCoalescedScene()
    {
        Interlocked.Exchange(ref _scenePumpQueued, 0);
        if (_bindingsDisposed)
        {
            return;
        }

        // Always read monotonic CurrentScene directly so out-of-order event delivery never regresses state
        ApplyCoalescedScene(_coordinator.CurrentScene, StudioDirtyFlags.None);
    }

    private void OnHotkeyStatusChanged(IReadOnlyList<HotkeyBindingStatus> statuses)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_bindingsDisposed) return;
            _latestHotkeys = statuses;
            ApplyCoalescedScene(_coordinator.CurrentScene, StudioDirtyFlags.Hotkeys);
        }));
    }

    private void OnCoordinatorLyricifyImported(LyricifyImportOutcome outcome)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_bindingsDisposed) return;
            _lastImportOutcome = outcome;
            ApplyCoalescedScene(_coordinator.CurrentScene, StudioDirtyFlags.ImportOutcome | StudioDirtyFlags.Settings);
        }));
    }

    private void ApplyCoalescedScene(OverlayScene next, StudioDirtyFlags forcedFlags)
    {
        if (next.Revision < _appliedScene.Revision)
        {
            if (forcedFlags == StudioDirtyFlags.None)
            {
                return;
            }
            next = _coordinator.CurrentScene;
        }

        StudioDirtyFlags dirty = forcedFlags;

        if (!ReferenceEquals(next.Settings, _appliedScene.Settings))
        {
            dirty |= StudioDirtyFlags.Settings;
        }
        if (!ReferenceEquals(next.Media, _appliedScene.Media))
        {
            dirty |= StudioDirtyFlags.Media;
        }
        if (next.Environment.Revision != _appliedScene.Environment.Revision)
        {
            dirty |= StudioDirtyFlags.Environment;
        }
        if (!ReferenceEquals(next.Lyrics, _appliedScene.Lyrics))
        {
            dirty |= StudioDirtyFlags.Lyrics;
        }
        if (next.TrackOffsetMs != _appliedScene.TrackOffsetMs)
        {
            dirty |= StudioDirtyFlags.TrackOffset;
        }
        if (next.Suppression != _appliedScene.Suppression)
        {
            dirty |= StudioDirtyFlags.Suppression;
        }

        // Suppress echoing stale intermediate Settings while our own StudioSettingsWriter is mid-commit
        if (_writer.InFlight > 0 && (forcedFlags & StudioDirtyFlags.Settings) == 0)
        {
            dirty &= ~StudioDirtyFlags.Settings;
        }

        _appliedScene = next;

        bool nextIsLight = SillTheme.IsLight(next.Settings.Appearance, next.Environment, ThemeSurface.Studio);
        if (nextIsLight != _appliedIsLight)
        {
            ApplyTheme(nextIsLight);
        }

        UpdateFooterStatus(next);

        if (dirty == StudioDirtyFlags.None)
        {
            return;
        }

        var snap = new StudioSceneSnapshot(next, _latestHotkeys, _lastImportOutcome);
        int activeIdx = (int)_selectedTab;
        if (activeIdx >= 0 && activeIdx < _pages.Length && _pages[activeIdx] is IStudioPage activePage)
        {
            activePage.Apply(snap, dirty);
        }
    }

    private void UpdateFooterStatus(OverlayScene scene)
    {
        TrackMetadata? track = scene.Media.Track;
        if (track is not null && !string.IsNullOrWhiteSpace(track.Title))
        {
            _footerPlayStateDot.Fill = scene.Media.Clock.State == PlayState.Playing
                ? WinShunStudioTokens.SuccessBrush
                : WinShunStudioTokens.WarningBrush;
            string artist = string.IsNullOrWhiteSpace(track.PrimaryArtist) ? string.Empty : $" — {track.PrimaryArtist}";
            _footerTrackText.Text = $"{track.Title}{artist}";
        }
        else
        {
            _footerPlayStateDot.Fill = WinShunStudioTokens.TertiaryTextBrush;
            _footerTrackText.Text = "等待音乐播放";
        }
    }

    private void ShowTransientToast(string message)
    {
        _toastBannerText.Text = message;
        _toastBanner.Visibility = Visibility.Visible;
        _toastHideTimer ??= new DispatcherTimer(
            TimeSpan.FromSeconds(4),
            DispatcherPriority.Background,
            (_, _) =>
            {
                _toastHideTimer?.Stop();
                _toastBanner.Visibility = Visibility.Collapsed;
            },
            Dispatcher);
        _toastHideTimer.Stop();
        _toastHideTimer.Start();
    }

    private static BitmapSource? CreateFrozenWindowIcon()
    {
        try
        {
            byte[] icoBytes = SillIconPackager.BuildMultiSizeIcoBytes();
            using var ms = new System.IO.MemoryStream(icoBytes, writable: false);
            var decoder = new IconBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapFrame? best = null;
            foreach (BitmapFrame frame in decoder.Frames)
            {
                if (frame.PixelWidth == 32)
                {
                    best = frame;
                    break;
                }
                best ??= frame;
            }
            if (best is not null && best.CanFreeze)
            {
                best.Freeze();
            }
            return best;
        }
        catch
        {
            return null;
        }
    }
}
