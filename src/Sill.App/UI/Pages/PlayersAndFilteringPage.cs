#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using Sill.App.Platform;
using Sill.App.UI.Controls;
using Sill.Contracts;

using WpfButton = System.Windows.Controls.Button;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Sill.App.UI.Pages;

/// <summary>
/// Page 3: 播放器与过滤 — Live detected SMTC sessions with PlayState &amp; Timeline badges,
/// 1-click Pin/Unpin player, Allow browsers, Stock NetEase UIA progress sync toggle,
/// and interactive Per-App Allow/Deny rules table.
/// </summary>
public sealed class PlayersAndFilteringPage : IStudioPage
{
    private static readonly HashSet<string> BuiltInRulePatterns = new(
        MediaSettings.CreateDefault().AppRules.Select(r => r.AppPattern),
        StringComparer.OrdinalIgnoreCase);

    private readonly StudioSettingsWriter _writer;
    private readonly StudioThinScrollViewer _scrollViewer;

    private readonly StackPanel _sessionsHost;
    private readonly StudioToggleSwitch _neteaseUiaToggle;
    private readonly StudioToggleSwitch _allowBrowsersToggle;

    private readonly StudioTextField _rulePatternField;
    private readonly StudioSegmented<RuleAction> _ruleActionSegmented;
    private readonly TextBlock _ruleInputErrorText;
    private readonly StackPanel _rulesListHost;

    private readonly record struct SessionRowSignature(
        string SessionId,
        string AppId,
        string DisplayName,
        PlayState State,
        bool HasReportedTimeline,
        bool IsSelected,
        bool IsPinned,
        ClockQuality SelectedClockQuality);

    private IReadOnlyList<PlayerRule> _currentRules = Array.Empty<PlayerRule>();
    private List<SessionRowSignature>? _lastSessionSignatures;
    private string? _lastOfflinePinnedId;

    public PlayersAndFilteringPage(StudioSettingsWriter writer, OverlayScene initialScene)
    {
        _writer = writer;
        _scrollViewer = new StudioThinScrollViewer(new Thickness(24, 6, 24, 22));
        var cardsStack = new StackPanel();

        // --- Card 1: 实时媒体会话 (SMTC) ---
        var sessionsCard = new SectionCard(
            "实时检测到的媒体会话 (SMTC)",
            "自动按播放状态与音乐软件优先级选定音源；可手动锁定指定播放器");
        _sessionsHost = new StackPanel();
        sessionsCard.AddRow(_sessionsHost);
        cardsStack.Children.Add(sessionsCard);

        // --- Card 2: 音源同步与浏览器支持 ---
        var probesCard = new SectionCard("音源时间轴探针与浏览器过滤", "优化桌面音乐客户端同步精度并拦截网页杂音");

        _neteaseUiaToggle = new StudioToggleSwitch(initialScene.Settings.Media.EnableNetEaseUiaProbe);
        _neteaseUiaToggle.UserToggled += on => _writer.Write(s => s with
        {
            Media = s.Media with { EnableNetEaseUiaProbe = on }
        });
        probesCard.AddRow(SettingRow.Inline(
            "启用网易云音乐 3.x 时间轴只读校准",
            _neteaseUiaToggle,
            "零注入只读增量解析网易云本地事件日志与曲目库，精准对齐起播、暂停、单曲循环与进度拖动"));

        _allowBrowsersToggle = new StudioToggleSwitch(initialScene.Settings.Media.AllowBrowsers);
        _allowBrowsersToggle.UserToggled += on => _writer.Write(s => s with
        {
            Media = s.Media with { AllowBrowsers = on }
        });
        probesCard.AddRow(SettingRow.Inline(
            "允许浏览器媒体会话 (Chrome / Edge / Firefox)",
            _allowBrowsersToggle,
            "开启后支持网页版音乐播放；独立音乐客户端不受此开关影响"));
        cardsStack.Children.Add(probesCard);

        // --- Card 3: 应用黑白名单规则 ---
        WpfButton restoreRulesBtn = StudioWidgets.CreateButton(
            "恢复默认规则",
            () => _writer.Write(s => s with
            {
                Media = s.Media with { AppRules = MediaSettings.CreateDefault().AppRules }
            }),
            StudioButtonVariant.Ghost,
            StudioIcons.Reset,
            compact: true,
            twoStepConfirmText: "确认恢复默认规则？");

        var rulesCard = new SectionCard(
            "应用黑白名单规则 (Allow / Deny)",
            "自上而下匹配进程或包名通配符；内置拦截规则可一键切换为「允许」放行",
            headerRight: restoreRulesBtn);

        var addBar = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        addBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        addBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _rulePatternField = new StudioTextField("输入应用名或通配符，如 *foobar2000* 或 *Bilibili*")
        {
            Margin = new Thickness(0, 0, 8, 0)
        };
        _rulePatternField.EnterPressed += AddCustomRuleFromUser;
        Grid.SetColumn(_rulePatternField, 0);
        addBar.Children.Add(_rulePatternField);

        _ruleActionSegmented = new StudioSegmented<RuleAction>(
            new[]
            {
                new StudioSegmentOption<RuleAction>("拦截", RuleAction.Deny),
                new StudioSegmentOption<RuleAction>("允许", RuleAction.Allow)
            },
            RuleAction.Deny)
        {
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(_ruleActionSegmented, 1);
        addBar.Children.Add(_ruleActionSegmented);

        WpfButton addRuleBtn = StudioWidgets.CreateButton("添加", AddCustomRuleFromUser, StudioButtonVariant.Primary, StudioIcons.Plus);
        Grid.SetColumn(addRuleBtn, 2);
        addBar.Children.Add(addRuleBtn);
        rulesCard.AddRow(addBar);

        _ruleInputErrorText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = WinShunStudioTokens.DangerBrush,
            Margin = new Thickness(2, 0, 0, 6),
            Visibility = Visibility.Collapsed
        };
        rulesCard.AddRow(_ruleInputErrorText, withTopDivider: false);

        _rulesListHost = new StackPanel();
        rulesCard.AddRow(_rulesListHost, withTopDivider: false);

        cardsStack.Children.Add(rulesCard);
        _scrollViewer.Content = cardsStack;
    }

