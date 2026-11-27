#nullable enable
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Sill.App.UI.Controls;
using Sill.Contracts;

using WpfButton = System.Windows.Controls.Button;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Sill.App.UI.Pages;

/// <summary>
/// Page 2: 歌词与律动 — 240Hz Word Karaoke, -1px float, soft shine, Single/Two-line,
/// Translation/Romaji, Simplified Chinese, Max width 720 DIP, and Global Offset ±100ms/±500ms.
/// </summary>
public sealed class LyricsAndMotionPage : IStudioPage
{
    private readonly StudioSettingsWriter _writer;
    private readonly Action<StudioInitialTab> _navigateToTab;

    private readonly StudioThinScrollViewer _scrollViewer;
    private readonly StudioToggleSwitch _karaokeMasterToggle;
    private readonly StudioToggleSwitch _karaokeFloatToggle;
    private readonly StudioToggleSwitch _karaokeShineToggle;
    private readonly StudioToggleSwitch _karaokeEasingToggle;
    private readonly StudioToggleSwitch _preferWordSyncedToggle;

    private readonly StudioSegmented<bool> _contentModeSegmented;
    private readonly StudioSegmented<bool> _lineCountSegmented;
    private readonly StudioSegmented<SecondLineMode> _secondLineModeSegmented;
    private readonly StudioToggleSwitch _hideTranslationToggle;
    private readonly StudioToggleSwitch _hideRomanizationToggle;
    private readonly StudioInfoBar _secondLineConflictBar;

    private readonly StudioToggleSwitch _simplifiedToggle;
    private readonly StudioSmoothSlider _maxWidthSlider;
    private readonly TextBlock _maxWidthReadout;
    private readonly ThrottledSettingChannel<int> _maxWidthThrottle;

    private readonly TextBlock _globalOffsetReadout;

