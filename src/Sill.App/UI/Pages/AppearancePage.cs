#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Sill.App.Services;
using Sill.App.UI.Controls;
using Sill.App.UI.Stage;
using Sill.Contracts;

using WpfButton = System.Windows.Controls.Button;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Sill.App.UI.Pages;

/// <summary>
/// Page 1: 外观与停靠 — Pinned Live Mini-Stage Preview + Tri-Mode Docking, Floating Pill Controls,
/// Liquid Glass Silhouette &amp; Vanish, 0%..100% Glass Opacity &amp; Acrylic Blur (#61), and 100%-anchored Scaling.
/// </summary>
public sealed class AppearancePage : IStudioPage
{
    private static readonly int[] ScalePresetValues = { 90, 100, 110, 120, 135, 150 };
    private static readonly double[] ScaleSnapStops = { 90, 100, 110, 120, 135, 150 };
    private static readonly int[] OpacityPresetValues = { 20, 35, 54, 78, 100 };
    private static readonly double[] OpacitySnapStops = { 0, 20, 35, 54, 78, 100 };

    private readonly SceneCoordinator _coordinator;
    private readonly StudioSettingsWriter _writer;
    private readonly Action<StudioInitialTab> _navigateToTab;

    private readonly Grid _rootGrid;
    private readonly MiniStagePreview _miniStage;
    private readonly StudioSegmented<IslandDockMode> _dockSegmented;
    private readonly StackPanel _floatingSubPanel;
    private readonly StudioToggleSwitch _floatingLockToggle;
    private readonly TextBlock _floatingLockSubtitle;
    private readonly TextBlock _floatingPositionReadout;
    private readonly WpfButton _resetFloatingBtn;

    private readonly StudioDropdown<string> _monitorDropdown;
    private readonly StudioInfoBar _monitorWarningBar;

    private readonly StudioSegmented<GlassShape> _shapeSegmented;
    private readonly TextBlock _shapeNoteText;
    private readonly StudioSegmented<VanishStyle> _vanishSegmented;
    private readonly StackPanel _vanishNoteRow;
    private readonly TextBlock _vanishNoteText;
    private readonly WpfButton _enableHoverHideLinkBtn;
    private readonly StudioToggleSwitch _bezelReflectionToggle;

    private readonly StudioChipBar<int> _opacityPresetChips;
    private readonly StudioSmoothSlider _opacitySlider = null!;
    private readonly TextBlock _opacityReadout = null!;
    private readonly StudioToggleSwitch _glassBlurToggle;
    private readonly StudioToggleSwitch _adaptiveBrightToggle;
    private readonly StudioInfoBar _transparencyOffInfoBar;

    private readonly StudioSegmented<int> _scalePresets;
    private readonly StudioSmoothSlider _scaleSlider = null!;
    private readonly TextBlock _scaleReadout = null!;
    private readonly StudioToggleSwitch _coverArtToggle;
    private readonly StudioToggleSwitch _spectrumToggle;
    private readonly StudioSegmented<AccentMode> _spectrumAccentSegmented;

    private readonly ThrottledSettingChannel<int> _scaleThrottle;
    private readonly ThrottledSettingChannel<int> _opacityThrottle;
    private readonly ThrottledSettingChannel<(double X, double Y)> _floatingPosThrottle;

    private OverlayScene _latestScene;
    private StageLocalOverrides _localOverrides = new();

