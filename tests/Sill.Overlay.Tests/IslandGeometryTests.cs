#nullable enable
using System;
using Sill.Contracts;
using Sill.Overlay.Geometry;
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

        // R_top = 15 DIP * 1.25 = 18.75px, R_bottom = 0, open 3-edge rim, 10 DIP grounding shade, no bezel line
        Assert.Equal(18.75f, layout.IslandCanvasPx.TopRadiusPx, precision: 2);
        Assert.Equal(0f, layout.IslandCanvasPx.BottomRadiusPx, precision: 3);
        Assert.True(layout.IslandCanvasPx.HasOpenBottomRim);
        Assert.False(layout.IslandCanvasPx.HasOpenTopRim);
        Assert.Equal(12.5f, layout.IslandCanvasPx.GroundingShadeHeightPx, precision: 2);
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
    public void WoledTrackDriftAndOpticalTokens_RespectBoundsAndLuminanceRules()
    {
        Assert.Equal(0, IslandGeometryMath.ComputeTrackDriftPx("track-1", 1, enabled: false));

        for (int i = 0; i < 64; i++)
        {
            int shift = IslandGeometryMath.ComputeTrackDriftPx($"netease:{10000 + i}", i, enabled: true);
            Assert.InRange(shift, -6, 6);
            Assert.Equal(0, Math.Abs(shift) % 2);
        }

        var app = new AppearanceSettings();
        Assert.Equal(0x8A16161Au, IslandGeometryMath.ResolveEffectiveGlassTintArgb(app, backdropLuminance: 0.25));
        Assert.Equal(0xA818181Cu, IslandGeometryMath.ResolveEffectiveGlassTintArgb(app, backdropLuminance: 0.85));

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

        // FlushTopTab: top = 0, R_top = 0, R_bottom = 15 DIP * 1.25 (17 DIP expanded), open top rim, top grounding shade
        Assert.Equal(0, collapsed.IslandScreenPx.Top);
        Assert.Equal(0, expanded.IslandScreenPx.Top);
        Assert.True(expanded.IslandScreenPx.Bottom > collapsed.IslandScreenPx.Bottom);
        Assert.Equal(0f, collapsed.IslandCanvasPx.TopRadiusPx, precision: 3);
        Assert.Equal(15.0f * 1.25f, collapsed.IslandCanvasPx.BottomRadiusPx, precision: 2);
        Assert.Equal(17.0f * 1.25f, expanded.IslandCanvasPx.BottomRadiusPx, precision: 2);
        Assert.True(collapsed.IslandCanvasPx.HasOpenTopRim);
        Assert.False(collapsed.IslandCanvasPx.HasOpenBottomRim);
        Assert.True(collapsed.IslandCanvasPx.GroundingShadeAtTop);
        Assert.Equal(12.5f, collapsed.IslandCanvasPx.GroundingShadeHeightPx, precision: 2);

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
    public void FloatingPill_EdgeAwareGrowthAnchors_GrowInwardAndRoundTripDragWithZeroPixelJump()
    {
        // 1. Left-Upper Floating Pill: locks Left & Top, grows rightward & expands downward
        var leftTopApp = new AppearanceSettings(
            Shape: GlassShape.FlushBottomTab, // Floating ALWAYS renders full capsule regardless of Shape!
            DockMode: IslandDockMode.Floating,
            FloatingNormalizedX: 0.08,
            FloatingNormalizedY: 0.15,
            FloatingLocked: false);

        IslandLayoutMetrics leftNarrow = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, leftTopApp, desiredLyricWidthPx: 140, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 4);
        IslandLayoutMetrics leftWide = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, leftTopApp, desiredLyricWidthPx: 560, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 4);
        IslandLayoutMetrics leftExpanded = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, leftTopApp, desiredLyricWidthPx: 300, isExpanded: true, hasSecondLine: false, compactMode: false, driftOffsetPx: 4);

        Assert.Equal(HorizontalGrowthAnchor.Left, leftNarrow.HorizontalAnchor);
        Assert.Equal(VerticalGrowthAnchor.Top, leftNarrow.VerticalAnchor);
        Assert.True(leftNarrow.IsFloatingUnlocked);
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

        // 2. Right-Lower Floating Pill: locks Right & Bottom, grows leftward & expands upward
        var rightBotApp = new AppearanceSettings(
            DockMode: IslandDockMode.Floating,
            FloatingNormalizedX: 0.94,
            FloatingNormalizedY: 0.88,
            FloatingLocked: true);

        IslandLayoutMetrics rightNarrow = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, rightBotApp, desiredLyricWidthPx: 140, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        IslandLayoutMetrics rightWide = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, rightBotApp, desiredLyricWidthPx: 560, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);
        IslandLayoutMetrics rightExpanded = IslandGeometryMath.ComputeLayout(
            Monitor2560At125Dpi, rightBotApp, desiredLyricWidthPx: 300, isExpanded: true, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);

        Assert.Equal(HorizontalGrowthAnchor.Right, rightNarrow.HorizontalAnchor);
        Assert.Equal(VerticalGrowthAnchor.Bottom, rightNarrow.VerticalAnchor);
        Assert.False(rightNarrow.IsFloatingUnlocked);
        Assert.Equal(rightNarrow.IslandScreenPx.Right, rightWide.IslandScreenPx.Right); // Right edge 100% locked!
        Assert.True(rightWide.IslandScreenPx.Left < rightNarrow.IslandScreenPx.Left); // Grows leftward!
        Assert.Equal(rightNarrow.IslandScreenPx.Bottom, rightExpanded.IslandScreenPx.Bottom); // Bottom locked, expands upward!
        Assert.True(rightExpanded.IslandScreenPx.Top < rightNarrow.IslandScreenPx.Top);

        // 3. Bijective drag release round-trip across Left, Center, Right & Secondary Monitor (0..1px rounding max)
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
                new AppearanceSettings(DockMode: IslandDockMode.Floating, ScalePercent: 100, FloatingLocked: false),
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
                FloatingNormalizedY: saved.NormalizedY,
                FloatingLocked: false);

            IslandLayoutMetrics reconstructed = IslandGeometryMath.ComputeLayout(
                mon, persistedApp, desiredLyricWidthPx: 240, isExpanded: false, hasSecondLine: false, compactMode: false, driftOffsetPx: 0);

            Assert.True(
                Math.Abs(reconstructed.IslandScreenPx.Left - targetLeft) <= 1,
                $"Left mismatch on {mon.Id}: targetLeft={targetLeft}, gotLeft={reconstructed.IslandScreenPx.Left}, w={w}, savedNx={saved.NormalizedX}, hAnchor={saved.HorizontalAnchor}");
            Assert.True(
                Math.Abs(reconstructed.IslandScreenPx.Top - targetTop) <= 1,
                $"Top mismatch on {mon.Id}: targetTop={targetTop}, gotTop={reconstructed.IslandScreenPx.Top}, h={h}, savedNy={saved.NormalizedY}, vAnchor={saved.VerticalAnchor}, canvas={reconstructed.CanvasScreenPx}");
        }
    }

    [Fact]
    public void LiquidGlassOpacityAndClarity_PreservesZeroAlpha_AppliesConditionalBrightBoost_AndScalesRimSubtlety()
    {
        // 0% crystal-clear glass preserves alpha == 0 instead of falling back to 54%
        var clearIce = new AppearanceSettings(GlassTintArgb: 0x0016161A, GlassBlurEnabled: true);
        Assert.Equal(0x0016161Au, IslandGeometryMath.ResolveEffectiveGlassTintArgb(clearIce, backdropLuminance: 0.20));
        Assert.InRange(IslandGeometryMath.ComputeHairlineRimAlpha(clearIce), 0.08f, 0.15f);

        // 0% with GlassBlurEnabled = false becomes completely invisible backdrop (rim alpha == 0.0)
        var pureFloatingLyrics = new AppearanceSettings(GlassTintArgb: 0x00000000, GlassBlurEnabled: false);
        Assert.Equal(0u, pureFloatingLyrics.GlassTintArgb >> 24);
        Assert.Equal(0.0f, IslandGeometryMath.ComputeHairlineRimAlpha(pureFloatingLyrics), precision: 4);

        // Unlocked floating pill ALWAYS retains luminous rim cue even on 0% unblurred glass!
        Assert.Equal(0.28f, IslandGeometryMath.ComputeHairlineRimAlpha(pureFloatingLyrics, isFloatingUnlocked: true), precision: 3);

        // 100% classic solid black (alpha == 255 >= 220) skips AdaptiveBrightBackdropTint boost and keeps restrained rim
        var solidBlack = new AppearanceSettings(GlassTintArgb: 0xFF101014, GlassBlurEnabled: true, AdaptiveBrightBackdropTint: true);
        Assert.Equal(0xFF101014u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(solidBlack, backdropLuminance: 0.95));
        Assert.InRange(IslandGeometryMath.ComputeHairlineRimAlpha(solidBlack), 0.08f, 0.15f);

        // Explicit pure #000000 black RGB with non-zero alpha (e.g. 0xFF000000 or 0x80000000) is preserved verbatim!
        var pureZeroRgbOpaque = new AppearanceSettings(GlassTintArgb: 0xFF000000, GlassBlurEnabled: true, AdaptiveBrightBackdropTint: false);
        Assert.Equal(0xFF000000u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(pureZeroRgbOpaque, backdropLuminance: 0.50));
        var pureZeroRgbHalf = new AppearanceSettings(GlassTintArgb: 0x80000000, GlassBlurEnabled: false, AdaptiveBrightBackdropTint: false);
        Assert.Equal(0x80000000u, IslandGeometryMath.ResolveEffectiveGlassTintArgb(pureZeroRgbHalf, backdropLuminance: 0.50));

        // AdaptiveBrightBackdropTint is also skipped when GlassBlurEnabled == false
        var unblurredSmoky = new AppearanceSettings(GlassTintArgb: 0x8A16161A, GlassBlurEnabled: false, AdaptiveBrightBackdropTint: true);
        Assert.Equal(0x8A16161Au, IslandGeometryMath.ResolveEffectiveGlassTintArgb(unblurredSmoky, backdropLuminance: 0.95));
    }
}
