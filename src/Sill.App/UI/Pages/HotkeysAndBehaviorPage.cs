#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Sill.App.Hotkeys;
using Sill.App.UI.Controls;
using Sill.Contracts;

using WpfButton = System.Windows.Controls.Button;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Sill.App.UI.Pages;

/// <summary>
/// Page 4: 快捷键与行为 — Interactive hotkey recorder/selector with live occupancy status badge
/// (正常 vs 被占用·已启用备用键), Ctrl+悬停切歌修饰键选择, Pause dim/hide, Fullscreen game auto-hide,
/// WOLED drift, and Launch at login.
/// </summary>
public sealed class HotkeysAndBehaviorPage : IStudioPage
{
    private static readonly HotkeyBinding DefaultToggleBinding =
        new(AppCommandKind.ToggleVisible, HotModifiers.Alt | HotModifiers.Shift, 0x44); // Alt+Shift+D

    private static readonly HotkeyBinding DefaultRefreshBinding =
        new(AppCommandKind.RefreshLyrics, HotModifiers.Alt | HotModifiers.Shift, 0x52); // Alt+Shift+R

    private readonly GlobalHotkeyManager _hotkeyManager;
    private readonly StudioSettingsWriter _writer;
    private readonly StudioThinScrollViewer _scrollViewer;

    private readonly StudioHotkeyRecorder _toggleRecorder;
    private readonly StudioBadge _toggleStatusBadge;
    private readonly StudioHotkeyRecorder _refreshRecorder;
    private readonly StudioBadge _refreshStatusBadge;
    private readonly StackPanel _reclaimFooter;

    private readonly StudioToggleSwitch _hoverHideToggle;
    private readonly TextBlock _hoverHideSubtitle;
    private readonly StudioSegmented<HotModifiers> _miniPlayerModifierSegmented;
    private readonly StudioToggleSwitch _trackToastToggle;

    private readonly StudioSegmented<PauseMode> _pauseModeSegmented;
    private readonly StudioToggleSwitch _fullscreenHideToggle;
    private readonly StudioToggleSwitch _woledDriftToggle;
    private readonly StudioToggleSwitch _launchAtLoginToggle;

    private OverlayScene _latestScene;