    public AppearancePage(
        SceneCoordinator coordinator,
        StudioSettingsWriter writer,
        Action<StudioInitialTab> navigateToTab,
        OverlayScene initialScene)
    {
        _coordinator = coordinator;
        _writer = writer;
        _navigateToTab = navigateToTab;
        _latestScene = initialScene;

        _scaleThrottle = _writer.CreateThrottledChannel<int>((s, val) => s with
        {
            Appearance = s.Appearance with { ScalePercent = val }
        });

        _opacityThrottle = _writer.CreateThrottledChannel<int>((s, pct) => s with
        {
            Appearance = s.Appearance with { GlassTintArgb = WinShunStudioTokens.WithOpacityPercent(s.Appearance.GlassTintArgb, pct) }
        });

        _floatingPosThrottle = _writer.CreateThrottledChannel<(double X, double Y)>((s, pos) => s with
        {
            Appearance = s.Appearance with
            {
                FloatingNormalizedX = Math.Clamp(pos.X, 0.0, 1.0),
                FloatingNormalizedY = Math.Clamp(pos.Y, 0.0, 1.0)
            }
        });

        _rootGrid = new Grid();
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Row 0: Pinned Hero Mini-Stage Preview
        StagePreviewState initialStageState = StagePreviewState.From(initialScene.Settings.Appearance, initialScene.Settings.Behavior, initialScene.Environment);
        _miniStage = new MiniStagePreview(initialStageState)
        {
            Margin = new Thickness(24, 2, 24, 10)
        };
        _miniStage.FloatingPositionChanged += (nx, ny, committed) =>
        {
            _localOverrides = committed
                ? _localOverrides with { DragNormalizedX = null, DragNormalizedY = null }
                : _localOverrides with { DragNormalizedX = nx, DragNormalizedY = ny };
            UpdateFloatingCoordLabel(nx, ny);
            if (committed)
            {
                _floatingPosThrottle.Flush((nx, ny));
            }
            else
            {
                _floatingPosThrottle.Push((nx, ny));
            }
        };
        Grid.SetRow(_miniStage, 0);
        _rootGrid.Children.Add(_miniStage);

        // Row 1: Thin scrollable cards column
        var scrollViewer = new StudioThinScrollViewer(new Thickness(24, 2, 24, 22));
        var cardsStack = new StackPanel();

        // --- Card 1: 停靠模式与自由药丸 ---
        var dockCard = new SectionCard("停靠模式与自由定位", "支持屏幕下沿吸附、顶部刘海式吸附与任意位置自由拖拽药丸");
        _dockSegmented = new StudioSegmented<IslandDockMode>(
            new[]
            {
                new StudioSegmentOption<IslandDockMode>("下吸附 · 默认", IslandDockMode.Bottom, "下吸附"),
                new StudioSegmentOption<IslandDockMode>("上吸附", IslandDockMode.Top, "上吸附"),
                new StudioSegmentOption<IslandDockMode>("自由灵动药丸", IslandDockMode.Floating, "自由药丸")
            },
            initialScene.Settings.Appearance.DockMode);
        _dockSegmented.UserValueSelected += mode => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { DockMode = mode }
        });
        dockCard.AddRow(SettingRow.Stacked("词岛停靠位置", _dockSegmented));

        _floatingSubPanel = new StackPanel();
        _floatingSubPanel.Children.Add(new Border
        {
            Height = 1,
            Background = WinShunStudioTokens.RowDividerBrush,
            Margin = new Thickness(0, 4, 0, 4)
        });

        _floatingLockToggle = new StudioToggleSwitch(initialScene.Settings.Appearance.FloatingLocked);
        _floatingLockToggle.UserToggled += locked => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { FloatingLocked = locked }
        });
        _floatingLockSubtitle = new TextBlock();
        _floatingSubPanel.Children.Add(SettingRow.Inline(
            "锁定自由药丸位置",
            _floatingLockToggle,
            subtitleOutRef: _floatingLockSubtitle));

        _floatingSubPanel.Children.Add(new Border
        {
            Height = 1,
            Background = WinShunStudioTokens.RowDividerBrush,
            Margin = new Thickness(0, 2, 0, 2)
        });

        var resetRightStack = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _floatingPositionReadout = new TextBlock
        {
            FontSize = 12,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        resetRightStack.Children.Add(_floatingPositionReadout);

        _resetFloatingBtn = StudioWidgets.CreateButton(
            "重置药丸回屏幕居中",
            () => _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ResetFloatingPosition)),
            StudioButtonVariant.Secondary,
            StudioIcons.Reset,
            compact: true);
        resetRightStack.Children.Add(_resetFloatingBtn);

        _floatingSubPanel.Children.Add(SettingRow.Inline(
            "自由药丸坐标",
            resetRightStack,
            "可在上方微缩舞台或真实桌面上直接拖动未锁定的药丸"));
        dockCard.AddRow(_floatingSubPanel, withTopDivider: false);

        _monitorDropdown = new StudioDropdown<string>(StringComparer.Ordinal);
        _monitorDropdown.UserSelected += rawId =>
        {
            string? targetId = string.IsNullOrEmpty(rawId) ? null : rawId;
            _writer.Write(s => s with
            {
                Behavior = s.Behavior with { TargetMonitorId = targetId },
                Appearance = s.Appearance with { FloatingMonitorId = null }
            });
        };
        dockCard.AddRow(SettingRow.Inline("目标显示器", _monitorDropdown, "选择灵动词岛呈现的物理屏幕"));

        _monitorWarningBar = new StudioInfoBar("", StudioBadgeKind.Warning) { Visibility = Visibility.Collapsed };
        dockCard.AddRow(_monitorWarningBar, withTopDivider: false);
        cardsStack.Children.Add(dockCard);

        // --- Card 2: 玻璃形态与悬停闪避 ---
        var silhouetteCard = new SectionCard("玻璃形态与悬停闪避", "紧贴物理屏幕边缘的无耳玻璃坞，或带 1px 微光锚线的磁吸胶囊");

        _shapeSegmented = new StudioSegmented<GlassShape>(
            new[]
            {
                new StudioSegmentOption<GlassShape>("齐边无耳玻璃坞 (A · 默认)", GlassShape.FlushBottomTab, "齐边玻璃坞 A"),
                new StudioSegmentOption<GlassShape>("磁吸微缝胶囊 (B)", GlassShape.MicroGapPill, "微缝胶囊 B")
            },
            initialScene.Settings.Appearance.Shape);
        _shapeSegmented.UserValueSelected += shape => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { Shape = shape }
        });
        silhouetteCard.AddRow(SettingRow.Stacked("边框玻璃轮廓", _shapeSegmented));

        _shapeNoteText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = WinShunStudioTokens.TertiaryTextBrush,
            Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        silhouetteCard.AddRow(_shapeNoteText, withTopDivider: false);

        _vanishSegmented = new StudioSegmented<VanishStyle>(
            new[]
            {
                new StudioSegmentOption<VanishStyle>("缩回边框", VanishStyle.SlideIntoBezel),
                new StudioSegmentOption<VanishStyle>("雾化渐隐", VanishStyle.OpticalDissolve)
            },
            initialScene.Settings.Appearance.Vanish);
        _vanishSegmented.UserValueSelected += vanish => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { Vanish = vanish }
        });
        silhouetteCard.AddRow(SettingRow.Stacked("鼠标移入闪避动效 (0.0ms 物理直穿)", _vanishSegmented));

        _vanishNoteRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 4),
            Visibility = Visibility.Collapsed
        };
        _vanishNoteText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = WinShunStudioTokens.TertiaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        _enableHoverHideLinkBtn = StudioWidgets.CreateButton(
            "前往开启",
            () => _navigateToTab(StudioInitialTab.HotkeysAndBehavior),
            StudioButtonVariant.Ghost,
            compact: true);
        _enableHoverHideLinkBtn.Margin = new Thickness(6, 0, 0, 0);
        _vanishNoteRow.Children.Add(_vanishNoteText);
        _vanishNoteRow.Children.Add(_enableHoverHideLinkBtn);
        silhouetteCard.AddRow(_vanishNoteRow, withTopDivider: false);

        _bezelReflectionToggle = new StudioToggleSwitch(initialScene.Settings.Appearance.BezelReflectionLine);
        _bezelReflectionToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { BezelReflectionLine = on }
        });
        silhouetteCard.AddRow(SettingRow.Inline("边框 1px 微光反射锚线", _bezelReflectionToggle, "磁吸微缝胶囊贴近屏幕边框时的环境微光"));
        cardsStack.Children.Add(silhouetteCard);

        // --- Card 3: 液态玻璃不透明度与清晰度 (#61) ---
        var glassCard = new SectionCard(
            "液态玻璃不透明度与清晰度",
            "仅调节玻璃底面浓淡与模糊；前景歌词、专辑封面与 5 柱频谱永不发灰褪色");

        _opacityPresetChips = new StudioChipBar<int>(
            new (string Label, int Value)[]
            {
                ("20% 冰晶", 20),
                ("35% 轻透", 35),
                ("54% 标准（默认）", 54),
                ("78% 深邃", 78),
                ("100% 纯黑", 100)
            });
        _opacityPresetChips.UserPresetClicked += pct =>
        {
            _opacitySlider.Value = pct;
            _opacityReadout.Text = $"{pct}%";
            _localOverrides = _localOverrides with { GlassOpacityPercent = null };
            _opacityThrottle.Flush(pct);
            PushStageFromLatest(animate: true);
        };
        glassCard.AddRow(SettingRow.Stacked("快捷浓度预设", _opacityPresetChips));

        int initOpacityPct = WinShunStudioTokens.ArgbToOpacityPercent(initialScene.Settings.Appearance.GlassTintArgb);
        _opacityReadout = new TextBlock
        {
            Text = $"{initOpacityPct}%",
            FontSize = 12.5,
            Foreground = WinShunStudioTokens.AccentCyanBrush,
            Width = 48,
            TextAlignment = TextAlignment.Right
        };
        _opacitySlider = new StudioSmoothSlider(0, 100, initOpacityPct, step: 1, defaultValue: 54, snapStops: OpacitySnapStops, snapRadius: 1.5);
        _opacitySlider.UserValueChanging += val =>
        {
            int pct = (int)Math.Round(val);
            _opacityReadout.Text = $"{pct}%";
            SyncOpacityPresetSelection(pct);
            _localOverrides = _localOverrides with { GlassOpacityPercent = pct };
            PushStageFromLatest(animate: false);
            _opacityThrottle.Push(pct);
        };
        _opacitySlider.UserValueCommitted += val =>
        {
            int pct = (int)Math.Round(val);
            _opacityReadout.Text = $"{pct}%";
            SyncOpacityPresetSelection(pct);
            _localOverrides = _localOverrides with { GlassOpacityPercent = null };
            _opacityThrottle.Flush(pct);
        };
        glassCard.AddRow(SettingRow.Stacked(
            "玻璃底色不透明度 (0% ~ 100%)",
            _opacitySlider,
            "双击滑块可恢复 54% 默认烟熏液态玻璃；100% 为经典纯黑无模糊零开销模式",
            headerRight: _opacityReadout));

        _glassBlurToggle = new StudioToggleSwitch(initialScene.Settings.Appearance.GlassBlurEnabled);
        _glassBlurToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { GlassBlurEnabled = on }
        });
        glassCard.AddRow(SettingRow.Inline(
            "液态毛玻璃模糊（Acrylic Blur）",
            _glassBlurToggle,
            "关闭后在低不透明度下呈现纯粹无背景悬浮描边歌词"));

        _adaptiveBrightToggle = new StudioToggleSwitch(initialScene.Settings.Appearance.AdaptiveBrightBackdropTint);
        _adaptiveBrightToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { AdaptiveBrightBackdropTint = on }
        });
        glassCard.AddRow(SettingRow.Inline(
            "亮色背景自适应护眼加深",
            _adaptiveBrightToggle,
            "浅色网页或白底编辑器上方自动微幅加深玻璃底色以保障对比度"));

        _transparencyOffInfoBar = new StudioInfoBar(
            "Windows 系统当前已关闭透明效果，词岛将以纯色底渲染。",
            StudioBadgeKind.Warning)
        {
            Visibility = Visibility.Collapsed
        };
        glassCard.AddRow(_transparencyOffInfoBar, withTopDivider: false);
        cardsStack.Children.Add(glassCard);

        // --- Card 4: 缩放比例与视觉元素 ---
        var scaleCard = new SectionCard("缩放比例与视觉元素", "以 100% 标准尺寸为基准，支持预设档位与无级平滑调节");

        _scalePresets = new StudioSegmented<int>(
            new[]
            {
                new StudioSegmentOption<int>("90% 紧凑", 90, "90%"),
                new StudioSegmentOption<int>("100% 标准", 100, "100%"),
                new StudioSegmentOption<int>("110% 适中", 110, "110%"),
                new StudioSegmentOption<int>("120% 舒展", 120, "120%"),
                new StudioSegmentOption<int>("135% 醒目", 135, "135%"),
                new StudioSegmentOption<int>("150% 大号", 150, "150%")
            },
            initialScene.Settings.Appearance.ScalePercent);
        _scalePresets.UserValueSelected += pct =>
        {
            _scaleSlider.Value = pct;
            _scaleReadout.Text = $"{pct}%";
            _localOverrides = _localOverrides with { ScalePercent = null };
            _scaleThrottle.Flush(pct);
            PushStageFromLatest(animate: true);
        };
        scaleCard.AddRow(SettingRow.Stacked("常用尺寸预设", _scalePresets));

        _scaleReadout = new TextBlock
        {
            Text = $"{initialScene.Settings.Appearance.ScalePercent}%",
            FontSize = 12.5,
            Foreground = WinShunStudioTokens.AccentCyanBrush,
            Width = 52,
            TextAlignment = TextAlignment.Right
        };
        _scaleSlider = new StudioSmoothSlider(
            85,
            160,
            initialScene.Settings.Appearance.ScalePercent,
            step: 1,
            defaultValue: 100,
            snapStops: ScaleSnapStops,
            snapRadius: 1.5);
        _scaleSlider.UserValueChanging += val =>
        {
            int pct = (int)Math.Round(val);
            _scaleReadout.Text = $"{pct}%";
            _scalePresets.SelectedValue = ScalePresetValues.Contains(pct) ? pct : -1;
            _localOverrides = _localOverrides with { ScalePercent = pct };
            PushStageFromLatest(animate: false);
            _scaleThrottle.Push(pct);
        };
        _scaleSlider.UserValueCommitted += val =>
        {
            int pct = (int)Math.Round(val);
            _scaleReadout.Text = $"{pct}%";
            _scalePresets.SelectedValue = ScalePresetValues.Contains(pct) ? pct : -1;
            _localOverrides = _localOverrides with { ScalePercent = null };
            _scaleThrottle.Flush(pct);
        };
        scaleCard.AddRow(SettingRow.Stacked(
            "精细缩放滑块 (85% ~ 160%)",
            _scaleSlider,
            "双击滑块圆点可快速复位至 100% 标准比例",
            headerRight: _scaleReadout));

        _coverArtToggle = new StudioToggleSwitch(initialScene.Settings.Appearance.ShowCoverArt);
        _coverArtToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { ShowCoverArt = on }
        });
        scaleCard.AddRow(SettingRow.Inline("左侧显示圆角专辑封面", _coverArtToggle));

        _spectrumToggle = new StudioToggleSwitch(initialScene.Settings.Appearance.ShowSpectrum);
        _spectrumToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { ShowSpectrum = on }
        });
        scaleCard.AddRow(SettingRow.Inline("右侧显示 5 柱实时音频频谱", _spectrumToggle, "暂停或隐身时自动零唤醒休眠 WASAPI 采集"));

        _spectrumAccentSegmented = new StudioSegmented<AccentMode>(
            new[]
            {
                new StudioSegmentOption<AccentMode>("封面智能取色", AccentMode.CoverAccent, "封面取色"),
                new StudioSegmentOption<AccentMode>("纯净中性白", AccentMode.NeutralGlass, "中性白")
            },
            initialScene.Settings.Appearance.SpectrumAccent);
        _spectrumAccentSegmented.UserValueSelected += mode => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { SpectrumAccent = mode }
        });
        scaleCard.AddRow(SettingRow.Inline("频谱色彩风格", _spectrumAccentSegmented, indentDependent: true));

        cardsStack.Children.Add(scaleCard);
        scrollViewer.Content = cardsStack;
        Grid.SetRow(scrollViewer, 1);
        _rootGrid.Children.Add(scrollViewer);
    }

    public UIElement RootElement => _rootGrid;

    public void SetPageActive(bool active) => _miniStage.SetStageActive(active);

    public void Apply(StudioSceneSnapshot snapshot, StudioDirtyFlags dirty)
    {
        _latestScene = snapshot.Scene;
        if ((dirty & (StudioDirtyFlags.Settings | StudioDirtyFlags.Environment)) == 0)
        {
            return;
        }

        AppearanceSettings app = snapshot.Scene.Settings.Appearance;
        BehaviorSettings beh = snapshot.Scene.Settings.Behavior;
        EnvironmentSnapshot env = snapshot.Scene.Environment;

        _dockSegmented.SelectedValue = app.DockMode;
        bool isFloating = app.DockMode == IslandDockMode.Floating;
        _floatingSubPanel.Visibility = isFloating ? Visibility.Visible : Visibility.Collapsed;
        _floatingLockToggle.IsOn = app.FloatingLocked;
        _floatingLockSubtitle.Text = app.FloatingLocked
            ? "已锁定 · 0.0ms 物理鼠标直穿，移入时触发雾化闪避"
            : "未锁定 · 可在上方舞台或桌面上直接拖动定位（此时不穿透、不闪避）";

        double nx = app.FloatingNormalizedX ?? AppearanceSettings.DefaultFloatingNormalizedX;
        double ny = app.FloatingNormalizedY ?? AppearanceSettings.DefaultFloatingNormalizedY;
        if (!_miniStage.IsDraggingPill)
        {
            UpdateFloatingCoordLabel(nx, ny);
        }

        _resetFloatingBtn.IsEnabled = isFloating;

        // Monitor dropdown
        RebuildMonitorDropdown(app, beh, env);

        // Shape & Vanish
        _shapeSegmented.SelectedValue = app.Shape;
        _shapeSegmented.IsEnabled = !isFloating;
        if (isFloating)
        {
            _shapeNoteText.Text = "自由灵动药丸固定采用完整胶囊轮廓（R = H/2）；切回上/下吸附后自动恢复此选择。";
            _shapeNoteText.Visibility = Visibility.Visible;
        }
        else
        {
            _shapeNoteText.Visibility = Visibility.Collapsed;
        }

        _vanishSegmented.SelectedValue = app.Vanish;
        bool vanishSelectable = !isFloating && beh.HoverHide;
        _vanishSegmented.IsEnabled = vanishSelectable;
        if (isFloating)
        {
            _vanishNoteText.Text = "自由灵动药丸无屏幕边框可缩回，锁定状态下固定采用雾化渐隐。";
            _enableHoverHideLinkBtn.Visibility = Visibility.Collapsed;
            _vanishNoteRow.Visibility = Visibility.Visible;
        }
        else if (!beh.HoverHide)
        {
            _vanishNoteText.Text = "鼠标移入自动隐身避让当前已关闭。";
            _enableHoverHideLinkBtn.Visibility = Visibility.Visible;
            _vanishNoteRow.Visibility = Visibility.Visible;
        }
        else
        {
            _vanishNoteRow.Visibility = Visibility.Collapsed;
        }

        _bezelReflectionToggle.IsOn = app.BezelReflectionLine;
        _bezelReflectionToggle.IsEnabled = !isFloating && app.Shape == GlassShape.MicroGapPill;

        // Glass Opacity & Blur
        if (!_opacitySlider.IsUserInteracting)
        {
            int opacityPct = WinShunStudioTokens.ArgbToOpacityPercent(app.GlassTintArgb);
            _opacitySlider.Value = opacityPct;
            _opacityReadout.Text = $"{opacityPct}%";
            SyncOpacityPresetSelection(opacityPct);
        }
        _glassBlurToggle.IsOn = app.GlassBlurEnabled;
        _adaptiveBrightToggle.IsOn = app.AdaptiveBrightBackdropTint;
        _transparencyOffInfoBar.Visibility = env.TransparencyEffectsAllowed ? Visibility.Collapsed : Visibility.Visible;

        // Scale & Elements
        if (!_scaleSlider.IsUserInteracting)
        {
            _scaleSlider.Value = app.ScalePercent;
            _scaleReadout.Text = $"{app.ScalePercent}%";
            _scalePresets.SelectedValue = ScalePresetValues.Contains(app.ScalePercent) ? app.ScalePercent : -1;
        }

        _coverArtToggle.IsOn = app.ShowCoverArt;
        _spectrumToggle.IsOn = app.ShowSpectrum;
        _spectrumAccentSegmented.IsEnabled = app.ShowSpectrum;
        _spectrumAccentSegmented.SelectedValue = app.SpectrumAccent;

        PushStageFromLatest(animate: true);
    }

    private void SyncOpacityPresetSelection(int pct)
    {
        int? match = null;
        foreach (int p in OpacityPresetValues)
        {
            if (p == pct)
            {
                match = p;
                break;
            }
        }
        _opacityPresetChips.SetActiveSingle(match ?? -1);
    }

    private void UpdateFloatingCoordLabel(double nx, double ny)
    {
        _floatingPositionReadout.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"X {nx * 100:0}% · Y {ny * 100:0}%");
    }

    private void RebuildMonitorDropdown(AppearanceSettings app, BehaviorSettings beh, EnvironmentSnapshot env)
    {
        string effectiveId = SceneCoordinator.ResolveEffectiveMonitorId(new AppSettings(app, beh, _latestScene.Settings.Media, _latestScene.Settings.Lyrics, _latestScene.Settings.Hotkeys)) ?? string.Empty;

        var items = new List<(string Label, string Value)>
        {
            ("自动跟随主屏", string.Empty)
        };

        bool foundEffective = string.IsNullOrEmpty(effectiveId);
        for (int i = 0; i < env.Monitors.Count; i++)
        {
            MonitorDescriptor m = env.Monitors[i];
            int scalePct = (int)Math.Round(m.ScaleFactor * 100.0);
            string primaryTag = m.IsPrimary ? " · 主屏" : string.Empty;
            string label = $"{i + 1} · {m.Label} ({m.MonitorBoundsPx.Width}×{m.MonitorBoundsPx.Height} · {scalePct}%{primaryTag})";
            items.Add((label, m.Id));
            if (string.Equals(m.Id, effectiveId, StringComparison.Ordinal))
            {
                foundEffective = true;
            }
        }

        if (!foundEffective && !string.IsNullOrEmpty(effectiveId))
        {
            items.Add(($"{effectiveId}（未连接）", effectiveId));
            _monitorWarningBar.Update("所选目标显示器当前未连接，词岛已临时回落至主显示器。", StudioBadgeKind.Warning);
            _monitorWarningBar.Visibility = Visibility.Visible;
        }
        else
        {
            _monitorWarningBar.Visibility = Visibility.Collapsed;
        }

        _monitorDropdown.SetItems(items, effectiveId);
        _monitorDropdown.IsEnabled = env.Monitors.Count > 1 || !foundEffective;
    }

    private void PushStageFromLatest(bool animate)
    {
        StagePreviewState st = StagePreviewState.From(
            _latestScene.Settings.Appearance,
            _latestScene.Settings.Behavior,
            _latestScene.Environment,
            _localOverrides);
        _miniStage.Apply(st, animate);
    }

    public void Dispose() => _miniStage.Dispose();
}
