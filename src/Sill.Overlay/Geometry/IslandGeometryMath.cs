#nullable enable
using System;
using System.Numerics;
using Sill.Contracts;
using Vortice.Mathematics;

namespace Sill.Overlay.Geometry;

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
    float BezelReflectionY)
{
    public float Width => Right - Left;
    public float Height => Bottom - Top;
    public float CenterX => (Left + Right) * 0.5f;
}

/// <summary>
/// Transport button identifier inside the upward Ctrl+Hover track-skip bar.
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
    TransportBarLayoutPx TransportBar);

/// <summary>
/// Deterministic pixel-snapped optical and layout math for FlushBottomTab (Candidate A)
/// and MicroGapPill (Candidate B) at arbitrary PerMonitorV2 DPI scales.
/// </summary>
public static class IslandGeometryMath
{
    // Calibrated so ScalePercent = 75 at 125% DPI (s = 1.25) yields 40 even-snapped physical px (~38-40px baseline).
    public const double BaseSingleLineHeightDip = 41.6;
    public const double BaseTwoLineHeightDip = 57.6;
    public const double BaseExpandedHeaderDip = 36.0;

    public const double FlushTabTopRadiusDip = 15.0;
    public const double FlushTabExpandedTopRadiusDip = 17.0;
    public const double MicroGapDip = 2.5;
    public const double MicroGapExpandedRadiusDip = 16.0;
    public const double FlushGroundingShadeDip = 10.0;
    public const double BezelReflectionWidthRatio = 0.62;
    public const int MaxWoledTrackDriftPx = 6;

    // WinShun restrained Liquid Glass tokens
    public const float GlassBlurSigmaDip = 18.0f;
    public const float GlassSaturation = 1.35f;
    public const uint DefaultDarkTintArgb = 0x8A16161A;   // rgba(22, 22, 26, 0.54)
    public const uint AdaptiveBrightTintArgb = 0xA818181C; // rgba(24, 24, 28, 0.66)
    public const byte WoledMaxSrgbByte = 0xF5;             // Peak white 0xFFF2F2F5 protection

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

