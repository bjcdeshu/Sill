#nullable enable
using System;
using Vortice.Mathematics;

namespace Sill.App.Tray;

public enum TrayFlyoutHitTarget
{
    None = 0,
    VisibilityToggle,
    ThemeSystem,
    ThemeLight,
    ThemeDark,
    NowPlayingSearch,
    TransportPrevious,
    TransportPlayPause,
    TransportNext,
    DockBottom,
    DockTop,
    DockFloating,
    ResetFloatingPosition,
    OpacitySlider,
    ChipTwoLineTranslation,
    ChipGlassBlur,
    ChipRefreshLyrics,
    OffsetMinus100,
    OffsetReset,
    OffsetPlus100,
    FooterOpenSettings,
    FooterQuit
}

public readonly record struct TrayFlyoutHoverState(
    TrayFlyoutHitTarget Hovered = TrayFlyoutHitTarget.None,
    TrayFlyoutHitTarget Pressed = TrayFlyoutHitTarget.None,
    bool IsDraggingSlider = false);

/// <summary>
/// Pure DIP coordinate layout and hit-testing for all 7 rows of the 344×340 DIP Tray Flyout.
/// Uses whole-DIP container bounds (12 DIP symmetric outer padding) so borders snap cleanly at 100-250% DPI.
/// </summary>
public static class TrayFlyoutLayout
{
    public const float WidthDip = 344f;
    public const float HeightDip = 340f;
    public const float OuterPadDip = 12f;
    public const float InnerWidthDip = 320f;

    // Row 1 — Header (y = 12, h = 32): 20 DIP emblem + stacked "Sill" / hotkey caption + 34x18 switch + 168 DIP theme segmented
    public static readonly Rect EmblemRect = new(12f, 18f, 20f, 20f);
    public static readonly Rect BrandTitleRect = new(38f, 11f, 80f, 18f);
    public static readonly Rect HotkeyCaptionRect = new(38f, 28f, 80f, 15f);
    public static readonly Rect VisibilitySwitchRect = new(120f, 19f, 34f, 18f);
    public static readonly Rect VisibilityHitRect = new(38f, 12f, 120f, 32f);
    public static readonly Rect ThemeTrackRect = new(164f, 14f, 168f, 28f);

    // Row 2 — Now Playing Card (y = 52, h = 64, r = 8)
    public static readonly Rect NowPlayingCardRect = new(12f, 52f, 320f, 64f);
    public static readonly Rect CoverThumbRect = new(22f, 62f, 44f, 44f);
    public static readonly Rect NowPlayingTextHitRect = new(16f, 54f, 198f, 60f);
    public static readonly Rect TransportPrevRect = new(218f, 68f, 32f, 32f);
    public static readonly Rect TransportPlayPauseRect = new(254f, 68f, 32f, 32f);
    public static readonly Rect TransportNextRect = new(290f, 68f, 32f, 32f);

    // Row 3 — Dock Mode Segmented (y = 124, h = 32)
    public static readonly Rect DockFullTrackRect = new(12f, 124f, 320f, 32f);
    public static readonly Rect DockFloatingTrackRect = new(12f, 124f, 282f, 32f);
    public static readonly Rect ResetFloatingButtonRect = new(300f, 124f, 32f, 32f);

    // Row 4 — Live Glass Opacity Slider (y = 162, h = 46)
    public static readonly Rect OpacityRowRect = new(12f, 162f, 320f, 46f);
    public static readonly Rect OpacitySliderHitRect = new(12f, 180f, 320f, 28f);
    public const float SliderTrackLeftDip = 20f;
    public const float SliderTrackRightDip = 324f;
    public const float SliderTrackCenterYDip = 193f;
    public const float SliderThumbRadiusDip = 7.5f;

    // Row 5 — 3 Quick Toggle Chips (y = 216, h = 28; integer widths 102 + 6 + 104 + 6 + 102 = 320)
    public static readonly Rect ChipTwoLineRect = new(12f, 216f, 102f, 28f);
    public static readonly Rect ChipBlurRect = new(120f, 216f, 104f, 28f);
    public static readonly Rect ChipRefreshRect = new(230f, 216f, 102f, 28f);