    public UIElement RootElement => _scrollViewer;

    public UIElement? FirstRenderedSessionRow => _sessionsHost.Children.Count > 0 ? _sessionsHost.Children[0] : null;

    public void SetPageActive(bool active) { }

    public void Apply(StudioSceneSnapshot snapshot, StudioDirtyFlags dirty)
    {
        MediaSettings mediaSettings = snapshot.Scene.Settings.Media;

        if ((dirty & (StudioDirtyFlags.Media | StudioDirtyFlags.Settings)) != 0)
        {
            RebuildSessionsList(snapshot.Scene.Media, mediaSettings.PinnedAppId);
        }

        if ((dirty & StudioDirtyFlags.Settings) != 0)
        {
            _neteaseUiaToggle.IsOn = mediaSettings.EnableNetEaseUiaProbe;
            _allowBrowsersToggle.IsOn = mediaSettings.AllowBrowsers;

            if (!_currentRules.SequenceEqual(mediaSettings.AppRules))
            {
                _currentRules = mediaSettings.AppRules;
                RebuildRulesList(_currentRules);
            }
        }
    }

    private void AddCustomRuleFromUser()
    {
        string raw = _rulePatternField.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            ShowRuleError("请输入应用进程名或通配符名称。");
            return;
        }
        if (raw.Length > 64)
        {
            ShowRuleError("规则长度不能超过 64 个字符。");
            return;
        }
        if (raw.All(ch => ch is '*' or '?'))
        {
            ShowRuleError("通配符过于宽泛，会匹配全部应用，请包含具体关键词。");
            return;
        }

        string pattern = (raw.Contains('*') || raw.Contains('?')) ? raw : $"*{raw}*";
        RuleAction action = _ruleActionSegmented.SelectedValue == RuleAction.Allow ? RuleAction.Allow : RuleAction.Deny;

        _ruleInputErrorText.Visibility = Visibility.Collapsed;
        _rulePatternField.Text = string.Empty;

