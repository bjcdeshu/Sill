#nullable enable
using System;
using System.Numerics;
using Sill.Contracts;
using Sill.Overlay.Geometry;
using Sill.Overlay.Rendering;
using Vortice.Direct2D1;
using Xunit;

namespace Sill.Overlay.Tests;

public sealed class IslandGeometryTests
{
    private static readonly MonitorDescriptor Monitor2560At125Dpi = new(
        Id: "GO27Q24G",
        Label: "GIGABYTE GO27Q24G",
        MonitorBoundsPx: new RectPx(0, 0, 2560, 1440),
        WorkBoundsPx: new RectPx(0, 0, 2560, 1440),
        Dpi: 120, // 125% DPI (s = 1.25)
        IsPrimary: true);

    private static readonly MonitorDescriptor SecondaryMonitorAt150Dpi = new(
        Id: "DELL_U2723QE",
        Label: "Secondary 4K",
        MonitorBoundsPx: new RectPx(2560, 0, 5120, 1440),
        WorkBoundsPx: new RectPx(2560, 0, 5120, 1400),
        Dpi: 144, // 150% DPI (s = 1.50)
        IsPrimary: false);

    [Fact]
    public void FlushBottomTab_Default75PercentScale_IsFlushAt1440With15DipTopRadiusAndOpenBottom()
    {
        var appearance = new AppearanceSettings(
            Shape: GlassShape.FlushBottomTab,
            ScalePercent: 75,
            TwoLines: false,
            MaxIslandWidthDip: 720);

        IslandLayoutMetrics layout = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi,
            appearance,
            desiredLyricWidthPx: 260,
            isExpanded: false,
            hasSecondLine: false,
            compactMode: false,
            driftOffsetPx: 0);

        // Flush at rcMonitor.bottom = 1440 (0px gap)
        Assert.Equal(1440, layout.CanvasScreenPx.Bottom);
        Assert.Equal(1440, layout.IslandScreenPx.Bottom);

        // Compact ScalePercent = 75 single-line height ~38-40px at 125% DPI, even-snapped
        Assert.InRange(layout.IslandScreenPx.Height, 38, 40);
        Assert.Equal(0, layout.IslandScreenPx.Height % 2);
        Assert.Equal(0, layout.IslandScreenPx.Width % 2);