    // Row 6 — Lyric Offset Stepper (y = 250, h = 32)
    public static readonly Rect OffsetMinusRect = new(174f, 252f, 48f, 28f);
    public static readonly Rect OffsetResetRect = new(226f, 252f, 54f, 28f);
    public static readonly Rect OffsetPlusRect = new(284f, 252f, 48f, 28f);

    // Row 7 — Hairline Divider (y = 289) + Footer (y = 296, h = 32; 12 DIP bottom margin matching top!)
    public const float FooterDividerYDip = 289f;
    public static readonly Rect FooterSettingsRect = new(12f, 296f, 156f, 32f);
    public static readonly Rect FooterQuitRect = new(176f, 296f, 156f, 32f);

    public static Rect GetDockTrackRect(bool isFloatingDock) =>
        isFloatingDock ? DockFloatingTrackRect : DockFullTrackRect;

    public static Rect GetSegmentThumbRect(Rect trackRect, int segmentCount, int index, float pad = 2f)
    {
        float innerW = Math.Max(4f, trackRect.Width - pad * 2f);
        float segW = innerW / segmentCount;
        return new Rect(
            trackRect.Left + pad + index * segW,
            trackRect.Top + pad,
            segW,
            Math.Max(4f, trackRect.Height - pad * 2f));
    }

    public static float PercentToSliderX(int percent)
    {
        float t = Math.Clamp(percent, 0, 100) / 100f;
        return SliderTrackLeftDip + t * (SliderTrackRightDip - SliderTrackLeftDip);
    }

    public static int SliderXToPercent(float xDip, bool allowMagneticSnap = true)
    {
        float span = SliderTrackRightDip - SliderTrackLeftDip;
        float raw = Math.Clamp((xDip - SliderTrackLeftDip) / span, 0f, 1f) * 100f;

        if (allowMagneticSnap)
        {
            foreach (int stop in TrayFlyoutModel.OpacitySnapStops)
            {
                if (MathF.Abs(raw - stop) <= 1.8f)
                {
                    return stop;
                }
            }
        }

        return Math.Clamp((int)MathF.Round(raw), 0, 100);
    }

    private static readonly TrayFlyoutHitTarget[] KeyboardFocusOrder =
    {
        TrayFlyoutHitTarget.VisibilityToggle,
        TrayFlyoutHitTarget.ThemeSystem,
        TrayFlyoutHitTarget.ThemeLight,
        TrayFlyoutHitTarget.ThemeDark,
        TrayFlyoutHitTarget.NowPlayingSearch,
        TrayFlyoutHitTarget.TransportPrevious,
        TrayFlyoutHitTarget.TransportPlayPause,
        TrayFlyoutHitTarget.TransportNext,
        TrayFlyoutHitTarget.DockBottom,
        TrayFlyoutHitTarget.DockTop,
        TrayFlyoutHitTarget.DockFloating,
        TrayFlyoutHitTarget.ResetFloatingPosition,
        TrayFlyoutHitTarget.OpacitySlider,
        TrayFlyoutHitTarget.ChipTwoLineTranslation,
        TrayFlyoutHitTarget.ChipGlassBlur,
        TrayFlyoutHitTarget.ChipRefreshLyrics,
        TrayFlyoutHitTarget.OffsetMinus100,
        TrayFlyoutHitTarget.OffsetReset,
        TrayFlyoutHitTarget.OffsetPlus100,
        TrayFlyoutHitTarget.FooterOpenSettings,
        TrayFlyoutHitTarget.FooterQuit
    };

    public static bool IsPointInOpacityRow(float xDip, float yDip) =>
        Contains(OpacityRowRect, xDip, yDip);

    public static TrayFlyoutHitTarget StepKeyboardTarget(
        TrayFlyoutHitTarget current,
        bool reverse,
        bool isFloatingDock,
        bool hasActiveSession)
    {
        int n = KeyboardFocusOrder.Length;
        int curIdx = Array.IndexOf(KeyboardFocusOrder, current);
        int step = reverse ? -1 : 1;
        int idx = curIdx < 0
            ? (reverse ? n - 1 : 0)
            : (curIdx + step + n) % n;

        for (int attempt = 0; attempt < n; attempt++)
        {
            TrayFlyoutHitTarget candidate = KeyboardFocusOrder[idx];
            bool skipped =
                (candidate == TrayFlyoutHitTarget.ResetFloatingPosition && !isFloatingDock) ||
                ((candidate is TrayFlyoutHitTarget.TransportPrevious or TrayFlyoutHitTarget.TransportPlayPause or TrayFlyoutHitTarget.TransportNext) && !hasActiveSession);
            if (!skipped)
            {
                return candidate;
            }
            idx = (idx + step + n) % n;
        }

        return TrayFlyoutHitTarget.FooterOpenSettings;
    }

