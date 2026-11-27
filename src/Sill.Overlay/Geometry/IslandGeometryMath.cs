#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using Sill.Contracts;
using Vortice.Mathematics;

namespace Sill.Overlay.Geometry;

/// <summary>
/// Horizontal edge-aware growth anchor so floating pills near screen edges grow inward instead of clipping.
/// </summary>
public enum HorizontalGrowthAnchor
{
    Left = 0,
    Center = 1,
    Right = 2
}

/// <summary>
/// Vertical expansion anchor determining which edge stays locked when the Ctrl+Hover transport bar unfolds.
/// </summary>
public enum VerticalGrowthAnchor
{
    Bottom = 0,
    Top = 1
}

/// <summary>
/// Physical-pixel axis-aligned floating-point rectangle inside the fixed overlay canvas.
/// </summary>
public readonly record struct IslandBoxPx(
    float Left,
    float Top,
    float Right,
    float Bottom,
    float TopRadiusPx,
    float BottomRadiusPx,
    bool HasOpenBottomRim,
    float GroundingShadeHeightPx,
    int BezelReflectionWidthPx,
    float BezelReflectionY,
    bool HasOpenTopRim = false,
    bool GroundingShadeAtTop = false)
{
    public float Width => Right - Left;
    public float Height => Bottom - Top;
    public float CenterX => (Left + Right) * 0.5f;
}

/// <summary>
/// Transport button identifier inside the Ctrl+Hover track-skip bar.
/// Strictly limited to Previous, PlayPause, and Next (zero settings gear or clutter).
/// </summary>
public enum TransportButtonKind
{
    None = 0,
    Previous = 1,
    PlayPause = 2,
    Next = 3
}

public readonly record struct TransportBarLayoutPx(
    RectPx RowBoundsCanvasPx,
    RectPx PreviousButtonCanvasPx,
    RectPx PlayPauseButtonCanvasPx,
    RectPx NextButtonCanvasPx,
    RectPx TitleArtistBoundsCanvasPx,
    float DividerYCanvasPx)
{
    public TransportButtonKind HitTestCanvas(int canvasX, int canvasY)
    {
        if (PreviousButtonCanvasPx.Contains(canvasX, canvasY)) return TransportButtonKind.Previous;
        if (PlayPauseButtonCanvasPx.Contains(canvasX, canvasY)) return TransportButtonKind.PlayPause;
        if (NextButtonCanvasPx.Contains(canvasX, canvasY)) return TransportButtonKind.Next;
        return TransportButtonKind.None;
    }
}

public sealed record IslandLayoutMetrics(
    double DpiScale,
    double UserScale,
    RectPx CanvasScreenPx,
    IslandBoxPx IslandCanvasPx,
    RectPx IslandScreenPx,
    RectPx CoverArtCanvasPx,
    float CoverArtRadiusPx,
    RectPx LyricViewportCanvasPx,
    RectPx SpectrumCanvasPx,
    int MaxIslandWidthPx,
    int MinIslandWidthPx,
    int MaxLyricViewportWidthPx,
    int DriftOffsetPx,
    bool IsExpanded,
    bool IsTwoLine,
    TransportBarLayoutPx TransportBar,
    IslandDockMode DockMode = IslandDockMode.Bottom,
    HorizontalGrowthAnchor HorizontalAnchor = HorizontalGrowthAnchor.Center,
    VerticalGrowthAnchor VerticalAnchor = VerticalGrowthAnchor.Bottom,
    bool IsFloatingUnlocked = false);

public readonly record struct FloatingAnchorCoordinate(
    string MonitorId,
    double NormalizedX,
    double NormalizedY,
    HorizontalGrowthAnchor HorizontalAnchor,
    VerticalGrowthAnchor VerticalAnchor);

/// <summary>
/// Deterministic pixel-snapped optical and layout math across Bottom dock, Top dock, and Floating dynamic pill
/// modes at arbitrary PerMonitorV2 DPI scales.
/// </summary>
public static class IslandGeometryMath
{
    // Calibrated so ScalePercent = 100 is the standard user-comfortable baseline (ScalePercent = 75 yields ~40px compact height at 125% DPI).
    public const double BaseSingleLineHeightDip = 41.6;
    public const double BaseTwoLineHeightDip = 57.6;
    public const double BaseExpandedHeaderDip = 36.0;

    public const double FlushTabTopRadiusDip = 15.0;
    public const double FlushTabExpandedTopRadiusDip = 17.0;
    public const double MicroGapDip = 2.5;
    public const double MicroGapExpandedRadiusDip = 16.0;
    public const double FlushGroundingShadeDip = 10.0;
    public const double BezelReflectionWidthRatio = 0.62;
    public const double FloatingScreenMarginDip = 6.0;
    public const int MaxWoledTrackDriftPx = 6;

    // Edge-aware inward growth zone thresholds on normalized [0..1] monitor coordinates
    public const double LeftEdgeAnchorThreshold = 0.24;
    public const double RightEdgeAnchorThreshold = 0.76;
    public const double BottomEdgeAnchorThreshold = 0.62;

