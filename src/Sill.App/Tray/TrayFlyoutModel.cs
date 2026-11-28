#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sill.App.Hotkeys;
using Sill.Contracts;

namespace Sill.App.Tray;

/// <summary>
/// Pure, immutable UI state snapshot for the v0.3.0 Direct2D1 Tray Flyout and tray tooltip.
/// </summary>
public sealed record TrayFlyoutModel(
    string TooltipText,
    bool IsLight,
    ThemeMode Theme,
    bool IsIslandVisible,
    string ToggleHotkeyHint,
    string RefreshHotkeyHint,
    bool HasActiveSession,
    bool HasTrack,
    bool IsPlaying,
    string TrackTitle,
    string TrackArtist,
    ArtworkPayload? Cover,
    IslandDockMode DockMode,
    bool ShowResetFloatingButton,
    int GlassOpacityPercent,
    string GlassOpacityReadout,
    bool TwoLineTranslationActive,
    bool GlassBlurEnabled,
    int OffsetMs,
    string OffsetReadout,
    bool IsGlobalOffset)
{
    public static readonly int[] OpacitySnapStops = { 0, 20, 35, 50, 75, 100 };

    public static TrayFlyoutModel Build(
        OverlayScene scene,
        IReadOnlyList<HotkeyBindingStatus> hotkeys,
        int? transientOpacityPercent = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(hotkeys);

        AppearanceSettings app = scene.Settings.Appearance;
        EnvironmentSnapshot env = scene.Environment;
        TrackMetadata? track = scene.Media.Track;

        bool hasTrack = track is not null && !string.IsNullOrWhiteSpace(track.Title);
        bool hasSession = !string.IsNullOrWhiteSpace(scene.Media.SelectedSessionId);
        bool isPlaying = scene.Media.Clock.State == PlayState.Playing;
        bool isLight = SillTheme.IsLight(app, env, ThemeSurface.Flyout);

        string title;
        string artist;
        string tooltip;
        if (hasTrack && track is not null)
        {
            title = track.Title.Trim();
            artist = string.IsNullOrWhiteSpace(track.PrimaryArtist) ? "未知歌手" : track.PrimaryArtist.Trim();
            tooltip = Truncate($"Sill · {title} — {artist}", 120);
        }
        else
        {
            title = "等待音乐播放";
            artist = "打开音乐播放器后自动同步歌词";
            tooltip = "Sill · 液态玻璃灵动词岛";
        }

        HotkeyBindingStatus? toggleHk = hotkeys.FirstOrDefault(h => h.Command == AppCommandKind.ToggleVisible);
        string toggleHint = !string.IsNullOrWhiteSpace(toggleHk?.EffectiveChordText)
            ? toggleHk!.EffectiveChordText
            : "Alt+Shift+D";

        HotkeyBindingStatus? refreshHk = hotkeys.FirstOrDefault(h => h.Command == AppCommandKind.RefreshLyrics);
        string refreshHint = !string.IsNullOrWhiteSpace(refreshHk?.EffectiveChordText)
            ? refreshHk!.EffectiveChordText
            : "Alt+Shift+R";

        int opacityPct = Math.Clamp(
            transientOpacityPercent ?? SillTheme.GlassOpacityPercent(app.GlassTintArgb),
            0,
            100);

        bool twoLineTrans = app.TwoLines && !app.HideTranslation && app.Secondary == SecondLineMode.Translation;

        int offsetMs = track is not null ? scene.TrackOffsetMs : scene.Settings.Lyrics.GlobalOffsetMs;
        string offsetReadout = FormatOffsetSeconds(offsetMs);

        return new TrayFlyoutModel(
            TooltipText: tooltip,
            IsLight: isLight,
            Theme: app.Theme,
            IsIslandVisible: (scene.Suppression & SuppressionFlags.ManualHidden) == 0,
            ToggleHotkeyHint: toggleHint,
            RefreshHotkeyHint: refreshHint,
            HasActiveSession: hasSession,
            HasTrack: hasTrack,
            IsPlaying: isPlaying,
            TrackTitle: title,
            TrackArtist: artist,
            Cover: scene.Media.Cover,
            DockMode: app.DockMode,
            ShowResetFloatingButton: app.DockMode == IslandDockMode.Floating,
            GlassOpacityPercent: opacityPct,
            GlassOpacityReadout: FormatOpacityReadout(opacityPct),
            TwoLineTranslationActive: twoLineTrans,
            GlassBlurEnabled: app.GlassBlurEnabled,
            OffsetMs: offsetMs,
            OffsetReadout: offsetReadout,
            IsGlobalOffset: track is null);
    }

    public static string FormatOpacityReadout(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        return clamped switch
        {
            20 => "20% 高透",
            35 => "35% 通透（默认）",
            50 => "50% 标准",
            75 => "75% 浓色",
            100 => "100% 纯色",
            _ => string.Create(CultureInfo.InvariantCulture, $"{clamped}%")
        };
    }

    public static string FormatOffsetSeconds(int offsetMs)
    {
        if (offsetMs == 0)
        {
            return "0.0s";
        }

        double seconds = offsetMs / 1000.0;
        string sign = seconds > 0 ? "+" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{seconds:0.0}s");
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