    public LyricsAndMotionPage(
        StudioSettingsWriter writer,
        Action<StudioInitialTab> navigateToTab,
        OverlayScene initialScene)
    {
        _writer = writer;
        _navigateToTab = navigateToTab;

        _maxWidthThrottle = _writer.CreateThrottledChannel<int>((s, w) => s with
        {
            Appearance = s.Appearance with { MaxIslandWidthDip = w }
        });

        _scrollViewer = new StudioThinScrollViewer(new Thickness(24, 6, 24, 22));
        var cardsStack = new StackPanel();

        // --- Card 1: 240Hz 逐字卡拉OK律动 ---
        var karaokeCard = new SectionCard("240Hz 逐字律动与扫词", "高精度 QPC 硬件时钟驱动，亚毫秒级逐字推进");
        AppearanceSettings app = initialScene.Settings.Appearance;

        _karaokeMasterToggle = new StudioToggleSwitch(app.KaraokeEnabled);
        _karaokeMasterToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { KaraokeEnabled = on }
        });
        karaokeCard.AddRow(SettingRow.Inline("启用 240Hz 逐字扫词", _karaokeMasterToggle, "关闭后以整句高亮方式切换歌词"));

        _karaokeFloatToggle = new StudioToggleSwitch(app.KaraokeFloat);
        _karaokeFloatToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { KaraokeFloat = on }
        });
        karaokeCard.AddRow(SettingRow.Inline("当前演唱字 -1px 轻盈微浮", _karaokeFloatToggle, indentDependent: true));

        _karaokeShineToggle = new StudioToggleSwitch(app.KaraokeWordShine);
        _karaokeShineToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { KaraokeWordShine = on }
        });
        karaokeCard.AddRow(SettingRow.Inline("扫词边缘柔光高光", _karaokeShineToggle, indentDependent: true));

        _karaokeEasingToggle = new StudioToggleSwitch(app.KaraokeChineseEasing);
        _karaokeEasingToggle.UserToggled += on => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { KaraokeChineseEasing = on }
        });
        karaokeCard.AddRow(SettingRow.Inline("中文长音单字自然延音缓动", _karaokeEasingToggle, indentDependent: true));

        _preferWordSyncedToggle = new StudioToggleSwitch(initialScene.Settings.Lyrics.PreferWordSynced);
        _preferWordSyncedToggle.UserToggled += on => _writer.Write(s => s with
        {
            Lyrics = s.Lyrics with { PreferWordSynced = on }
        });
        karaokeCard.AddRow(SettingRow.Inline("优先采用逐字时间轴歌词 (YRC / QRC / KRC)", _preferWordSyncedToggle, "在同曲高匹配度候选中优先选择逐字同步版本"));
        cardsStack.Children.Add(karaokeCard);

        // --- Card 2: 行数、翻译与音译 ---
        var layoutCard = new SectionCard("行布局与双语对照", "定制单行纯粹原词，或双行中文翻译 / 罗马音对照");

        _contentModeSegmented = new StudioSegmented<bool>(
            new[]
            {
                new StudioSegmentOption<bool>("显示动态歌词", false),
                new StudioSegmentOption<bool>("仅显示歌曲与歌手信息", true)
            },
            app.ShowTrackInfoOnly);
        _contentModeSegmented.UserValueSelected += trackOnly => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { ShowTrackInfoOnly = trackOnly }
        });
        layoutCard.AddRow(SettingRow.Stacked("词岛主内容", _contentModeSegmented));

        _lineCountSegmented = new StudioSegmented<bool>(
            new[]
            {
                new StudioSegmentOption<bool>("单行极简 · 默认", false),
                new StudioSegmentOption<bool>("双行对照显示", true)
            },
            app.TwoLines);
        _lineCountSegmented.UserValueSelected += twoLines => _writer.Write(s =>
        {
            if (!twoLines)
            {
                return s with { Appearance = s.Appearance with { TwoLines = false, Secondary = SecondLineMode.None } };
            }
            SecondLineMode sec = s.Appearance.Secondary == SecondLineMode.None
                ? SecondLineMode.Translation
                : s.Appearance.Secondary;
            bool hideTrans = sec == SecondLineMode.Translation ? false : s.Appearance.HideTranslation;
            bool hideRoma = sec == SecondLineMode.Romanization ? false : s.Appearance.HideRomanization;
            return s with
            {
                Appearance = s.Appearance with
                {
                    TwoLines = true,
                    Secondary = sec,
                    HideTranslation = hideTrans,
                    HideRomanization = hideRoma
                }
            };
        });
        layoutCard.AddRow(SettingRow.Stacked("显示行数", _lineCountSegmented));

        _secondLineModeSegmented = new StudioSegmented<SecondLineMode>(
            new[]
            {
                new StudioSegmentOption<SecondLineMode>("中文翻译", SecondLineMode.Translation),
                new StudioSegmentOption<SecondLineMode>("罗马音 · 音译", SecondLineMode.Romanization),
                new StudioSegmentOption<SecondLineMode>("预显下一句原词", SecondLineMode.NextLyricLine)
            },
            app.Secondary == SecondLineMode.None ? SecondLineMode.Translation : app.Secondary);
        _secondLineModeSegmented.UserValueSelected += mode => _writer.Write(s => s with
        {
            Appearance = s.Appearance with
            {
                Secondary = mode,
                HideTranslation = mode == SecondLineMode.Translation ? false : s.Appearance.HideTranslation,
                HideRomanization = mode == SecondLineMode.Romanization ? false : s.Appearance.HideRomanization
            }
        });
        layoutCard.AddRow(SettingRow.Stacked("第二行副行内容", _secondLineModeSegmented));

        _hideTranslationToggle = new StudioToggleSwitch(app.HideTranslation);
        _hideTranslationToggle.UserToggled += hide => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { HideTranslation = hide }
        });
        layoutCard.AddRow(SettingRow.Inline("隐藏外语歌曲中文翻译", _hideTranslationToggle));

        _hideRomanizationToggle = new StudioToggleSwitch(app.HideRomanization);
        _hideRomanizationToggle.UserToggled += hide => _writer.Write(s => s with
        {
            Appearance = s.Appearance with { HideRomanization = hide }
        });
        layoutCard.AddRow(SettingRow.Inline("隐藏日语罗马音 / 粤语音译", _hideRomanizationToggle));

        _secondLineConflictBar = new StudioInfoBar("", StudioBadgeKind.Warning) { Visibility = Visibility.Collapsed };
        layoutCard.AddRow(_secondLineConflictBar, withTopDivider: false);
        cardsStack.Children.Add(layoutCard);

        // --- Card 3: 简繁转换与最大岛宽 ---
        var textWidthCard = new SectionCard("中文字形与最大宽度上限", "保持桌面优雅比例，超长歌词行在宽度上限内平滑横移");

        _simplifiedToggle = new StudioToggleSwitch(initialScene.Settings.Lyrics.PreferSimplifiedChinese);
        _simplifiedToggle.UserToggled += on => _writer.Write(s => s with
        {
            Lyrics = s.Lyrics with { PreferSimplifiedChinese = on }
        });
        textWidthCard.AddRow(SettingRow.Inline("繁体歌词与曲目自动转简体", _simplifiedToggle, "使用 Windows 原生 LCMapStringEx 零依赖词汇转换"));

        _maxWidthReadout = new TextBlock
        {
            Text = $"{app.MaxIslandWidthDip} DIP",
            FontSize = 12.5,
            Foreground = WinShunStudioTokens.AccentCyanBrush,
            Width = 68,
            TextAlignment = TextAlignment.Right
        };
        _maxWidthSlider = new StudioSmoothSlider(
            360,
            720,
            app.MaxIslandWidthDip,
            step: 20,
            defaultValue: 720,
            snapStops: new double[] { 480, 600, 720 },
            snapRadius: 8);
        _maxWidthSlider.UserValueChanging += val =>
        {
            int w = (int)Math.Round(val);
            _maxWidthReadout.Text = $"{w} DIP";
            _maxWidthThrottle.Push(w);
        };
        _maxWidthSlider.UserValueCommitted += val =>
        {
            int w = (int)Math.Round(val);
            _maxWidthReadout.Text = $"{w} DIP";
            _maxWidthThrottle.Flush(w);
        };
        textWidthCard.AddRow(SettingRow.Stacked(
            "词岛最大宽度上限 (360 ~ 720 DIP)",
            _maxWidthSlider,
            "默认上限为 720 DIP，防止超长歌词遮挡两侧状态区域",
            headerRight: _maxWidthReadout));
        cardsStack.Children.Add(textWidthCard);

        // --- Card 4: 全局时间轴偏移 ---
        var offsetCard = new SectionCard(
            "全局歌词时间偏移",
            "作用于全部歌曲（例如补偿蓝牙耳机固定音频延迟）；单曲独立微调请前往「搜词与迁移」页");

        var offsetControls = new WrapPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        void AddOffsetNudge(string text, int deltaMs, bool reset = false)
        {
            WpfButton b = StudioWidgets.CreateButton(
                text,
                () => _writer.Write(s =>
                {
                    int next = reset ? 0 : Math.Clamp(s.Lyrics.GlobalOffsetMs + deltaMs, -30000, 30000);
                    return s with { Lyrics = s.Lyrics with { GlobalOffsetMs = next } };
                }),
                StudioButtonVariant.Secondary,
                compact: true);
            b.Margin = new Thickness(0, 0, 6, 4);
            offsetControls.Children.Add(b);
        }

        AddOffsetNudge("-500ms", -500);
        AddOffsetNudge("-100ms", -100);
        AddOffsetNudge("重置 0ms", 0, reset: true);
        AddOffsetNudge("+100ms", +100);
        AddOffsetNudge("+500ms", +500);

        _globalOffsetReadout = new TextBlock
        {
            FontSize = 12.5,
            Foreground = WinShunStudioTokens.AccentCyanBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 10, 4)
        };
        offsetControls.Children.Add(_globalOffsetReadout);

        WpfButton perTrackLink = StudioWidgets.CreateButton(
            "前往单曲微调 →",
            () => _navigateToTab(StudioInitialTab.SearchAndMigration),
            StudioButtonVariant.Ghost,
            compact: true);
        perTrackLink.Margin = new Thickness(0, 0, 0, 4);
        offsetControls.Children.Add(perTrackLink);

        offsetCard.AddRow(offsetControls);
        cardsStack.Children.Add(offsetCard);

        _scrollViewer.Content = cardsStack;
    }

    public UIElement RootElement => _scrollViewer;

    public void SetPageActive(bool active) { }

    public void Apply(StudioSceneSnapshot snapshot, StudioDirtyFlags dirty)
    {
        if ((dirty & StudioDirtyFlags.Settings) == 0)
        {
            return;
        }

        AppearanceSettings app = snapshot.Scene.Settings.Appearance;
        LyricSettings lyr = snapshot.Scene.Settings.Lyrics;

        _karaokeMasterToggle.IsOn = app.KaraokeEnabled;
        _karaokeFloatToggle.IsOn = app.KaraokeFloat;
        _karaokeFloatToggle.IsEnabled = app.KaraokeEnabled;
        _karaokeShineToggle.IsOn = app.KaraokeWordShine;
        _karaokeShineToggle.IsEnabled = app.KaraokeEnabled;
        _karaokeEasingToggle.IsOn = app.KaraokeChineseEasing;
        _karaokeEasingToggle.IsEnabled = app.KaraokeEnabled;
        _preferWordSyncedToggle.IsOn = lyr.PreferWordSynced;

        _contentModeSegmented.SelectedValue = app.ShowTrackInfoOnly;
        _lineCountSegmented.SelectedValue = app.TwoLines;
        _lineCountSegmented.IsEnabled = !app.ShowTrackInfoOnly;

        bool secondEnabled = app.TwoLines && !app.ShowTrackInfoOnly;
        _secondLineModeSegmented.IsEnabled = secondEnabled;
        if (app.Secondary != SecondLineMode.None)
        {
            _secondLineModeSegmented.SelectedValue = app.Secondary;
        }

        _hideTranslationToggle.IsOn = app.HideTranslation;
        _hideRomanizationToggle.IsOn = app.HideRomanization;

        if (secondEnabled && app.Secondary == SecondLineMode.Translation && app.HideTranslation)
        {
            _secondLineConflictBar.Update("副行已选择「中文翻译」，但下方开启了「隐藏外语歌曲中文翻译」，副行将留空。", StudioBadgeKind.Warning);
            _secondLineConflictBar.Visibility = Visibility.Visible;
        }
        else if (secondEnabled && app.Secondary == SecondLineMode.Romanization && app.HideRomanization)
        {
            _secondLineConflictBar.Update("副行已选择「罗马音 · 音译」，但下方开启了「隐藏日语罗马音 / 粤语音译」，副行将留空。", StudioBadgeKind.Warning);
            _secondLineConflictBar.Visibility = Visibility.Visible;
        }
        else
        {
            _secondLineConflictBar.Visibility = Visibility.Collapsed;
        }

        _simplifiedToggle.IsOn = lyr.PreferSimplifiedChinese;

        if (!_maxWidthSlider.IsUserInteracting)
        {
            _maxWidthSlider.Value = app.MaxIslandWidthDip;
            _maxWidthReadout.Text = $"{app.MaxIslandWidthDip} DIP";
        }

        int globalMs = lyr.GlobalOffsetMs;
        double sec = globalMs / 1000.0;
        string sign = globalMs > 0 ? "+" : string.Empty;
        _globalOffsetReadout.Text = string.Create(CultureInfo.InvariantCulture, $"当前全局偏移：{sign}{sec:0.0}s ({sign}{globalMs} ms)");
    }

    public void Dispose() { }
}