    // WinShun restrained Liquid Glass tokens
    public const float GlassBlurSigmaDip = 18.0f;
    public const float GlassSaturation = 1.35f;
    public const uint DefaultDarkTintArgb = 0x8A16161A;    // rgba(22, 22, 26, 0.54)
    public const uint AdaptiveBrightTintArgb = 0xA818181C;  // rgba(24, 24, 28, 0.66)
    public const byte WoledMaxSrgbByte = 0xF5;              // Peak white 0xFFF2F2F5 protection

    public static int SnapPx(double dip, double dpiScale)
    {
        double safeScale = dpiScale > 0.25 ? dpiScale : 1.0;
        return (int)Math.Floor(dip * safeScale + 0.5);
    }

    public static int SnapEvenPx(double dip, double dpiScale)
    {
        int px = SnapPx(dip, dpiScale);
        return MakeEven(px);
    }

    public static int MakeEven(int value)
    {
        if (value <= 0) return 0;
        return (value + 1) & ~1;
    }

    public static MonitorDescriptor ResolveTargetMonitor(EnvironmentSnapshot env, AppearanceSettings? appearance = null)
    {
        if (appearance is { DockMode: IslandDockMode.Floating } && !string.IsNullOrWhiteSpace(appearance.FloatingMonitorId))
        {
            for (int i = 0; i < env.Monitors.Count; i++)
            {
                if (string.Equals(env.Monitors[i].Id, appearance.FloatingMonitorId, StringComparison.OrdinalIgnoreCase))
                {
                    return env.Monitors[i];
                }
            }
        }

        if (env.TargetMonitor is not null) return env.TargetMonitor;
        if (env.Monitors.Count > 0) return env.Monitors[0];
        return EnvironmentSnapshot.Default.TargetMonitor!;
    }

