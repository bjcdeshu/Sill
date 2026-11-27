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
}