        _writer.Write(s =>
        {
            var next = new List<PlayerRule>(s.Media.AppRules.Count + 1);
            next.Add(new PlayerRule(pattern, action, action));
            foreach (PlayerRule existing in s.Media.AppRules)
            {
                if (!string.Equals(existing.AppPattern, pattern, StringComparison.OrdinalIgnoreCase))
                {
                    next.Add(existing);
                }
            }
            return s with { Media = s.Media with { AppRules = next } };
        });
    }

    private void ShowRuleError(string msg)
    {
        _ruleInputErrorText.Text = msg;
        _ruleInputErrorText.Visibility = Visibility.Visible;
    }

    private void RebuildSessionsList(MediaSnapshot media, string? pinnedAppId)
    {
        var ordered = media.Sessions
            .OrderByDescending(s => string.Equals(s.SessionId, media.SelectedSessionId, StringComparison.Ordinal))
            .ThenByDescending(s => s.State == PlayState.Playing)
            .ThenByDescending(s => s.State == PlayState.Paused)
            .ThenBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var nextSignatures = new List<SessionRowSignature>(ordered.Count);
        bool pinnedMatchedLive = false;
        foreach (SessionSummary s in ordered)
        {
            bool isSelected = string.Equals(s.SessionId, media.SelectedSessionId, StringComparison.Ordinal);
            bool isPinned = !string.IsNullOrWhiteSpace(pinnedAppId) && WildcardPatternMatcher.IsMatch(s.AppId, pinnedAppId);
            if (isPinned) pinnedMatchedLive = true;

            nextSignatures.Add(new SessionRowSignature(
                s.SessionId,
                s.AppId,
                s.DisplayName,
                s.State,
                s.HasReportedTimeline,
                isSelected,
                isPinned,
                isSelected ? media.Clock.Quality : ClockQuality.Unknown));
        }

        string? nextOfflinePinned = (!string.IsNullOrWhiteSpace(pinnedAppId) && !pinnedMatchedLive)
            ? pinnedAppId
            : null;

        // Preserve live Button instances across clock-only 1Hz SMTC timeline updates
        if (_lastSessionSignatures is not null &&
            _lastSessionSignatures.SequenceEqual(nextSignatures) &&
            string.Equals(_lastOfflinePinnedId, nextOfflinePinned, StringComparison.Ordinal))
        {
            return;
        }

        _lastSessionSignatures = nextSignatures;
        _lastOfflinePinnedId = nextOfflinePinned;
        _sessionsHost.Children.Clear();

        foreach (SessionSummary sess in ordered)
        {
            bool isSelected = string.Equals(sess.SessionId, media.SelectedSessionId, StringComparison.Ordinal);
            bool isPinned = !string.IsNullOrWhiteSpace(pinnedAppId) && WildcardPatternMatcher.IsMatch(sess.AppId, pinnedAppId);
            if (isPinned) pinnedMatchedLive = true;

            var rowBorder = new Border
            {
                Background = WinShunStudioTokens.PillTrackBrush,
                BorderBrush = isSelected ? WinShunStudioTokens.AccentSubtleBorderBrush : WinShunStudioTokens.RowDividerBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftStack = new StackPanel();
            var topLine = new WrapPanel { Orientation = WpfOrientation.Horizontal };

            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = sess.State switch
                {
                    PlayState.Playing => WinShunStudioTokens.SuccessBrush,
                    PlayState.Paused => WinShunStudioTokens.WarningBrush,
                    _ => WinShunStudioTokens.TertiaryTextBrush
                },
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            };
            topLine.Children.Add(dot);

            topLine.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(sess.DisplayName) ? sess.AppId : sess.DisplayName,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = WinShunStudioTokens.PrimaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });

            (string stateText, StudioBadgeKind stateKind) = sess.State switch
            {
                PlayState.Playing => ("播放中", StudioBadgeKind.Success),
                PlayState.Paused => ("已暂停", StudioBadgeKind.Warning),
                _ => ("已停止", StudioBadgeKind.Neutral)
            };
            topLine.Children.Add(new StudioBadge(stateText, stateKind) { Margin = new Thickness(0, 0, 6, 0) });

            if (isSelected)
            {
                topLine.Children.Add(new StudioBadge("当前音源", StudioBadgeKind.Accent) { Margin = new Thickness(0, 0, 6, 0) });
            }
            if (isPinned)
            {
                topLine.Children.Add(new StudioBadge("已锁定", StudioBadgeKind.Accent) { Margin = new Thickness(0, 0, 6, 0) });
            }

            string timelineBadgeText = isSelected
                ? FormatClockQuality(media.Clock.Quality)
                : (sess.HasReportedTimeline ? "SMTC 时间轴" : "无时间轴上报");
            topLine.Children.Add(new StudioBadge(timelineBadgeText, StudioBadgeKind.Neutral));

            leftStack.Children.Add(topLine);
            leftStack.Children.Add(new TextBlock
            {
                Text = sess.AppId,
                FontSize = 11,
                Foreground = WinShunStudioTokens.TertiaryTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(15, 3, 0, 0)
            });

            Grid.SetColumn(leftStack, 0);
            grid.Children.Add(leftStack);

            string capturedAppId = sess.AppId;
            WpfButton pinBtn = StudioWidgets.CreateButton(
                isPinned ? "解除锁定" : "锁定此音源",
                () => _writer.Write(s => s with
                {
                    Media = s.Media with { PinnedAppId = isPinned ? null : capturedAppId }
                }),
                isPinned ? StudioButtonVariant.Ghost : StudioButtonVariant.Secondary,
                isPinned ? StudioIcons.LockOpen : StudioIcons.LockClosed,
                compact: true);
            pinBtn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(pinBtn, 1);
            grid.Children.Add(pinBtn);

            rowBorder.Child = grid;
            _sessionsHost.Children.Add(rowBorder);
        }

        // Ghost row if user pinned an app that is currently closed
        if (!string.IsNullOrWhiteSpace(pinnedAppId) && !pinnedMatchedLive)
        {
            WpfButton unpinBtn = StudioWidgets.CreateButton(
                "解除锁定",
                () => _writer.Write(s => s with { Media = s.Media with { PinnedAppId = null } }),
                StudioButtonVariant.Secondary,
                StudioIcons.LockOpen,
                compact: true);

            _sessionsHost.Children.Add(new StudioInfoBar(
                $"已锁定音源「{pinnedAppId}」（当前未运行）",
                StudioBadgeKind.Accent,
                trailingAction: unpinBtn));
        }

        if (ordered.Count == 0)
        {
            _sessionsHost.Children.Add(new StudioInfoBar(
                "暂未检测到活动音乐会话。打开网易云音乐、Apple Music、Spotify 或 QQ音乐播放歌曲后将实时显示；被下方规则拦截的应用或未开启的浏览器会话不会列出。",
                StudioBadgeKind.Neutral));
        }
    }

    private void RebuildRulesList(IReadOnlyList<PlayerRule> rules)
    {
        _rulesListHost.Children.Clear();
        for (int i = 0; i < rules.Count; i++)
        {
            PlayerRule rule = rules[i];
            bool isBuiltIn = BuiltInRulePatterns.Contains(rule.AppPattern);
            bool isAllow = rule.SessionRule == RuleAction.Allow && rule.VisibilityRule == RuleAction.Allow;

            var rowBorder = new Border
            {
                Background = WinShunStudioTokens.PillTrackBrush,
                BorderBrush = WinShunStudioTokens.RowDividerBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new WrapPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new StudioBadge(
                isAllow ? "允许" : "拦截",
                isAllow ? StudioBadgeKind.Success : StudioBadgeKind.Danger)
            {
                Margin = new Thickness(0, 0, 8, 0)
            });

            left.Children.Add(new TextBlock
            {
                Text = rule.AppPattern,
                FontSize = 12.5,
                Foreground = WinShunStudioTokens.PrimaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });

            if (isBuiltIn)
            {
                left.Children.Add(new StudioBadge("内置默认", StudioBadgeKind.Neutral));
            }
            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            var actions = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string capturedPattern = rule.AppPattern;
            RuleAction nextFlip = isAllow ? RuleAction.Deny : RuleAction.Allow;

            WpfButton flipBtn = StudioWidgets.CreateButton(
                isAllow ? "改为拦截" : "改为允许",
                () => _writer.Write(s =>
                {
                    var updated = s.Media.AppRules
                        .Select(r => string.Equals(r.AppPattern, capturedPattern, StringComparison.OrdinalIgnoreCase)
                            ? new PlayerRule(r.AppPattern, nextFlip, nextFlip)
                            : r)
                        .ToList();
                    return s with { Media = s.Media with { AppRules = updated } };
                }),
                StudioButtonVariant.Ghost,
                compact: true);
            actions.Children.Add(flipBtn);

            if (!isBuiltIn)
            {
                WpfButton delBtn = StudioWidgets.CreateIconButton(
                    StudioIcons.Delete,
                    "删除此自定义规则",
                    () => _writer.Write(s =>
                    {
                        var updated = s.Media.AppRules
                            .Where(r => !string.Equals(r.AppPattern, capturedPattern, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        return s with { Media = s.Media with { AppRules = updated } };
                    }),
                    dangerOnHover: true);
                delBtn.Margin = new Thickness(4, 0, 0, 0);
                actions.Children.Add(delBtn);
            }

            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);

            rowBorder.Child = grid;
            _rulesListHost.Children.Add(rowBorder);
        }
    }

    public static string FormatClockQuality(ClockQuality quality) => quality switch
    {
        ClockQuality.Reported => "SMTC 原生时间轴",
        ClockQuality.EventLog => "网易云事件轴",
        ClockQuality.Probed => "UIA 探针校准",
        ClockQuality.StopwatchAnchored => "QPC 锚定时钟",
        ClockQuality.Bridge => "桥接时钟",
        _ => "等待时间轴"
    };

    public void Dispose() { }
}
