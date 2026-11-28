#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Sill.App.Services;
using Sill.App.UI.Controls;
using Sill.Contracts;

using ThemeMode = Sill.Contracts.ThemeMode;
using WpfButton = System.Windows.Controls.Button;
using WpfClipboard = System.Windows.Clipboard;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Sill.App.UI.Pages;

/// <summary>
/// Page 6: 关于 Sill — Crisp resolution-independent vector brand mark, v0.2.0, Apache-2.0,
/// GitHub bjcdeshu/Sill link, 1-click open config/cache folder, and live rendering diagnostics.
/// </summary>
public sealed class AboutPage : IStudioPage
{
    public const string OfficialGitHubUrl = "https://github.com/bjcdeshu/Sill";

    private readonly SceneCoordinator _coordinator;
    private readonly StudioThinScrollViewer _scrollViewer;

    private readonly TextBlock _monitorDiagValue;
    private readonly TextBlock _dpiDiagValue;
    private readonly TextBlock _dockDiagValue;
    private readonly TextBlock _backdropDiagValue;
    private readonly TextBlock _clockDiagValue;
    private readonly TextBlock _visibilityDiagValue;
    private readonly TextBlock _copyConfirmText;

    private OverlayScene _latestScene;

    public AboutPage(SceneCoordinator coordinator, OverlayScene initialScene)
    {
        _coordinator = coordinator;
        _latestScene = initialScene;

        _scrollViewer = new StudioThinScrollViewer(new Thickness(24, 6, 24, 22));
        var cardsStack = new StackPanel();

        // --- Card 1: 品牌标志与开源许可 ---
        var brandCard = new SectionCard("关于 Sill", "Windows 11 240Hz 液态玻璃灵动词岛 · 零焦点侵扰桌面歌词伴侣");

        var heroGrid = new Grid { Margin = new Thickness(0, 4, 0, 10) };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var emblem = new SillEmblemVisual(64.0)
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(emblem, 0);
        heroGrid.Children.Add(emblem);

        var metaStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleBadgesRow = new WrapPanel { Orientation = WpfOrientation.Horizontal };
        titleBadgesRow.Children.Add(new TextBlock
        {
            Text = "Sill",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = WinShunStudioTokens.PrimaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        });
        titleBadgesRow.Children.Add(new StudioBadge($"v{ResolveDisplayVersion()}", StudioBadgeKind.Accent)
        {
            Margin = new Thickness(0, 0, 6, 0)
        });
        titleBadgesRow.Children.Add(new StudioBadge("Apache-2.0", StudioBadgeKind.Neutral));
        metaStack.Children.Add(titleBadgesRow);

        metaStack.Children.Add(new TextBlock
        {
            Text = "原生 DirectComposition HostBackdrop 液态毛玻璃 · 240Hz 逐字卡拉OK · 0.0ms 物理鼠标直穿",
            FontSize = 12,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });

        metaStack.Children.Add(new TextBlock
        {
            Text = $"开源仓库：{OfficialGitHubUrl}",
            FontSize = 11.5,
            Foreground = WinShunStudioTokens.TertiaryTextBrush,
            Margin = new Thickness(0, 3, 0, 0)
        });

        Grid.SetColumn(metaStack, 2);
        heroGrid.Children.Add(metaStack);
        brandCard.AddRow(heroGrid);

        var actionButtonsWrap = new WrapPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 6, 0, 2) };
        WpfButton githubBtn = StudioWidgets.CreateButton(
            "访问 GitHub 仓库 (bjcdeshu/Sill)",
            () => OpenShellTargetSafe(OfficialGitHubUrl),
            StudioButtonVariant.Primary,
            StudioIcons.ExternalLink);
        githubBtn.Margin = new Thickness(0, 0, 8, 6);
        actionButtonsWrap.Children.Add(githubBtn);

        WpfButton openDataFolderBtn = StudioWidgets.CreateButton(
            "打开本地配置与歌词缓存目录",
            () =>
            {
                try
                {
                    Directory.CreateDirectory(_coordinator.DataRoot);
                    OpenShellTargetSafe(_coordinator.DataRoot);
                }
                catch
                {
                }
            },
            StudioButtonVariant.Secondary,
            StudioIcons.Folder);
        openDataFolderBtn.Margin = new Thickness(0, 0, 8, 6);
        actionButtonsWrap.Children.Add(openDataFolderBtn);

        brandCard.AddRow(actionButtonsWrap);
        cardsStack.Children.Add(brandCard);

        // --- Card 2: 渲染管线与环境实时状态 ---
        _copyConfirmText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = WinShunStudioTokens.SuccessBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Visibility = Visibility.Collapsed
        };

        var headerRightWrap = new StackPanel { Orientation = WpfOrientation.Horizontal };
        headerRightWrap.Children.Add(_copyConfirmText);
        WpfButton copyDiagBtn = StudioWidgets.CreateButton(
            "复制诊断信息",
            CopyDiagnosticsToClipboard,
            StudioButtonVariant.Ghost,
            StudioIcons.Copy,
            compact: true);
        headerRightWrap.Children.Add(copyDiagBtn);

        var diagCard = new SectionCard(
            "渲染管线与运行环境状态",
            "实时反映 PerMonitorV2 显示器参数、合成背景模糊与 SMTC 时钟源状态",
            headerRight: headerRightWrap);

        diagCard.AddRow(BuildDiagRow("目标显示器", out _monitorDiagValue));
        diagCard.AddRow(BuildDiagRow("DPI 缩放比例", out _dpiDiagValue));
        diagCard.AddRow(BuildDiagRow("当前停靠与玻璃形态", out _dockDiagValue));
        diagCard.AddRow(BuildDiagRow("毛玻璃背景合成", out _backdropDiagValue));
        diagCard.AddRow(BuildDiagRow("媒体时间轴时钟源", out _clockDiagValue));
        diagCard.AddRow(BuildDiagRow("词岛可见性状态", out _visibilityDiagValue));

        cardsStack.Children.Add(diagCard);
        _scrollViewer.Content = cardsStack;
    }

    public UIElement RootElement => _scrollViewer;

    public void SetPageActive(bool active)
    {
        if (active)
        {
            RefreshDiagnostics(_latestScene);
        }
    }

    public void Apply(StudioSceneSnapshot snapshot, StudioDirtyFlags dirty)
    {
        _latestScene = snapshot.Scene;
        if ((dirty & (StudioDirtyFlags.Settings | StudioDirtyFlags.Environment | StudioDirtyFlags.Media | StudioDirtyFlags.Suppression)) != 0)
        {
            RefreshDiagnostics(snapshot.Scene);
        }
    }

    internal static string ResolveDisplayVersion()
    {
        string? raw = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(raw))
        {
            int plus = raw.IndexOf('+');
            string clean = plus > 0 ? raw[..plus] : raw;
            if (!clean.StartsWith("0.1.", StringComparison.Ordinal))
            {
                return clean;
            }
        }
        return "0.2.0";
    }

    private void RefreshDiagnostics(OverlayScene scene)
    {
        MonitorDescriptor? mon = scene.Environment.TargetMonitor;
        if (mon is not null)
        {
            _monitorDiagValue.Text = $"{mon.Label} ({mon.MonitorBoundsPx.Width}×{mon.MonitorBoundsPx.Height} px)";
            int scalePct = (int)Math.Round(mon.ScaleFactor * 100.0);
            _dpiDiagValue.Text = $"{mon.Dpi} DPI ({scalePct}% · PerMonitorV2)";
        }
        else
        {
            _monitorDiagValue.Text = "主显示器";
            _dpiDiagValue.Text = "96 DPI (100%)";
        }

        AppearanceSettings app = scene.Settings.Appearance;
        string themeLabel = app.Theme switch
        {
            ThemeMode.Light => "浅色",
            ThemeMode.Dark => "深色",
            _ => SillTheme.IsLight(app, scene.Environment, ThemeSurface.Island) ? "跟随系统（浅色）" : "跟随系统（深色）"
        };
        string dockLabel = app.DockMode switch
        {
            IslandDockMode.Top => "上吸附",
            IslandDockMode.Floating => "灵动药丸",
            _ => "下吸附（默认）"
        };
        string shapeLabel = app.DockMode == IslandDockMode.Floating
            ? "全胶囊 R=H/2"
            : (app.Shape == GlassShape.FlushBottomTab ? "齐边无耳玻璃坞 A" : "磁吸微缝胶囊 B");
        int opacityPct = SillTheme.GlassOpacityPercent(app.GlassTintArgb);
        _dockDiagValue.Text = $"{themeLabel} · {dockLabel} · {shapeLabel} · 缩放 {app.ScalePercent}% · 底色 {opacityPct}%";

        OverlayActivity activity = _coordinator.CurrentOverlayActivity;
        if (!app.GlassBlurEnabled || opacityPct >= 98)
        {
            _backdropDiagValue.Text = opacityPct >= 98 ? "100% 纯色不透明模式（零模糊开销）" : "已手动关闭毛玻璃模糊";
        }
        else if (!scene.Environment.TransparencyEffectsAllowed)
        {
            _backdropDiagValue.Text = "系统透明效果已关闭（自动降级纯色底）";
        }
        else if (activity.HasLiveHostBackdrop)
        {
            _backdropDiagValue.Text = "DirectComposition HostBackdrop 实时生效";
        }
        else
        {
            _backdropDiagValue.Text = "待机中（词岛显示时激活合成背景）";
        }

        _clockDiagValue.Text = PlayersAndFilteringPage.FormatClockQuality(scene.Media.Clock.Quality);
        _visibilityDiagValue.Text = FormatSuppressionSummary(scene.Suppression);
    }

    private void CopyDiagnosticsToClipboard()
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Sill v{ResolveDisplayVersion()} Diagnostics");
            sb.AppendLine($"Monitor: {_monitorDiagValue.Text}");
            sb.AppendLine($"DPI: {_dpiDiagValue.Text}");
            sb.AppendLine($"Dock & Glass: {_dockDiagValue.Text}");
            sb.AppendLine($"Backdrop: {_backdropDiagValue.Text}");
            sb.AppendLine($"Clock: {_clockDiagValue.Text}");
            sb.AppendLine($"Visibility: {_visibilityDiagValue.Text}");
            sb.AppendLine($"DataRoot: {_coordinator.DataRoot}");
            WpfClipboard.SetText(sb.ToString());
            _copyConfirmText.Text = "已复制 ✓";
            _copyConfirmText.Visibility = Visibility.Visible;
        }
        catch
        {
        }
    }

    private static string FormatSuppressionSummary(SuppressionFlags flags)
    {
        if (flags == SuppressionFlags.None)
        {
            return "正常显示";
        }

        var reasons = new List<string>(4);
        if ((flags & SuppressionFlags.ManualHidden) != 0) reasons.Add("手动隐藏");
        if ((flags & SuppressionFlags.PlayerBlocked) != 0) reasons.Add("音源被规则拦截");
        if ((flags & SuppressionFlags.FullscreenApp) != 0) reasons.Add("全屏应用自动避让");
        if ((flags & SuppressionFlags.DisplayOff) != 0) reasons.Add("显示器休眠");
        if ((flags & SuppressionFlags.SessionLocked) != 0) reasons.Add("系统锁屏");
        if ((flags & SuppressionFlags.NoActiveTrack) != 0) reasons.Add("等待音乐播放");
        if ((flags & SuppressionFlags.PausedTimeout) != 0) reasons.Add("暂停超时隐身");
        return $"静默隐藏中（{string.Join("、", reasons)}）";
    }

    private static UIElement BuildDiagRow(string key, out TextBlock valueOut)
    {
        var grid = new Grid { MinHeight = 32 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var k = new TextBlock
        {
            Text = key,
            FontSize = 12.5,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(k, 0);
        grid.Children.Add(k);

        valueOut = new TextBlock
        {
            FontSize = 12.5,
            Foreground = WinShunStudioTokens.PrimaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(valueOut, 1);
        grid.Children.Add(valueOut);

        return grid;
    }

    private static void OpenShellTargetSafe(string urlOrPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(urlOrPath) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    public void Dispose() { }
}