    public HotkeysAndBehaviorPage(
        GlobalHotkeyManager hotkeyManager,
        StudioSettingsWriter writer,
        OverlayScene initialScene,
        IReadOnlyList<HotkeyBindingStatus> initialHotkeys)
    {
        _hotkeyManager = hotkeyManager;
        _writer = writer;
        _latestScene = initialScene;

        _scrollViewer = new StudioThinScrollViewer(new Thickness(24, 6, 24, 22));
        var cardsStack = new StackPanel();

        // --- Card 1: 全局静默快捷键 ---
        var hotkeysCard = new SectionCard(
            "全局静默快捷键 (冲突自动避让 1409)",
            "点击按键框即可录制新组合键；若首选键正被其他应用占用，自动启用无冲突备用键并在对方退出后静默恢复");

        HotkeyBinding initToggle = FindBindingOrDefault(initialScene.Settings.Hotkeys, AppCommandKind.ToggleVisible, DefaultToggleBinding);
        HotkeyBinding initRefresh = FindBindingOrDefault(initialScene.Settings.Hotkeys, AppCommandKind.RefreshLyrics, DefaultRefreshBinding);

        _toggleStatusBadge = new StudioBadge("正常", StudioBadgeKind.Success) { Margin = new Thickness(0, 0, 10, 0) };
        _toggleRecorder = new StudioHotkeyRecorder(
            _hotkeyManager,
            AppCommandKind.ToggleVisible,
            initToggle,
            DefaultToggleBinding,
            (mods, vk) =>
            {
                HotkeyBinding other = FindBindingOrDefault(_latestScene.Settings.Hotkeys, AppCommandKind.RefreshLyrics, DefaultRefreshBinding);
                return StudioHotkeyRecorder.ValidateChord(mods, vk, other, "重新匹配歌词");
            });
        _toggleRecorder.UserCaptured += binding => WriteUpdatedHotkey(binding);

        var toggleControlWrap = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        toggleControlWrap.Children.Add(_toggleStatusBadge);
        toggleControlWrap.Children.Add(_toggleRecorder);
        hotkeysCard.AddRow(SettingRow.Inline("显示 / 隐藏灵动词岛", toggleControlWrap, "默认 Alt+Shift+D（冲突时备用键 Alt+Shift+L）"));

        _refreshStatusBadge = new StudioBadge("正常", StudioBadgeKind.Success) { Margin = new Thickness(0, 0, 10, 0) };
        _refreshRecorder = new StudioHotkeyRecorder(
            _hotkeyManager,
            AppCommandKind.RefreshLyrics,
            initRefresh,
            DefaultRefreshBinding,
            (mods, vk) =>
            {
                HotkeyBinding other = FindBindingOrDefault(_latestScene.Settings.Hotkeys, AppCommandKind.ToggleVisible, DefaultToggleBinding);
                return StudioHotkeyRecorder.ValidateChord(mods, vk, other, "显示 / 隐藏灵动词岛");
            });
        _refreshRecorder.UserCaptured += binding => WriteUpdatedHotkey(binding);

        var refreshControlWrap = new StackPanel { Orientation = WpfOrientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        refreshControlWrap.Children.Add(_refreshStatusBadge);
        refreshControlWrap.Children.Add(_refreshRecorder);
        hotkeysCard.AddRow(SettingRow.Inline("重新匹配当前歌词", refreshControlWrap, "默认 Alt+Shift+R（冲突时备用键 Alt+Shift+F5）"));

        _reclaimFooter = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 2),
            Visibility = Visibility.Collapsed
        };
        WpfButton reclaimBtn = StudioWidgets.CreateButton(
            "立即重试注册首选键",
            () => _ = Task.Run(() => _hotkeyManager.TryReclaimConflictedHotkeys()),
            StudioButtonVariant.Secondary,
            StudioIcons.Reset,
            compact: true);
        _reclaimFooter.Children.Add(reclaimBtn);
        _reclaimFooter.Children.Add(new TextBlock
        {
            Text = "占用热键的程序退出后，Sill 也会每 8 秒在后台自动尝试夺回首选键。",
            FontSize = 11.5,
            Foreground = WinShunStudioTokens.TertiaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        hotkeysCard.AddRow(_reclaimFooter, withTopDivider: false);
        cardsStack.Children.Add(hotkeysCard);

        // --- Card 2: 悬停避让与切歌栏 ---
        BehaviorSettings beh = initialScene.Settings.Behavior;
        var hoverCard = new SectionCard("悬停避让与展开切歌栏", "岛面保持零常驻杂乱按钮，按住修饰键悬停即可呼出切歌控制");

        _hoverHideToggle = new StudioToggleSwitch(beh.HoverHide);
        _hoverHideToggle.UserToggled += on => _writer.Write(s => s with
        {
            Behavior = s.Behavior with { HoverHide = on }
        });
        _hoverHideSubtitle = new TextBlock();
        hoverCard.AddRow(SettingRow.Inline("鼠标移入词岛自动隐身避让", _hoverHideToggle, subtitleOutRef: _hoverHideSubtitle));

        _miniPlayerModifierSegmented = new StudioSegmented<HotModifiers>(
            new[]
            {
                new StudioSegmentOption<HotModifiers>("Ctrl + 悬停 · 默认（不抢编辑器菜单焦点）", HotModifiers.Control, "Ctrl + 悬停"),
                new StudioSegmentOption<HotModifiers>("Alt + 悬停", HotModifiers.Alt, "Alt + 悬停")
            },
            beh.MiniPlayerModifier);
        _miniPlayerModifierSegmented.UserValueSelected += mod => _writer.Write(s => s with
        {
            Behavior = s.Behavior with { MiniPlayerModifier = mod }
        });
        hoverCard.AddRow(SettingRow.Stacked("呼出纯切歌控制栏修饰键（显示曲名与 ⏮ / ⏯ / ⏭）", _miniPlayerModifierSegmented));

        _trackToastToggle = new StudioToggleSwitch(beh.TrackChangeToast);
        _trackToastToggle.UserToggled += on => _writer.Write(s => s with
        {
            Behavior = s.Behavior with { TrackChangeToast = on }
        });
        hoverCard.AddRow(SettingRow.Inline("切歌曲目变更轻提示", _trackToastToggle, "切换下一首时短暂平滑展示歌名与歌手"));
        cardsStack.Children.Add(hoverCard);

        // --- Card 3: 暂停休眠、全屏守护与开机自启 ---
        var guardCard = new SectionCard("暂停休眠、全屏守护与系统行为", "无音乐播放或进入全屏游戏时自动零唤醒静默休眠");

        _pauseModeSegmented = new StudioSegmented<PauseMode>(
            new[]
            {
                new StudioSegmentOption<PauseMode>(FormatPauseHideLabel(beh), PauseMode.HideAfterDelay, "延时隐身"),
                new StudioSegmentOption<PauseMode>("暂停折叠紧凑态", PauseMode.CollapseCompact, "折叠紧凑"),
                new StudioSegmentOption<PauseMode>("暂停保持常显", PauseMode.KeepVisible, "保持常显")
            },
            beh.OnPause);
        _pauseModeSegmented.UserValueSelected += mode => _writer.Write(s => s with
        {
            Behavior = s.Behavior with { OnPause = mode }
        });
        guardCard.AddRow(SettingRow.Stacked("音乐暂停后的词岛行为", _pauseModeSegmented));

        _fullscreenHideToggle = new StudioToggleSwitch(beh.HideInFullscreen);
        _fullscreenHideToggle.UserToggled += on => _writer.Write(s => s with
        {
            Behavior = s.Behavior with { HideInFullscreen = on }
        });
        guardCard.AddRow(SettingRow.Inline(
            "全屏游戏与全屏视频时自动隐藏",
            _fullscreenHideToggle,
            "智能区分最大化桌面窗口与独占/无边框全屏游戏（兼容无畏契约与 StartAllBack）"));

        _woledDriftToggle = new StudioToggleSwitch(beh.WoledPixelDrift);
        _woledDriftToggle.UserToggled += on => _writer.Write(s => s with
        {
            Behavior = s.Behavior with { WoledPixelDrift = on }
        });
        guardCard.AddRow(SettingRow.Inline(
            "240Hz WOLED 防烧屏曲间微幅像素位移",
            _woledDriftToggle,
            "曲目切换间隙进行亚感官水平微移，均匀分散 OLED 像素负载"));

        _launchAtLoginToggle = new StudioToggleSwitch(beh.LaunchAtLogin);
        _launchAtLoginToggle.UserToggled += on => _writer.Write(s => s with
        {
            Behavior = s.Behavior with { LaunchAtLogin = on }
        });
        guardCard.AddRow(SettingRow.Inline("登录 Windows 时开机自动启动 Sill", _launchAtLoginToggle));

        cardsStack.Children.Add(guardCard);
        _scrollViewer.Content = cardsStack;

        RefreshHotkeyBadges(initialHotkeys);
    }

    public UIElement RootElement => _scrollViewer;

    public void SetPageActive(bool active) { }

    public void Apply(StudioSceneSnapshot snapshot, StudioDirtyFlags dirty)
    {
        _latestScene = snapshot.Scene;

        if ((dirty & StudioDirtyFlags.Settings) != 0)
        {
            AppearanceSettings app = snapshot.Scene.Settings.Appearance;
            BehaviorSettings beh = snapshot.Scene.Settings.Behavior;

            if (!_toggleRecorder.IsUserInteracting)
            {
                _toggleRecorder.Binding = FindBindingOrDefault(snapshot.Scene.Settings.Hotkeys, AppCommandKind.ToggleVisible, DefaultToggleBinding);
            }
            if (!_refreshRecorder.IsUserInteracting)
            {
                _refreshRecorder.Binding = FindBindingOrDefault(snapshot.Scene.Settings.Hotkeys, AppCommandKind.RefreshLyrics, DefaultRefreshBinding);
            }

            _hoverHideToggle.IsOn = beh.HoverHide;
            _hoverHideSubtitle.Text = (app.DockMode == IslandDockMode.Floating && !app.FloatingLocked)
                ? "当前处于「未锁定自由药丸」可拖拽状态，锁定药丸位置后自动恢复避让"
                : "词岛视觉层保持 0.0ms 点击穿透，鼠标移入时同步触发退避动画";

            _miniPlayerModifierSegmented.SelectedValue = beh.MiniPlayerModifier;
            _trackToastToggle.IsOn = beh.TrackChangeToast;

            _pauseModeSegmented.UpdateSegmentLabel(0, FormatPauseHideLabel(beh), "延时隐身");
            _pauseModeSegmented.SelectedValue = beh.OnPause;
            _fullscreenHideToggle.IsOn = beh.HideInFullscreen;
            _woledDriftToggle.IsOn = beh.WoledPixelDrift;
            _launchAtLoginToggle.IsOn = beh.LaunchAtLogin;
        }

        if ((dirty & StudioDirtyFlags.Hotkeys) != 0)
        {
            RefreshHotkeyBadges(snapshot.Hotkeys);
        }
    }

    private void WriteUpdatedHotkey(HotkeyBinding updated)
    {
        _writer.Write(s =>
        {
            var list = new List<HotkeyBinding>(2);
            bool replaced = false;
            foreach (HotkeyBinding existing in s.Hotkeys)
            {
                if (existing.Command == updated.Command)
                {
                    list.Add(updated);
                    replaced = true;
                }
                else
                {
                    list.Add(existing);
                }
            }
            if (!replaced)
            {
                list.Add(updated);
            }
            return s with { Hotkeys = list };
        });
    }

    private void RefreshHotkeyBadges(IReadOnlyList<HotkeyBindingStatus> statuses)
    {
        HotkeyBindingStatus? toggleSt = statuses.FirstOrDefault(h => h.Command == AppCommandKind.ToggleVisible);
        HotkeyBindingStatus? refreshSt = statuses.FirstOrDefault(h => h.Command == AppCommandKind.RefreshLyrics);

        ApplyBadgeForStatus(_toggleStatusBadge, toggleSt);
        ApplyBadgeForStatus(_refreshStatusBadge, refreshSt);

        bool anyConflict = statuses.Any(s => s.State != HotkeyRegistrationState.RegisteredPreferred);
        _reclaimFooter.Visibility = anyConflict ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void ApplyBadgeForStatus(StudioBadge badge, HotkeyBindingStatus? status)
    {
        if (status is null)
        {
            badge.Update("未绑定", StudioBadgeKind.Neutral);
            return;
        }

        switch (status.State)
        {
            case HotkeyRegistrationState.RegisteredPreferred:
                badge.Update("正常", StudioBadgeKind.Success);
                break;
            case HotkeyRegistrationState.FallbackActive:
                badge.Update($"被占用 · 已启用备用键 {status.EffectiveChordText}", StudioBadgeKind.Warning);
                break;
            default:
                badge.Update($"被占用 · 不可用 ({status.LastWin32Error})", StudioBadgeKind.Danger);
                break;
        }
    }

    private static HotkeyBinding FindBindingOrDefault(
        IReadOnlyList<HotkeyBinding> bindings,
        AppCommandKind cmd,
        HotkeyBinding fallback)
    {
        foreach (HotkeyBinding b in bindings)
        {
            if (b.Command == cmd) return b;
        }
        return fallback;
    }

    private static string FormatPauseHideLabel(BehaviorSettings beh)
    {
        int dimS = Math.Max(1, (int)Math.Round(beh.PauseDimDelayMs / 1000.0));
        int hideS = Math.Max(dimS, (int)Math.Round(beh.PauseHideDelayMs / 1000.0));
        return string.Create(CultureInfo.InvariantCulture, $"{dimS}s 暗化 · {hideS}s 隐身（默认）");
    }

    public void Dispose()
    {
        _toggleRecorder.Dispose();
        _refreshRecorder.Dispose();
    }
}