    public static TrayFlyoutHitTarget HitTest(float xDip, float yDip, bool isFloatingDock)
    {
        if (xDip < 0f || xDip > WidthDip || yDip < 0f || yDip > HeightDip)
        {
            return TrayFlyoutHitTarget.None;
        }

        // Row 1: Header
        if (Contains(ThemeTrackRect, xDip, yDip))
        {
            int seg = HitSegmentIndex(ThemeTrackRect, 3, xDip);
            return seg switch
            {
                0 => TrayFlyoutHitTarget.ThemeSystem,
                1 => TrayFlyoutHitTarget.ThemeLight,
                _ => TrayFlyoutHitTarget.ThemeDark
            };
        }

        if (Contains(VisibilityHitRect, xDip, yDip))
        {
            return TrayFlyoutHitTarget.VisibilityToggle;
        }

        // Row 2: Now Playing Card
        if (Contains(TransportPrevRect, xDip, yDip)) return TrayFlyoutHitTarget.TransportPrevious;
        if (Contains(TransportPlayPauseRect, xDip, yDip)) return TrayFlyoutHitTarget.TransportPlayPause;
        if (Contains(TransportNextRect, xDip, yDip)) return TrayFlyoutHitTarget.TransportNext;
        if (Contains(NowPlayingTextHitRect, xDip, yDip)) return TrayFlyoutHitTarget.NowPlayingSearch;

        // Row 3: Dock Mode Segmented + optional Reset Floating Position icon button
        Rect dockTrack = GetDockTrackRect(isFloatingDock);
        if (Contains(dockTrack, xDip, yDip))
        {
            int seg = HitSegmentIndex(dockTrack, 3, xDip);
            return seg switch
            {
                0 => TrayFlyoutHitTarget.DockBottom,
                1 => TrayFlyoutHitTarget.DockTop,
                _ => TrayFlyoutHitTarget.DockFloating
            };
        }

        if (isFloatingDock && Contains(ResetFloatingButtonRect, xDip, yDip))
        {
            return TrayFlyoutHitTarget.ResetFloatingPosition;
        }

        // Row 4: Opacity Slider
        if (Contains(OpacitySliderHitRect, xDip, yDip))
        {
            return TrayFlyoutHitTarget.OpacitySlider;
        }

        // Row 5: Quick Chips
        if (Contains(ChipTwoLineRect, xDip, yDip)) return TrayFlyoutHitTarget.ChipTwoLineTranslation;
        if (Contains(ChipBlurRect, xDip, yDip)) return TrayFlyoutHitTarget.ChipGlassBlur;
        if (Contains(ChipRefreshRect, xDip, yDip)) return TrayFlyoutHitTarget.ChipRefreshLyrics;

        // Row 6: Offset Stepper
        if (Contains(OffsetMinusRect, xDip, yDip)) return TrayFlyoutHitTarget.OffsetMinus100;
        if (Contains(OffsetResetRect, xDip, yDip)) return TrayFlyoutHitTarget.OffsetReset;
        if (Contains(OffsetPlusRect, xDip, yDip)) return TrayFlyoutHitTarget.OffsetPlus100;

        // Row 7: Footer
        if (Contains(FooterSettingsRect, xDip, yDip)) return TrayFlyoutHitTarget.FooterOpenSettings;
        if (Contains(FooterQuitRect, xDip, yDip)) return TrayFlyoutHitTarget.FooterQuit;

        return TrayFlyoutHitTarget.None;
    }

    private static bool Contains(Rect r, float x, float y) =>
        x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;

    private static int HitSegmentIndex(Rect track, int count, float x)
    {
        float rel = Math.Clamp(x - track.Left, 0f, Math.Max(0.01f, track.Width - 0.01f));
        int idx = (int)(rel / (track.Width / count));
        return Math.Clamp(idx, 0, count - 1);
    }
}