        // R_top = 15 DIP * 1.25 = 18.75px, R_bottom = 0, open 3-edge rim, 8 DIP grounding shade (10.0px @ 125% DPI), no bezel line
        Assert.Equal(18.75f, layout.IslandCanvasPx.TopRadiusPx, precision: 2);
        Assert.Equal(0f, layout.IslandCanvasPx.BottomRadiusPx, precision: 3);
        Assert.True(layout.IslandCanvasPx.HasOpenBottomRim);
        Assert.False(layout.IslandCanvasPx.HasOpenTopRim);
        Assert.Equal(10.0f, layout.IslandCanvasPx.GroundingShadeHeightPx, precision: 2);
        Assert.Equal(0, layout.IslandCanvasPx.BezelReflectionWidthPx);
    }

    [Fact]
    public void FlushBottomTab_WhenExpandedUpward_LocksBottomAt1440AndUses17DipTopRadius()
    {
        var appearance = new AppearanceSettings(Shape: GlassShape.FlushBottomTab, ScalePercent: 75);

        IslandLayoutMetrics collapsed = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, appearance, 240, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        IslandLayoutMetrics expanded = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, appearance, 240, isExpanded: true, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);

        // Fixed host canvas NEVER resizes or moves
        Assert.Equal(collapsed.CanvasScreenPx, expanded.CanvasScreenPx);

        // Y_bottom strictly locked at 1440; grows upward only
        Assert.Equal(1440, expanded.IslandScreenPx.Bottom);
        Assert.True(expanded.IslandScreenPx.Top < collapsed.IslandScreenPx.Top);
        Assert.Equal(17.0f * 1.25f, expanded.IslandCanvasPx.TopRadiusPx, precision: 2);

        // Transport bar exposes ONLY Previous, PlayPause, Next hit boxes
        var bar = expanded.TransportBar;
        Assert.Equal(TransportButtonKind.Previous, bar.HitTestCanvas(bar.PreviousButtonCanvasPx.Left + 4, bar.PreviousButtonCanvasPx.Top + 4));
        Assert.Equal(TransportButtonKind.PlayPause, bar.HitTestCanvas(bar.PlayPauseButtonCanvasPx.Left + 4, bar.PlayPauseButtonCanvasPx.Top + 4));
        Assert.Equal(TransportButtonKind.Next, bar.HitTestCanvas(bar.NextButtonCanvasPx.Left + 4, bar.NextButtonCanvasPx.Top + 4));
        Assert.Equal(TransportButtonKind.None, bar.HitTestCanvas(bar.TitleArtistBoundsCanvasPx.Left + 4, bar.TitleArtistBoundsCanvasPx.Top + 4));
    }

    [Fact]
    public void MicroGapPill_Has2Point5DipMagneticGapFullCapsuleAnd62PercentBezelReflectionLine()
    {
        var appearance = new AppearanceSettings(
            Shape: GlassShape.MicroGapPill,
            ScalePercent: 75,
            BezelReflectionLine: true);

        IslandLayoutMetrics collapsed = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, appearance, 280, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);

        // 2.5 DIP * 1.25 = 3.125 -> 3 physical px gap above Y = 1440
        Assert.Equal(1440 - 3, collapsed.IslandScreenPx.Bottom);

        // Full capsule R = H / 2 on all 4 corners, closed perimeter rim
        float expectedCapsuleR = collapsed.IslandCanvasPx.Height * 0.5f;
        Assert.Equal(expectedCapsuleR, collapsed.IslandCanvasPx.TopRadiusPx, precision: 2);
        Assert.Equal(expectedCapsuleR, collapsed.IslandCanvasPx.BottomRadiusPx, precision: 2);
        Assert.False(collapsed.IslandCanvasPx.HasOpenBottomRim);

        // Ambient 1px bezel reflection line width = ~62% of pill width (even-snapped)
        int expectedRefl = IslandGeometryMath.MakeEven((int)Math.Round(collapsed.IslandCanvasPx.Width * 0.62));
        Assert.Equal(expectedRefl, collapsed.IslandCanvasPx.BezelReflectionWidthPx);

        // Expanded MicroGapPill uses 16 DIP (20px @ 125% DPI) corner radius and keeps bottom locked at 1437
        IslandLayoutMetrics expanded = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, appearance, 280, isExpanded: true, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        Assert.Equal(collapsed.IslandScreenPx.Bottom, expanded.IslandScreenPx.Bottom);
        Assert.Equal(16.0f * 1.25f, expanded.IslandCanvasPx.TopRadiusPx, precision: 2);
        Assert.Equal(16.0f * 1.25f, expanded.IslandCanvasPx.BottomRadiusPx, precision: 2);
    }

    [Fact]
    public void WoledTrackDriftAndDualThemeGlassTokens_RespectBoundsAndNeverHijackAlpha()
    {
        Assert.Equal(0, IslandGeometryMath.ComputeTrackDriftPx("track-1", 1, enabled: false));
        Assert.Equal(0, IslandGeometryMath.ComputeTrackDriftPx("track-1", 1, enabled: true, dockMode: IslandDockMode.Floating));

        for (int i = 0; i < 64; i++)
        {
            int shift = IslandGeometryMath.ComputeTrackDriftPx($"netease:{10000 + i}", i, enabled: true, dockMode: IslandDockMode.Bottom);
            Assert.InRange(shift, -6, 6);
            Assert.Equal(0, Math.Abs(shift) % 2);
        }

        // v0.3.0 Dual-theme glass tint preserves stored alpha verbatim (zero +30 alpha darkening hijack!)
        var seeThrough35 = new AppearanceSettings(GlassTintArgb: AppearanceSettings.DefaultGlassTintArgb);
        Assert.Equal(0x59141418u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(seeThrough35, isLight: false));
        Assert.Equal(0x59F6F8FCu, IslandGeometryMath.ResolveEffectiveGlassTintArgb(seeThrough35, isLight: true));

        var solidLight = new AppearanceSettings(GlassTintArgb: 0xFF16161A);
        Assert.Equal(0xFF141418u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(solidLight, isLight: false));
        Assert.Equal(0xFFEDEFF3u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(solidLight, isLight: true));

        var clampedWhite = IslandGeometryMath.ArgbToColor4(0xFFFFFFFFu, clampWoledPeak: true);
        Assert.True(clampedWhite.R <= 245f / 255f + 1e-4f);

        // MaxIslandWidthDip is clamped strictly to 320..720 DIP (<= 900px @ 125% DPI)
        var oversizedApp = new AppearanceSettings(MaxIslandWidthDip: 1400);
        IslandLayoutMetrics clampedLayout = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, oversizedApp, desiredLyricWidthPx: 2000, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        Assert.True(clampedLayout.MaxIslandWidthPx <= 900);
        Assert.True(clampedLayout.IslandScreenPx.Width <= 900);
    }

    [Fact]
    public void TopDock_FlushTopTabAndMicroGapPill_MirrorGeometryAndExpandDownwardCleanly()
    {
        var flushTopApp = new AppearanceSettings(
            Shape: GlassShape.FlushBottomTab,
            DockMode: IslandDockMode.Top,
            ScalePercent: 100);

        IslandLayoutMetrics collapsed = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, flushTopApp, desiredLyricWidthPx: 280, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        IslandLayoutMetrics expanded = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, flushTopApp, desiredLyricWidthPx: 280, isExpanded: true, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);

        // Fixed host canvas at top-center (Y = rcMonitor.top = 0), invariant across expansion
        Assert.Equal(0, collapsed.CanvasScreenPx.Top);
        Assert.Equal(collapsed.CanvasScreenPx, expanded.CanvasScreenPx);
        Assert.Equal(IslandDockMode.Top, collapsed.DockMode);
        Assert.Equal(VerticalGrowthAnchor.Top, collapsed.VerticalAnchor);

        // FlushTopTab: top = 0, R_top = 0, R_bottom = 15 DIP * 1.25 (17 DIP expanded), open top rim, 8 DIP top grounding shade (10.0px)
        Assert.Equal(0, collapsed.IslandScreenPx.Top);
        Assert.Equal(0, expanded.IslandScreenPx.Top);
        Assert.True(expanded.IslandScreenPx.Bottom > collapsed.IslandScreenPx.Bottom);
        Assert.Equal(0f, collapsed.IslandCanvasPx.TopRadiusPx, precision: 3);
        Assert.Equal(15.0f * 1.25f, collapsed.IslandCanvasPx.BottomRadiusPx, precision: 2);
        Assert.Equal(17.0f * 1.25f, expanded.IslandCanvasPx.BottomRadiusPx, precision: 2);
        Assert.True(collapsed.IslandCanvasPx.HasOpenTopRim);
        Assert.False(collapsed.IslandCanvasPx.HasOpenBottomRim);
        Assert.True(collapsed.IslandCanvasPx.GroundingShadeAtTop);
        Assert.Equal(10.0f, collapsed.IslandCanvasPx.GroundingShadeHeightPx, precision: 2);

        // Lyric row stays anchored at top (zero vertical jump!) while transport bar unfolds downward below it
        Assert.Equal(collapsed.LyricViewportCanvasPx.Top, expanded.LyricViewportCanvasPx.Top);
        Assert.True(expanded.TransportBar.RowBoundsCanvasPx.Top >= expanded.LyricViewportCanvasPx.Bottom);
        Assert.Equal(TransportButtonKind.PlayPause, expanded.TransportBar.HitTestCanvas(
            expanded.TransportBar.PlayPauseButtonCanvasPx.Left + 4,
            expanded.TransportBar.PlayPauseButtonCanvasPx.Top + 4));

        // Top MicroGapPill sits 2.5 DIP (3px @ 125% DPI) below rcMonitor.top with top bezel reflection line at Y = 0.5f
        var topPillApp = flushTopApp with { Shape = GlassShape.MicroGapPill, BezelReflectionLine = true };
        IslandLayoutMetrics topPill = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, topPillApp, desiredLyricWidthPx: 280, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        Assert.Equal(3, topPill.IslandScreenPx.Top);
        Assert.Equal(0.5f, topPill.IslandCanvasPx.BezelReflectionY, precision: 3);
        Assert.True(topPill.IslandCanvasPx.BezelReflectionWidthPx > 100);
    }

    [Fact]
    public void FloatingPill_EdgeAwareGrowthAnchors_ZeroWoledDrift_AndZeroPixelJumpRoundTrip()
    {
        // 1. Left-Upper Floating Pill: locks Left & Top, grows rightward & expands downward
        var leftTopApp = new AppearanceSettings(
            Shape: GlassShape.FlushBottomTab, // Floating ALWAYS renders full capsule regardless of Shape!
            DockMode: IslandDockMode.Floating,
            FloatingNormalizedX: 0.08,
            FloatingNormalizedY: 0.15);

        IslandLayoutMetrics leftNarrow = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, leftTopApp, desiredLyricWidthPx: 140, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 6);
        IslandLayoutMetrics leftWide = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, leftTopApp, desiredLyricWidthPx: 560, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 6);
        IslandLayoutMetrics leftExpanded = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, leftTopApp, desiredLyricWidthPx: 300, isExpanded: true, hasSecondLine: false, compactMode: false, driftOffsetPx: 6);

        Assert.Equal(HorizontalGrowthAnchor.Left, leftNarrow.HorizontalAnchor);
        Assert.Equal(VerticalGrowthAnchor.Top, leftNarrow.VerticalAnchor);
        Assert.False(leftNarrow.IsFloatingUnlocked);
        Assert.Equal(0, leftNarrow.DriftOffsetPx);
        Assert.Equal(leftNarrow.IslandCanvasPx.Height * 0.5f, leftNarrow.IslandCanvasPx.TopRadiusPx, precision: 2);
        Assert.Equal(leftNarrow.IslandCanvasPx.Height * 0.5f, leftNarrow.IslandCanvasPx.BottomRadiusPx, precision: 2);
        Assert.False(leftNarrow.IslandCanvasPx.HasOpenBottomRim);
        Assert.False(leftNarrow.IslandCanvasPx.HasOpenTopRim);
        Assert.Equal(0, leftNarrow.IslandCanvasPx.BezelReflectionWidthPx);
        Assert.Equal(leftNarrow.CanvasScreenPx, leftWide.CanvasScreenPx); // Zero SetWindowPos during playback!
        Assert.Equal(leftNarrow.IslandScreenPx.Left, leftWide.IslandScreenPx.Left); // Left edge 100% locked!
        Assert.True(leftWide.IslandScreenPx.Right > leftNarrow.IslandScreenPx.Right); // Grows rightward!
        Assert.Equal(leftNarrow.IslandScreenPx.Top, leftExpanded.IslandScreenPx.Top); // Top locked, expands downward!
        Assert.True(leftExpanded.IslandScreenPx.Bottom > leftNarrow.IslandScreenPx.Bottom);

        // 2. Center Floating Pill ALSO enforces 0 WOLED drift even when driftOffsetPx != 0
        var centerApp = new AppearanceSettings(DockMode: IslandDockMode.Floating, FloatingNormalizedX: 0.50, FloatingNormalizedY: 0.50);
        IslandLayoutMetrics centerNoDrift = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, centerApp, desiredLyricWidthPx: 240, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        IslandLayoutMetrics centerWithDriftInput = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, centerApp, desiredLyricWidthPx: 240, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 6);
        Assert.Equal(0, centerWithDriftInput.DriftOffsetPx);
        Assert.Equal(centerNoDrift.IslandScreenPx, centerWithDriftInput.IslandScreenPx);

        // 3. Right-Lower Floating Pill: locks Right & Bottom, grows leftward & expands upward
        var rightBotApp = new AppearanceSettings(
            DockMode: IslandDockMode.Floating,
            FloatingNormalizedX: 0.94,
            FloatingNormalizedY: 0.88);

        IslandLayoutMetrics rightNarrow = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, rightBotApp, desiredLyricWidthPx: 140, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        IslandLayoutMetrics rightWide = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, rightBotApp, desiredLyricWidthPx: 560, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        IslandLayoutMetrics rightExpanded = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, rightBotApp, desiredLyricWidthPx: 300, isExpanded: true, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);

        Assert.Equal(HorizontalGrowthAnchor.Right, rightNarrow.HorizontalAnchor);
        Assert.Equal(VerticalGrowthAnchor.Bottom, rightNarrow.VerticalAnchor);
        Assert.Equal(rightNarrow.IslandScreenPx.Right, rightWide.IslandScreenPx.Right);
        Assert.True(rightWide.IslandScreenPx.Left < rightNarrow.IslandScreenPx.Left);
        Assert.Equal(rightNarrow.IslandScreenPx.Bottom, rightExpanded.IslandScreenPx.Bottom);
        Assert.True(rightExpanded.IslandScreenPx.Top < rightNarrow.IslandScreenPx.Top);

        // 4. Bijective drag release round-trip across Left, Center, Right & Secondary Monitor (0..1px rounding max)
        (MonitorDescriptor Mon, int Left, int Top)[] dragTargets =
        {
            (Monitor2560At125Dpi, 48, 96),           // Left + Top
            (Monitor2560At125Dpi, 1100, 520),        // Center + Top
            (Monitor2560At125Dpi, 2120, 1260),       // Right + Bottom
            (SecondaryMonitorAt150Dpi, 2620, 1180),  // Secondary Monitor Left + Bottom
            (SecondaryMonitorAt150Dpi, 4680, 120)    // Secondary Monitor Right + Top
        };

        foreach (var (mon, targetLeft, targetTop) in dragTargets)
        {
            IslandLayoutMetrics sample = IslandGeometryMath.ComputeLayout(
                mon,
                new AppearanceSettings(DockMode: IslandDockMode.Floating, ScalePercent: 100),
                desiredLyricWidthPx: 240,
                isExpanded: false,
                hasSecondLine: false,
                compactMode: false,
                driftOffsetPx: 0);

            int w = sample.IslandScreenPx.Width;
            int h = sample.IslandScreenPx.Height;
            var draggedRect = new RectPx(targetLeft, targetTop, targetLeft + w, targetTop + h);

            FloatingAnchorCoordinate saved = IslandGeometryMath.ComputeFloatingAnchorFromPillRect(mon, draggedRect);
            var persistedApp = new AppearanceSettings(
                DockMode: IslandDockMode.Floating,
                ScalePercent: 100,
                FloatingMonitorId: saved.MonitorId,
                FloatingNormalizedX: saved.NormalizedX,
                FloatingNormalizedY: saved.NormalizedY);

            IslandLayoutMetrics reconstructed = IslandGeometryMath.ComputeLayout(
                mon, persistedApp, desiredLyricWidthPx: 240, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 6);

            Assert.True(
                Math.Abs(reconstructed.IslandScreenPx.Left - targetLeft) <= 1,
                $"Left mismatch on {mon.Id}: targetLeft={targetLeft}, gotLeft={reconstructed.IslandScreenPx.Left}");
            Assert.True(
                Math.Abs(reconstructed.IslandScreenPx.Top - targetTop) <= 1,
                $"Top mismatch on {mon.Id}: targetTop={targetTop}, gotTop={reconstructed.IslandScreenPx.Top}");
        }
    }

    [Fact]
    public void DualThemeRimOptics_ConcentricHairlines_AndRec709ColorMatrix_BehaveExactToSpec()
    {
        // 0% blurred clear ice: Dark rimTop = 0.22, Light rimTop = 0.85
        var clearIce = new AppearanceSettings(GlassTintArgb: 0x0016161A, GlassBlurEnabled: true);
        Assert.Equal(0x00141418u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(clearIce, isLight: false));
        Assert.Equal(0x00F6F8FCu, IslandGeometryMath.ResolveEffectiveGlassTintArgb(clearIce, isLight: true));
        Assert.Equal(0.22f, IslandGeometryMath.ComputeHairlineRimAlpha(clearIce, isLight: false), precision: 2);
        Assert.Equal(0.85f, IslandGeometryMath.ComputeHairlineRimAlpha(clearIce, isLight: true), precision: 2);

        // 35% see-through default: Dark rimTop peaks ~0.28, Light rimTop = 0.85
        var defaultSeeThrough = new AppearanceSettings(GlassTintArgb: AppearanceSettings.DefaultGlassTintArgb, GlassBlurEnabled: true);
        Assert.InRange(IslandGeometryMath.ComputeHairlineRimAlpha(defaultSeeThrough, isLight: false), 0.275f, 0.285f);
        Assert.Equal(0.85f, IslandGeometryMath.ComputeHairlineRimAlpha(defaultSeeThrough, isLight: true), precision: 2);

        // 100% solid: Dark rimTop = 0.16, Light rimTop = 0.60
        var solidApp = new AppearanceSettings(GlassTintArgb: 0xFF16161A, GlassBlurEnabled: true);
        Assert.Equal(0.16f, IslandGeometryMath.ComputeHairlineRimAlpha(solidApp, isLight: false), precision: 2);
        Assert.Equal(0.60f, IslandGeometryMath.ComputeHairlineRimAlpha(solidApp, isLight: true), precision: 2);

        // 0% unblurred becomes completely invisible backdrop (rim alpha == 0.0)
        var pureFloatingLyrics = new AppearanceSettings(GlassTintArgb: 0x00000000, GlassBlurEnabled: false);
        Assert.Equal(0.0f, IslandGeometryMath.ComputeHairlineRimAlpha(pureFloatingLyrics, isLight: false), precision: 4);
        Assert.Equal(0.0f, IslandGeometryMath.ComputeHairlineRimAlpha(pureFloatingLyrics, isLight: true), precision: 4);

        // Custom RGB values pass through verbatim in both themes
        var customTint = new AppearanceSettings(GlassTintArgb: 0x80000000, GlassBlurEnabled: false);
        Assert.Equal(0x80000000u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(customTint, isLight: false));
        Assert.Equal(0x80000000u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(customTint, isLight: true));

        // Verify Rec.709 1.32x ColorMatrix keeps neutral grays invariant while boosting chromatic saturation by 1.32x
        Span<float> m = stackalloc float[20];
        CompositionEffectsInterop.BuildRec709SaturationMatrix(1.32f, m);

        (float grayR, float grayG, float grayB) = ApplyMatrix5x4(m, 0.5f, 0.5f, 0.5f);
        Assert.Equal(0.5f, grayR, precision: 5);
        Assert.Equal(0.5f, grayG, precision: 5);
        Assert.Equal(0.5f, grayB, precision: 5);

        (float cyanR, float cyanG, float cyanB) = ApplyMatrix5x4(m, 0.0f, 0.70f, 1.0f);
        Assert.True(cyanB - cyanR > 1.0f - 0.0f); // Chroma separation expanded > 1.0x!
        float expectedCyanLuma = 0.2126f * 0.0f + 0.7152f * 0.70f + 0.0722f * 1.0f;
        Assert.Equal(expectedCyanLuma, 0.2126f * cyanR + 0.7152f * cyanG + 0.0722f * cyanB, precision: 4); // Exact luminance conservation

        // Verify +1.5px inner refraction & -0.5px exterior contact hairlines keep open bezel edges unstroked
        using ID2D1Factory1 d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
        var flushBox = new IslandBoxPx(100f, 180f, 420f, 220f, 18.75f, 0f, true, 10.0f, 0, 219.5f);
        using ID2D1PathGeometry innerRim = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(d2dFactory, in flushBox, insetPx: 1.5f);
        using ID2D1PathGeometry outerContact = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(d2dFactory, in flushBox, insetPx: -0.5f);

        Assert.True(innerRim.StrokeContainsPoint(new Vector2(260f, 181.5f), 1.0f));
        Assert.False(innerRim.StrokeContainsPoint(new Vector2(260f, 220f), 1.0f));
        Assert.True(outerContact.StrokeContainsPoint(new Vector2(260f, 179.5f), 1.0f));
        Assert.False(outerContact.StrokeContainsPoint(new Vector2(260f, 220f), 1.0f));
    }

    private static (float R, float G, float B) ApplyMatrix5x4(ReadOnlySpan<float> m, float r, float g, float b)
    {
        float outR = r * m[0] + g * m[4] + b * m[8] + m[12] + m[16];
        float outG = r * m[1] + g * m[5] + b * m[9] + m[13] + m[17];
        float outB = r * m[2] + g * m[6] + b * m[10] + m[14] + m[18];
        return (outR, outG, outB);
    }
}