    /// <summary>
    /// Computes the fixed bottom-center host HWND canvas bounds on the target monitor.
    /// SetWindowPos is NEVER called during lyric, width, hover, or mini-player animations.
    /// </summary>
    public static RectPx ComputeFixedCanvasBounds(MonitorDescriptor monitor, int maxIslandWidthDip)
    {
        double s = monitor.ScaleFactor;
        int clampedMaxDip = Math.Clamp(maxIslandWidthDip, 320, 720);
        int desiredWidthPx = SnapEvenPx(Math.Max(clampedMaxDip, 720) + 96, s);
        int canvasWidth = Math.Min(MakeEven(monitor.MonitorBoundsPx.Width), Math.Max(320, desiredWidthPx));
        int canvasHeight = Math.Min(monitor.MonitorBoundsPx.Height, Math.Max(120, SnapEvenPx(184.0, s)));

        int left = monitor.MonitorBoundsPx.Left + (monitor.MonitorBoundsPx.Width - canvasWidth) / 2;
        int bottom = monitor.MonitorBoundsPx.Bottom; // Strictly flush at rcMonitor.bottom (Y = 1440)
        int top = bottom - canvasHeight;

        return new RectPx(left, top, left + canvasWidth, bottom);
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

        // Combine golden-ratio quasi-random sequence with deterministic FNV-1a seed from TrackKey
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

        // Snap to even pixel offset (-6, -4, -2, 0, +2, +4, +6) so center +/- Width/2 stays integer-aligned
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
        RectPx canvas = ComputeFixedCanvasBounds(monitor, appearance.MaxIslandWidthDip);

        bool twoLineEffective = appearance.TwoLines && hasSecondLine && !compactMode;
        int lyricRowHeightPx = twoLineEffective
            ? Math.Max(32, SnapEvenPx(BaseTwoLineHeightDip * u, s))
            : Math.Max(26, SnapEvenPx(BaseSingleLineHeightDip * u, s));

        int transportHeaderHeightPx = isExpanded
            ? Math.Max(30, SnapEvenPx(BaseExpandedHeaderDip * Math.Max(u, 0.85), s))
            : 0;

        int totalHeightPx = Math.Min(canvas.Height - 8, lyricRowHeightPx + transportHeaderHeightPx);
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

        int maxIslandWidthPx = Math.Min(
            canvas.Width - 24,
            Math.Max(220, SnapEvenPx(Math.Clamp(appearance.MaxIslandWidthDip, 320, 720), s)));
        int minCollapsedWidthPx = compactMode
            ? Math.Max(76, MakeEven(chromeFixedWidthPx + SnapPx(6, s)))
            : Math.Max(168, SnapEvenPx(190.0 * Math.Max(u, 0.75), s));
        int minExpandedWidthPx = minCollapsedWidthPx;
        int minIslandWidthPx = isExpanded ? minExpandedWidthPx : minCollapsedWidthPx;

        int maxLyricViewportWidthPx = Math.Max(64, maxIslandWidthPx - chromeFixedWidthPx);
        int clampedLyricWidthPx = compactMode
            ? 0
            : Math.Clamp((int)Math.Ceiling(Math.Max(0.0, desiredLyricWidthPx)), 0, maxLyricViewportWidthPx);

        int islandWidthPx = MakeEven(Math.Clamp(chromeFixedWidthPx + clampedLyricWidthPx, minIslandWidthPx, maxIslandWidthPx));

        // Vertical anchor strictly follows GlassShape (ONLY FlushBottomTab and MicroGapPill exist)
        int bottomGapPx = appearance.Shape == GlassShape.MicroGapPill
            ? Math.Max(1, SnapPx(MicroGapDip, s))
            : 0;

        int bottomCanvasPx = canvas.Height - bottomGapPx;
        int topCanvasPx = bottomCanvasPx - totalHeightPx;

        int clampedDrift = Math.Clamp(driftOffsetPx, -MaxWoledTrackDriftPx, MaxWoledTrackDriftPx);
        clampedDrift = clampedDrift >= 0 ? (clampedDrift & ~1) : -((-clampedDrift) & ~1);

        int leftCanvasPx = (canvas.Width - islandWidthPx) / 2 + clampedDrift;
        leftCanvasPx = Math.Clamp(leftCanvasPx, 4, Math.Max(4, canvas.Width - islandWidthPx - 4));
        int rightCanvasPx = leftCanvasPx + islandWidthPx;

        float topRadiusPx;
        float bottomRadiusPx;
        bool hasOpenBottomRim;
        float groundingShadeHeightPx;
        int bezelReflectionWidthPx;
        float bezelReflectionY;

        if (appearance.Shape == GlassShape.MicroGapPill)
        {
            float targetR = isExpanded
                ? (float)(MicroGapExpandedRadiusDip * s)
                : totalHeightPx * 0.5f;
            float clampedR = Math.Min(targetR, Math.Min(totalHeightPx * 0.5f, islandWidthPx * 0.5f));
            topRadiusPx = clampedR;
            bottomRadiusPx = clampedR;
            hasOpenBottomRim = false;
            groundingShadeHeightPx = 0.0f;
            bezelReflectionWidthPx = appearance.BezelReflectionLine
                ? Math.Max(24, MakeEven((int)Math.Round(islandWidthPx * BezelReflectionWidthRatio)))
                : 0;
            bezelReflectionY = canvas.Height - 0.5f;
        }
        else
        {
            // GlassShape.FlushBottomTab (Default Candidate A)
            float targetTopR = (float)((isExpanded ? FlushTabExpandedTopRadiusDip : FlushTabTopRadiusDip) * s);
            topRadiusPx = Math.Min(targetTopR, Math.Min((float)totalHeightPx, islandWidthPx * 0.5f));
            bottomRadiusPx = 0.0f;
            hasOpenBottomRim = true;
            groundingShadeHeightPx = Math.Min(totalHeightPx * 0.6f, (float)(FlushGroundingShadeDip * s));
            bezelReflectionWidthPx = 0;
            bezelReflectionY = canvas.Height - 0.5f;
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
            BezelReflectionY: bezelReflectionY);

        var islandScreenPx = new RectPx(
            canvas.Left + leftCanvasPx,
            canvas.Top + topCanvasPx,
            canvas.Left + rightCanvasPx,
            canvas.Top + bottomCanvasPx);

        // Lower lyric band inside the island
        int lyricBandTop = bottomCanvasPx - lyricRowHeightPx;
        int lyricBandBottom = bottomCanvasPx;
        int contentLeft = leftCanvasPx + outerPadPx;
        int contentRight = rightCanvasPx - outerPadPx;

        RectPx coverRect = new(0, 0, 0, 0);
        if (coverSizePx > 0)
        {
            int coverTop = lyricBandTop + (lyricRowHeightPx - coverSizePx) / 2;
            coverRect = new RectPx(contentLeft, coverTop, contentLeft + coverSizePx, coverTop + coverSizePx);
            contentLeft += coverSizePx + (compactMode ? 0 : slotGapPx);
        }

        RectPx spectrumRect = new(0, 0, 0, 0);
        if (spectrumWidthPx > 0)
        {
            int specLeft = contentRight - spectrumWidthPx;
            int specTop = lyricBandTop + (lyricRowHeightPx - spectrumHeightPx) / 2;
            spectrumRect = new RectPx(specLeft, specTop, contentRight, specTop + spectrumHeightPx);
            contentRight = specLeft - (compactMode ? 0 : slotGapPx);
        }

        int viewportLeft = Math.Min(contentLeft, contentRight);
        int viewportRight = Math.Max(contentLeft, contentRight);
        // Optical vertical bias (-1px) so baseline sits slightly above optical bottom weight
        var lyricViewport = new RectPx(viewportLeft, lyricBandTop, viewportRight, lyricBandBottom);

        TransportBarLayoutPx transportLayout = ComputeTransportBarLayout(
            isExpanded,
            leftCanvasPx,
            rightCanvasPx,
            topCanvasPx,
            lyricBandTop,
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
            TransportBar: transportLayout);
    }