    public static MonitorDescriptor FindMonitorForScreenPoint(
        IReadOnlyList<MonitorDescriptor> monitors,
        MonitorDescriptor fallback,
        int screenX,
        int screenY)
    {
        if (monitors is null || monitors.Count == 0)
        {
            return fallback;
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].MonitorBoundsPx.Contains(screenX, screenY))
            {
                return monitors[i];
            }
        }

        MonitorDescriptor best = fallback;
        long bestDistSq = long.MaxValue;
        for (int i = 0; i < monitors.Count; i++)
        {
            RectPx b = monitors[i].MonitorBoundsPx;
            long dx = screenX < b.Left ? (b.Left - screenX) : (screenX >= b.Right ? (screenX - b.Right + 1) : 0);
            long dy = screenY < b.Top ? (b.Top - screenY) : (screenY >= b.Bottom ? (screenY - b.Bottom + 1) : 0);
            long distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = monitors[i];
            }
        }

        return best;
    }

    public static (double NormalizedX, double NormalizedY) GetClampedFloatingNormalized(AppearanceSettings appearance)
    {
        double nx = appearance.FloatingNormalizedX is double fx && !double.IsNaN(fx) && !double.IsInfinity(fx)
            ? Math.Clamp(fx, 0.0, 1.0)
            : AppearanceSettings.DefaultFloatingNormalizedX;
        double ny = appearance.FloatingNormalizedY is double fy && !double.IsNaN(fy) && !double.IsInfinity(fy)
            ? Math.Clamp(fy, 0.0, 1.0)
            : AppearanceSettings.DefaultFloatingNormalizedY;
        return (nx, ny);
    }

    public static (HorizontalGrowthAnchor Horizontal, VerticalGrowthAnchor Vertical) ResolveGrowthAnchors(AppearanceSettings appearance)
    {
        return appearance.DockMode switch
        {
            IslandDockMode.Top => (HorizontalGrowthAnchor.Center, VerticalGrowthAnchor.Top),
            IslandDockMode.Floating => ResolveFloatingGrowthAnchors(GetClampedFloatingNormalized(appearance)),
            _ => (HorizontalGrowthAnchor.Center, VerticalGrowthAnchor.Bottom)
        };
    }

    public static (HorizontalGrowthAnchor Horizontal, VerticalGrowthAnchor Vertical) ResolveFloatingGrowthAnchors(
        (double NormalizedX, double NormalizedY) norm)
    {
        HorizontalGrowthAnchor h = norm.NormalizedX < LeftEdgeAnchorThreshold
            ? HorizontalGrowthAnchor.Left
            : (norm.NormalizedX > RightEdgeAnchorThreshold
                ? HorizontalGrowthAnchor.Right
                : HorizontalGrowthAnchor.Center);

        VerticalGrowthAnchor v = norm.NormalizedY > BottomEdgeAnchorThreshold
            ? VerticalGrowthAnchor.Bottom
            : VerticalGrowthAnchor.Top;

        return (h, v);
    }

    /// <summary>
    /// Converts a dragged floating pill screen rectangle on <paramref name="monitor"/> into persisted normalized
    /// anchor coordinates (NormalizedX, NormalizedY) such that <see cref="ComputeLayout"/> reproduces the exact
    /// pixel position with 0.0px jump on release while locking the nearest inward growth edge.
    /// </summary>
    public static FloatingAnchorCoordinate ComputeFloatingAnchorFromPillRect(
        MonitorDescriptor monitor,
        RectPx pillScreenPx,
        int passiveRowHeightPx = 0,
        VerticalGrowthAnchor currentVerticalAnchor = VerticalGrowthAnchor.Bottom)
    {
        RectPx mb = monitor.MonitorBoundsPx;
        int monW = Math.Max(1, mb.Width);
        int monH = Math.Max(1, mb.Height);
        int marginPx = Math.Max(4, SnapPx(FloatingScreenMarginDip, monitor.ScaleFactor));

        int w = Math.Clamp(pillScreenPx.Width, 32, Math.Max(32, monW - marginPx * 2));
        int h = Math.Clamp(pillScreenPx.Height, 20, Math.Max(20, monH - marginPx * 2));

        int clampedLeft = Math.Clamp(pillScreenPx.Left, mb.Left + marginPx, Math.Max(mb.Left + marginPx, mb.Right - marginPx - w));
        int clampedRight = clampedLeft + w;
        int clampedTop = Math.Clamp(pillScreenPx.Top, mb.Top + marginPx, Math.Max(mb.Top + marginPx, mb.Bottom - marginPx - h));
        int clampedBottom = clampedTop + h;

        double leftLimitPx = mb.Left + LeftEdgeAnchorThreshold * monW;
        double rightLimitPx = mb.Left + RightEdgeAnchorThreshold * monW;

        HorizontalGrowthAnchor hAnchor;
        double anchorX;
        if (clampedLeft < leftLimitPx && clampedRight <= rightLimitPx)
        {
            hAnchor = HorizontalGrowthAnchor.Left;
            double maxLeftRatio = Math.BitDecrement(LeftEdgeAnchorThreshold);
            anchorX = Math.Clamp((double)(clampedLeft - mb.Left) / monW, 0.0, maxLeftRatio);
        }
        else if (clampedRight > rightLimitPx && clampedLeft >= leftLimitPx)
        {
            hAnchor = HorizontalGrowthAnchor.Right;
            double minRightRatio = Math.BitIncrement(RightEdgeAnchorThreshold);
            anchorX = Math.Clamp((double)(clampedRight - mb.Left) / monW, minRightRatio, 1.0);
        }
        else
        {
            hAnchor = HorizontalGrowthAnchor.Center;
            double centerPx = (clampedLeft + clampedRight) * 0.5;
            anchorX = Math.Clamp((centerPx - mb.Left) / monW, LeftEdgeAnchorThreshold, RightEdgeAnchorThreshold);
        }

        // Preserve passive lyric-row reference edge even if dragged while transport bar is expanded
        int effectivePassiveH = passiveRowHeightPx > 0 && passiveRowHeightPx <= h ? passiveRowHeightPx : h;
        int passiveTop = currentVerticalAnchor == VerticalGrowthAnchor.Top
            ? clampedTop
            : clampedBottom - effectivePassiveH;
        int passiveBottom = passiveTop + effectivePassiveH;

        double bottomLimitPx = mb.Top + BottomEdgeAnchorThreshold * monH;
        VerticalGrowthAnchor vAnchor;
        double anchorY;
        if (passiveBottom > bottomLimitPx)
        {
            vAnchor = VerticalGrowthAnchor.Bottom;
            double minBottomRatio = Math.BitIncrement(BottomEdgeAnchorThreshold);
            anchorY = Math.Clamp((double)(clampedBottom - mb.Top) / monH, minBottomRatio, 1.0);
        }
        else
        {
            vAnchor = VerticalGrowthAnchor.Top;
            anchorY = Math.Clamp((double)(clampedTop - mb.Top) / monH, 0.0, BottomEdgeAnchorThreshold);
        }

        return new FloatingAnchorCoordinate(
            MonitorId: monitor.Id,
            NormalizedX: anchorX,
            NormalizedY: anchorY,
            HorizontalAnchor: hAnchor,
            VerticalAnchor: vAnchor);
    }

    /// <summary>
    /// Computes the fixed bottom-center host HWND canvas bounds on the target monitor (IslandDockMode.Bottom).
    /// </summary>
    public static RectPx ComputeFixedCanvasBounds(MonitorDescriptor monitor, int maxIslandWidthDip)
    {
        double s = monitor.ScaleFactor;
        int clampedMaxDip = Math.Clamp(maxIslandWidthDip, 320, 720);
        int desiredWidthPx = SnapEvenPx(Math.Max(clampedMaxDip, 720) + 96, s);
        int canvasWidth = Math.Min(MakeEven(monitor.MonitorBoundsPx.Width), Math.Max(320, desiredWidthPx));
        int canvasHeight = Math.Min(monitor.MonitorBoundsPx.Height, Math.Max(120, SnapEvenPx(184.0, s)));

        int left = monitor.MonitorBoundsPx.Left + (monitor.MonitorBoundsPx.Width - canvasWidth) / 2;
        int bottom = monitor.MonitorBoundsPx.Bottom;
        int top = bottom - canvasHeight;

        return new RectPx(left, top, left + canvasWidth, bottom);
    }

    /// <summary>
    /// Computes the host HWND canvas bounds for any <see cref="IslandDockMode"/> (`Bottom`, `Top`, or `Floating`).
    /// Never depends on active lyric width or mini-player expansion so SetWindowPos is 0 during playback.
    /// </summary>
    public static RectPx ComputeCanvasBounds(MonitorDescriptor monitor, AppearanceSettings appearance)
    {
        double s = monitor.ScaleFactor;
        RectPx mb = monitor.MonitorBoundsPx;
        int clampedMaxDip = Math.Clamp(appearance.MaxIslandWidthDip, 320, 720);
        int desiredWidthPx = SnapEvenPx(Math.Max(clampedMaxDip, 720) + 96, s);
        int canvasWidth = Math.Min(MakeEven(mb.Width), Math.Max(320, desiredWidthPx));
        int canvasHeight = Math.Min(mb.Height, Math.Max(120, SnapEvenPx(appearance.DockMode == IslandDockMode.Floating ? 204.0 : 184.0, s)));

        switch (appearance.DockMode)
        {
            case IslandDockMode.Top:
            {
                int left = mb.Left + (mb.Width - canvasWidth) / 2;
                int top = mb.Top; // Strictly flush at rcMonitor.top
                return new RectPx(left, top, left + canvasWidth, top + canvasHeight);
            }

            case IslandDockMode.Floating:
            {
                (double nx, double ny) = GetClampedFloatingNormalized(appearance);
                (HorizontalGrowthAnchor hAnchor, VerticalGrowthAnchor vAnchor) = ResolveFloatingGrowthAnchors((nx, ny));

                int anchorScreenX = mb.Left + (int)Math.Round(nx * mb.Width);
                int anchorScreenY = mb.Top + (int)Math.Round(ny * mb.Height);
                int padX = SnapPx(24.0, s);
                int padY = SnapPx(16.0, s);

                int desiredLeft = hAnchor switch
                {
                    HorizontalGrowthAnchor.Left => anchorScreenX - padX,
                    HorizontalGrowthAnchor.Right => anchorScreenX + padX - canvasWidth,
                    _ => anchorScreenX - canvasWidth / 2
                };

                int desiredTop = vAnchor == VerticalGrowthAnchor.Top
                    ? anchorScreenY - padY
                    : anchorScreenY + padY - canvasHeight;

                int clampedLeft = Math.Clamp(desiredLeft, mb.Left, Math.Max(mb.Left, mb.Right - canvasWidth));
                int clampedTop = Math.Clamp(desiredTop, mb.Top, Math.Max(mb.Top, mb.Bottom - canvasHeight));
                return new RectPx(clampedLeft, clampedTop, clampedLeft + canvasWidth, clampedTop + canvasHeight);
            }

            default:
                return ComputeFixedCanvasBounds(monitor, appearance.MaxIslandWidthDip);
        }
    }

    /// <summary>
    /// Computes deterministic track-transition horizontal micro-shift in [-6, +6] even physical px
    /// so vertical hairlines remain integer-pixel aligned while spreading WOLED cumulative wear.
    /// </summary>
    public static int ComputeTrackDriftPx(string? trackKey, int trackSequenceIndex, bool enabled)
    {
        if (!enabled || string.IsNullOrEmpty(trackKey))
        {
            return 0;
        }

        uint hash = 2166136261u;
        foreach (char c in trackKey)
        {
            hash ^= c;
            hash *= 16777619u;
        }

        double seed = ((hash & 0xFFFF) / 65536.0) + Math.Max(0, trackSequenceIndex) * 0.6180339887498949;
        double frac = seed - Math.Floor(seed);
        int raw = (int)Math.Round(MaxWoledTrackDriftPx * (2.0 * frac - 1.0));
        raw = Math.Clamp(raw, -MaxWoledTrackDriftPx, MaxWoledTrackDriftPx);

        return raw >= 0 ? (raw & ~1) : -((-raw) & ~1);
    }

    public static IslandLayoutMetrics ComputeLayout(
        MonitorDescriptor monitor,
        AppearanceSettings appearance,
        double desiredLyricWidthPx,
        bool isExpanded,
        bool hasSecondLine,
        bool compactMode,
        int driftOffsetPx)
    {
        double s = monitor.ScaleFactor;
        double u = Math.Clamp(appearance.ScalePercent, 50, 200) / 100.0;
        IslandDockMode dockMode = Enum.IsDefined(appearance.DockMode) ? appearance.DockMode : IslandDockMode.Bottom;
        bool isFloating = dockMode == IslandDockMode.Floating;
        bool isFloatingUnlocked = isFloating && !appearance.FloatingLocked;

        RectPx canvas = ComputeCanvasBounds(monitor, appearance with { DockMode = dockMode });
        (HorizontalGrowthAnchor hAnchor, VerticalGrowthAnchor vAnchor) = ResolveGrowthAnchors(appearance with { DockMode = dockMode });

        bool twoLineEffective = appearance.TwoLines && hasSecondLine && !compactMode;
        int lyricRowHeightPx = twoLineEffective
            ? Math.Max(32, SnapEvenPx(BaseTwoLineHeightDip * u, s))
            : Math.Max(26, SnapEvenPx(BaseSingleLineHeightDip * u, s));

        int transportHeaderHeightPx = isExpanded
            ? Math.Max(30, SnapEvenPx(BaseExpandedHeaderDip * Math.Max(u, 0.85), s))
            : 0;

        int maxCanvasIslandH = Math.Max(26, canvas.Height - (isFloating ? 16 : 8));
        int totalHeightPx = Math.Min(maxCanvasIslandH, lyricRowHeightPx + transportHeaderHeightPx);
        totalHeightPx = MakeEven(totalHeightPx);

        int outerPadPx = Math.Max(8, SnapPx(11.0 * u, s));
        int slotGapPx = Math.Max(6, SnapPx(8.5 * u, s));

        int coverSizePx = appearance.ShowCoverArt
            ? Math.Max(16, SnapEvenPx((twoLineEffective ? 28.0 : 24.0) * u, s))
            : 0;
        float coverRadiusPx = appearance.ShowCoverArt
            ? Math.Max(2.0f, (float)(5.0 * s * Math.Max(0.80, u)))
            : 0.0f;

        int bandCount = Math.Clamp(appearance.SpectrumBands, 3, 5);
        int barWidthPx = Math.Max(2, SnapPx(2.0 * Math.Max(0.85, u), s));
        int barGapPx = Math.Max(2, SnapPx(2.0 * Math.Max(0.85, u), s));
        int spectrumWidthPx = appearance.ShowSpectrum
            ? bandCount * barWidthPx + (bandCount - 1) * barGapPx
            : 0;
        int spectrumHeightPx = appearance.ShowSpectrum
            ? Math.Max(12, SnapEvenPx(18.0 * u, s))
            : 0;

        int chromeFixedWidthPx = outerPadPx * 2
            + (coverSizePx > 0 ? coverSizePx + (compactMode ? 0 : slotGapPx) : 0)
            + (spectrumWidthPx > 0 ? spectrumWidthPx + (compactMode ? 0 : slotGapPx) : 0)
            + (compactMode && coverSizePx > 0 && spectrumWidthPx > 0 ? slotGapPx : 0);

        int screenMarginPx = isFloating ? Math.Max(4, SnapPx(FloatingScreenMarginDip, s)) : 4;
        int maxMonitorSpanPx = Math.Max(180, monitor.MonitorBoundsPx.Width - screenMarginPx * 2);
        int maxIslandWidthPx = Math.Min(
            Math.Min(canvas.Width - 24, maxMonitorSpanPx),
            Math.Max(220, SnapEvenPx(Math.Clamp(appearance.MaxIslandWidthDip, 320, 720), s)));
        int minCollapsedWidthPx = compactMode
            ? Math.Max(76, MakeEven(chromeFixedWidthPx + SnapPx(6, s)))
            : Math.Max(168, SnapEvenPx(190.0 * Math.Max(u, 0.75), s));
        int minIslandWidthPx = Math.Min(maxIslandWidthPx, minCollapsedWidthPx);

        int maxLyricViewportWidthPx = Math.Max(64, maxIslandWidthPx - chromeFixedWidthPx);
        int clampedLyricWidthPx = compactMode
            ? 0
            : Math.Clamp((int)Math.Ceiling(Math.Max(0.0, desiredLyricWidthPx)), 0, maxLyricViewportWidthPx);

        int islandWidthPx = MakeEven(Math.Clamp(chromeFixedWidthPx + clampedLyricWidthPx, minIslandWidthPx, maxIslandWidthPx));

        // Apply WOLED micro-drift only on center-anchored locked/bezel modes so unlocked floating drag stays pixel-exact
        int clampedDrift = 0;
        if (!isFloatingUnlocked && hAnchor == HorizontalGrowthAnchor.Center)
        {
            clampedDrift = Math.Clamp(driftOffsetPx, -MaxWoledTrackDriftPx, MaxWoledTrackDriftPx);
            clampedDrift = clampedDrift >= 0 ? (clampedDrift & ~1) : -((-clampedDrift) & ~1);
        }

        int leftCanvasPx;
        int rightCanvasPx;
        int topCanvasPx;
        int bottomCanvasPx;

        float topRadiusPx;
        float bottomRadiusPx;
        bool hasOpenBottomRim = false;
        bool hasOpenTopRim = false;
        bool groundingShadeAtTop = false;
        float groundingShadeHeightPx = 0.0f;
        int bezelReflectionWidthPx = 0;
        float bezelReflectionY = canvas.Height - 0.5f;

        if (isFloating)
        {
            RectPx mb = monitor.MonitorBoundsPx;
            (double nx, double ny) = GetClampedFloatingNormalized(appearance);
            int anchorScreenX = mb.Left + (int)Math.Round(nx * mb.Width);
            int anchorScreenY = mb.Top + (int)Math.Round(ny * mb.Height);

            int desiredScreenLeft = hAnchor switch
            {
                HorizontalGrowthAnchor.Left => anchorScreenX,
                HorizontalGrowthAnchor.Right => anchorScreenX - islandWidthPx,
                _ => anchorScreenX - islandWidthPx / 2 + clampedDrift
            };

            int desiredScreenTop = vAnchor == VerticalGrowthAnchor.Top
                ? anchorScreenY
                : anchorScreenY - totalHeightPx;

            int minScreenLeft = Math.Max(mb.Left + screenMarginPx, canvas.Left + 8);
            int maxScreenLeft = Math.Min(mb.Right - screenMarginPx - islandWidthPx, canvas.Right - 8 - islandWidthPx);
            int clampedScreenLeft = Math.Clamp(desiredScreenLeft, minScreenLeft, Math.Max(minScreenLeft, maxScreenLeft));

            int minScreenTop = Math.Max(mb.Top + screenMarginPx, canvas.Top + 8);
            int maxScreenTop = Math.Min(mb.Bottom - screenMarginPx - totalHeightPx, canvas.Bottom - 8 - totalHeightPx);
            int clampedScreenTop = Math.Clamp(desiredScreenTop, minScreenTop, Math.Max(minScreenTop, maxScreenTop));

            leftCanvasPx = clampedScreenLeft - canvas.Left;
            rightCanvasPx = leftCanvasPx + islandWidthPx;
            topCanvasPx = clampedScreenTop - canvas.Top;
            bottomCanvasPx = topCanvasPx + totalHeightPx;

            // Floating pill ALWAYS renders as a full-capsule Liquid Glass pill (R = H / 2, 16 DIP expanded)
            float targetR = isExpanded
                ? (float)(MicroGapExpandedRadiusDip * s)
                : totalHeightPx * 0.5f;
            float clampedR = Math.Min(targetR, Math.Min(totalHeightPx * 0.5f, islandWidthPx * 0.5f));
            topRadiusPx = clampedR;
            bottomRadiusPx = clampedR;
        }
        else if (dockMode == IslandDockMode.Top)
        {
            int topGapPx = appearance.Shape == GlassShape.MicroGapPill
                ? Math.Max(1, SnapPx(MicroGapDip, s))
                : 0;

            topCanvasPx = topGapPx;
            bottomCanvasPx = topCanvasPx + totalHeightPx;
            leftCanvasPx = (canvas.Width - islandWidthPx) / 2 + clampedDrift;
            leftCanvasPx = Math.Clamp(leftCanvasPx, 4, Math.Max(4, canvas.Width - islandWidthPx - 4));
            rightCanvasPx = leftCanvasPx + islandWidthPx;
            bezelReflectionY = 0.5f;

            if (appearance.Shape == GlassShape.MicroGapPill)
            {
                float targetR = isExpanded
                    ? (float)(MicroGapExpandedRadiusDip * s)
                    : totalHeightPx * 0.5f;
                float clampedR = Math.Min(targetR, Math.Min(totalHeightPx * 0.5f, islandWidthPx * 0.5f));
                topRadiusPx = clampedR;
                bottomRadiusPx = clampedR;
                bezelReflectionWidthPx = appearance.BezelReflectionLine
                    ? Math.Max(24, MakeEven((int)Math.Round(islandWidthPx * BezelReflectionWidthRatio)))
                    : 0;
            }
            else
            {
                // Mirrored FlushTopTab: top = 0px flush at rcMonitor.top, R_top = 0, R_bottom = 15/17 DIP,
                // open 3-edge 1px hairline (Left + Bottom + Right, border-top = 0) + 10 DIP top inner grounding shade!
                float targetBottomR = (float)((isExpanded ? FlushTabExpandedTopRadiusDip : FlushTabTopRadiusDip) * s);
                topRadiusPx = 0.0f;
                bottomRadiusPx = Math.Min(targetBottomR, Math.Min((float)totalHeightPx, islandWidthPx * 0.5f));
                hasOpenTopRim = true;
                groundingShadeAtTop = true;
                groundingShadeHeightPx = Math.Min(totalHeightPx * 0.6f, (float)(FlushGroundingShadeDip * s));
            }
        }
        else
        {
            // IslandDockMode.Bottom (Default — preserves 100% existing bottom-bezel math)
            int bottomGapPx = appearance.Shape == GlassShape.MicroGapPill
                ? Math.Max(1, SnapPx(MicroGapDip, s))
                : 0;

            bottomCanvasPx = canvas.Height - bottomGapPx;
            topCanvasPx = bottomCanvasPx - totalHeightPx;
            leftCanvasPx = (canvas.Width - islandWidthPx) / 2 + clampedDrift;
            leftCanvasPx = Math.Clamp(leftCanvasPx, 4, Math.Max(4, canvas.Width - islandWidthPx - 4));
            rightCanvasPx = leftCanvasPx + islandWidthPx;
            bezelReflectionY = canvas.Height - 0.5f;

            if (appearance.Shape == GlassShape.MicroGapPill)
            {
                float targetR = isExpanded
                    ? (float)(MicroGapExpandedRadiusDip * s)
                    : totalHeightPx * 0.5f;
                float clampedR = Math.Min(targetR, Math.Min(totalHeightPx * 0.5f, islandWidthPx * 0.5f));
                topRadiusPx = clampedR;
                bottomRadiusPx = clampedR;
                bezelReflectionWidthPx = appearance.BezelReflectionLine
                    ? Math.Max(24, MakeEven((int)Math.Round(islandWidthPx * BezelReflectionWidthRatio)))
                    : 0;
            }
            else
            {
                float targetTopR = (float)((isExpanded ? FlushTabExpandedTopRadiusDip : FlushTabTopRadiusDip) * s);
                topRadiusPx = Math.Min(targetTopR, Math.Min((float)totalHeightPx, islandWidthPx * 0.5f));
                bottomRadiusPx = 0.0f;
                hasOpenBottomRim = true;
                groundingShadeHeightPx = Math.Min(totalHeightPx * 0.6f, (float)(FlushGroundingShadeDip * s));
            }
        }

        var islandBox = new IslandBoxPx(
            Left: leftCanvasPx,
            Top: topCanvasPx,
            Right: rightCanvasPx,
            Bottom: bottomCanvasPx,
            TopRadiusPx: topRadiusPx,
            BottomRadiusPx: bottomRadiusPx,
            HasOpenBottomRim: hasOpenBottomRim,
            GroundingShadeHeightPx: groundingShadeHeightPx,
            BezelReflectionWidthPx: bezelReflectionWidthPx,
            BezelReflectionY: bezelReflectionY,
            HasOpenTopRim: hasOpenTopRim,
            GroundingShadeAtTop: groundingShadeAtTop);

        var islandScreenPx = new RectPx(
            canvas.Left + leftCanvasPx,
            canvas.Top + topCanvasPx,
            canvas.Left + rightCanvasPx,
            canvas.Top + bottomCanvasPx);

        // Keep lyric row anchored on the stationary edge so cover/lyrics/spectrum never jump vertically during expansion!
        int lyricBandTop;
        int lyricBandBottom;
        int transportTop;
        int transportBottom;
        float dividerY;

        if (vAnchor == VerticalGrowthAnchor.Top)
        {
            lyricBandTop = topCanvasPx;
            lyricBandBottom = Math.Min(bottomCanvasPx, topCanvasPx + lyricRowHeightPx);
            transportTop = lyricBandBottom;
            transportBottom = bottomCanvasPx;
            dividerY = lyricBandBottom + 0.5f;
        }
        else
        {
            lyricBandBottom = bottomCanvasPx;
            lyricBandTop = Math.Max(topCanvasPx, bottomCanvasPx - lyricRowHeightPx);
            transportTop = topCanvasPx;
            transportBottom = lyricBandTop;
            dividerY = lyricBandTop - 0.5f;
        }

        int actualLyricBandH = Math.Max(1, lyricBandBottom - lyricBandTop);
        int contentLeft = leftCanvasPx + outerPadPx;
        int contentRight = rightCanvasPx - outerPadPx;

        RectPx coverRect = new(0, 0, 0, 0);
        if (coverSizePx > 0)
        {
            int coverTop = lyricBandTop + (actualLyricBandH - coverSizePx) / 2;
            coverRect = new RectPx(contentLeft, coverTop, contentLeft + coverSizePx, coverTop + coverSizePx);
            contentLeft += coverSizePx + (compactMode ? 0 : slotGapPx);
        }

        RectPx spectrumRect = new(0, 0, 0, 0);
        if (spectrumWidthPx > 0)
        {
            int specLeft = contentRight - spectrumWidthPx;
            int specTop = lyricBandTop + (actualLyricBandH - spectrumHeightPx) / 2;
            spectrumRect = new RectPx(specLeft, specTop, contentRight, specTop + spectrumHeightPx);
            contentRight = specLeft - (compactMode ? 0 : slotGapPx);
        }

        int viewportLeft = Math.Min(contentLeft, contentRight);
        int viewportRight = Math.Max(contentLeft, contentRight);
        var lyricViewport = new RectPx(viewportLeft, lyricBandTop, viewportRight, lyricBandBottom);

        TransportBarLayoutPx transportLayout = ComputeTransportBarLayout(
            isExpanded,
            leftCanvasPx,
            rightCanvasPx,
            transportTop,
            transportBottom,
            dividerY,
            s);

        return new IslandLayoutMetrics(
            DpiScale: s,
            UserScale: u,
            CanvasScreenPx: canvas,
            IslandCanvasPx: islandBox,
            IslandScreenPx: islandScreenPx,
            CoverArtCanvasPx: coverRect,
            CoverArtRadiusPx: coverRadiusPx,
            LyricViewportCanvasPx: lyricViewport,
            SpectrumCanvasPx: spectrumRect,
            MaxIslandWidthPx: maxIslandWidthPx,
            MinIslandWidthPx: minIslandWidthPx,
            MaxLyricViewportWidthPx: maxLyricViewportWidthPx,
            DriftOffsetPx: clampedDrift,
            IsExpanded: isExpanded,
            IsTwoLine: twoLineEffective,
            TransportBar: transportLayout,
            DockMode: dockMode,
            HorizontalAnchor: hAnchor,
            VerticalAnchor: vAnchor,
            IsFloatingUnlocked: isFloatingUnlocked);
    }

    private static TransportBarLayoutPx ComputeTransportBarLayout(
        bool isExpanded,
        int islandLeft,
        int islandRight,
        int rowTop,
        int rowBottom,
        float dividerYCanvasPx,
        double dpiScale)
    {
        if (!isExpanded || rowBottom <= rowTop)
        {
            var empty = new RectPx(0, 0, 0, 0);
            return new TransportBarLayoutPx(empty, empty, empty, empty, empty, dividerYCanvasPx);
        }

        int padX = Math.Max(10, SnapPx(12.0, dpiScale));
        int rowHeight = rowBottom - rowTop;
        int btnSize = Math.Min(rowHeight - 4, Math.Max(22, SnapEvenPx(26.0, dpiScale)));
        int btnGap = Math.Max(4, SnapPx(4.0, dpiScale));
        int btnTop = rowTop + (rowHeight - btnSize) / 2;

        int nextRight = islandRight - padX;
        int nextLeft = nextRight - btnSize;
        int playRight = nextLeft - btnGap;
        int playLeft = playRight - btnSize;
        int prevRight = playLeft - btnGap;
        int prevLeft = prevRight - btnSize;

        int titleLeft = islandLeft + padX;
        int titleRight = Math.Max(titleLeft, prevLeft - SnapPx(10.0, dpiScale));

        return new TransportBarLayoutPx(
            RowBoundsCanvasPx: new RectPx(islandLeft, rowTop, islandRight, rowBottom),
            PreviousButtonCanvasPx: new RectPx(prevLeft, btnTop, prevRight, btnTop + btnSize),
            PlayPauseButtonCanvasPx: new RectPx(playLeft, btnTop, playRight, btnTop + btnSize),
            NextButtonCanvasPx: new RectPx(nextLeft, btnTop, nextRight, btnTop + btnSize),
            TitleArtistBoundsCanvasPx: new RectPx(titleLeft, rowTop + 2, titleRight, rowBottom - 2),
            DividerYCanvasPx: dividerYCanvasPx);
    }

    public static uint ResolveEffectiveGlassTintArgb(AppearanceSettings appearance, double? backdropLuminance = null)
    {
        uint rawTint = appearance.GlassTintArgb;
        uint rgb = rawTint == 0u ? 0x0016161Au : (rawTint & 0x00FFFFFFu);
        byte alpha = (byte)(rawTint >> 24);

        // Apply adaptive bright-backdrop boost ONLY when GlassBlurEnabled and alpha < 220
        if (appearance.AdaptiveBrightBackdropTint
            && appearance.GlassBlurEnabled
            && alpha < 220
            && backdropLuminance.HasValue
            && backdropLuminance.Value > 0.72)
        {
            if (rawTint == DefaultDarkTintArgb)
            {
                return AdaptiveBrightTintArgb;
            }

            byte boostedAlpha = (byte)Math.Clamp(alpha + 30, 30, 220);
            return ((uint)boostedAlpha << 24) | 0x0018181Cu;
        }

        return ((uint)alpha << 24) | rgb;
    }

    /// <summary>
    /// Computes specular 1px hairline rim alpha in [0.08..0.15] scaled gracefully by glass tint opacity &amp; blur state,
    /// or 0.0f when completely invisible backdrop (!GlassBlurEnabled &amp;&amp; alpha == 0), or luminous 0.28f when unlocked floating.
    /// </summary>
    public static float ComputeHairlineRimAlpha(AppearanceSettings appearance, bool isFloatingUnlocked = false, bool isFlushBezel = false)
    {
        if (isFloatingUnlocked)
        {
            return 0.28f;
        }

        byte a = (byte)(appearance.GlassTintArgb >> 24);
        float t = a / 255.0f;

        if (!appearance.GlassBlurEnabled)
        {
            if (a == 0)
            {
                return 0.0f;
            }
            if (t < 0.08f)
            {
                return 0.08f * (t / 0.08f);
            }
        }

        // Smooth bell-shaped subtlety curve within [0.08..0.15]:
        // ~0.11 at 0% clear ice, ~0.14..0.15 at 54% standard smoky glass, ~0.095 at 100% classic solid black
        float baseAlpha;
        if (t <= 0.54f)
        {
            float k = t / 0.54f;
            baseAlpha = 0.11f + (isFlushBezel ? 0.04f : 0.03f) * k;
        }
        else
        {
            float k = (t - 0.54f) / 0.46f;
            float peak = isFlushBezel ? 0.15f : 0.14f;
            baseAlpha = peak - (peak - 0.095f) * k;
        }

        return Math.Clamp(baseAlpha, 0.08f, 0.15f);
    }

    public static Color4 ArgbToColor4(uint argb, bool clampWoledPeak = false, float opacityMultiplier = 1.0f)
    {
        byte a = (byte)(argb >> 24);
        byte r = (byte)(argb >> 16);
        byte g = (byte)(argb >> 8);
        byte b = (byte)argb;

        if (clampWoledPeak)
        {
            if (r > WoledMaxSrgbByte) r = WoledMaxSrgbByte;
            if (g > WoledMaxSrgbByte) g = WoledMaxSrgbByte;
            if (b > WoledMaxSrgbByte) b = WoledMaxSrgbByte;
        }

        float alpha = Math.Clamp((a / 255f) * opacityMultiplier, 0f, 1f);
        return new Color4(r / 255f, g / 255f, b / 255f, alpha);
    }

    public static Vector4 ArgbToVector4(uint argb)
    {
        Color4 c = ArgbToColor4(argb, clampWoledPeak: false);
        return new Vector4(c.R, c.G, c.B, c.A);
    }
}

internal static class RectPxExtensions
{
    public static RectPx Inflate(this RectPx rect, int dx, int dy) =>
        new(rect.Left - dx, rect.Top - dy, rect.Right + dx, rect.Bottom + dy);
}