    private static TransportBarLayoutPx ComputeTransportBarLayout(
        bool isExpanded,
        int islandLeft,
        int islandRight,
        int islandTop,
        int lyricBandTop,
        double dpiScale)
    {
        if (!isExpanded || lyricBandTop <= islandTop)
        {
            var empty = new RectPx(0, 0, 0, 0);
            return new TransportBarLayoutPx(empty, empty, empty, empty, empty, lyricBandTop);
        }

        int padX = Math.Max(10, SnapPx(12.0, dpiScale));
        int rowHeight = lyricBandTop - islandTop;
        int btnSize = Math.Min(rowHeight - 4, Math.Max(22, SnapEvenPx(26.0, dpiScale)));
        int btnGap = Math.Max(4, SnapPx(4.0, dpiScale));
        int btnTop = islandTop + (rowHeight - btnSize) / 2;

        int nextRight = islandRight - padX;
        int nextLeft = nextRight - btnSize;
        int playRight = nextLeft - btnGap;
        int playLeft = playRight - btnSize;
        int prevRight = playLeft - btnGap;
        int prevLeft = prevRight - btnSize;

        int titleLeft = islandLeft + padX;
        int titleRight = Math.Max(titleLeft, prevLeft - SnapPx(10.0, dpiScale));

        return new TransportBarLayoutPx(
            RowBoundsCanvasPx: new RectPx(islandLeft, islandTop, islandRight, lyricBandTop),
            PreviousButtonCanvasPx: new RectPx(prevLeft, btnTop, prevRight, btnTop + btnSize),
            PlayPauseButtonCanvasPx: new RectPx(playLeft, btnTop, playRight, btnTop + btnSize),
            NextButtonCanvasPx: new RectPx(nextLeft, btnTop, nextRight, btnTop + btnSize),
            TitleArtistBoundsCanvasPx: new RectPx(titleLeft, islandTop + 2, titleRight, lyricBandTop - 2),
            DividerYCanvasPx: lyricBandTop - 0.5f);
    }

    public static uint ResolveEffectiveGlassTintArgb(AppearanceSettings appearance, double? backdropLuminance = null)
    {
        if (appearance.AdaptiveBrightBackdropTint && backdropLuminance.HasValue && backdropLuminance.Value > 0.72)
        {
            return AdaptiveBrightTintArgb;
        }

        return appearance.GlassTintArgb != 0 ? appearance.GlassTintArgb : DefaultDarkTintArgb;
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
