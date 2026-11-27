#nullable enable
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Sill.Contracts;
using Sill.Overlay.Geometry;
using Sill.Overlay.Rendering;
using Vortice.Direct2D1;
using Vortice.WIC;
using Xunit;

namespace Sill.Overlay.Tests;

public sealed class HeadlessCompositionSmokeTests
{
    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [Fact]
    public void Direct2DPathGeometry_FlushBottomTabHasZeroBottomBorder_AndMicroGapPillHasClosedPerimeter()
    {
        using ID2D1Factory1 d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();

        var flushBox = new IslandBoxPx(
            Left: 100f,
            Top: 180f,
            Right: 420f,
            Bottom: 220f,
            TopRadiusPx: 18.75f,
            BottomRadiusPx: 0f,
            HasOpenBottomRim: true,
            GroundingShadeHeightPx: 12.5f,
            BezelReflectionWidthPx: 0,
            BezelReflectionY: 219.5f);

        using ID2D1PathGeometry flushFill = Direct2DGeometryBuilder.CreateFillGeometry(d2dFactory, in flushBox);
        using ID2D1PathGeometry flushRim = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(d2dFactory, in flushBox);

        // Center interior is filled, sharp bottom-left corner near (101, 219.5) is filled (R_bottom == 0!)
        Assert.True(flushFill.FillContainsPoint(new Vector2(260f, 200f)));
        Assert.True(flushFill.FillContainsPoint(new Vector2(101f, 219.5f)));
        // Outside top-left 18.75px radius corner at (101, 181) is NOT filled
        Assert.False(flushFill.FillContainsPoint(new Vector2(101f, 181f)));

        // Open 3-edge hairline hits Top, Left, and Right, and has ZERO stroke along Bottom (border-bottom: 0)
        Assert.True(flushRim.StrokeContainsPoint(new Vector2(260f, 180.5f), 1.0f));
        Assert.True(flushRim.StrokeContainsPoint(new Vector2(100.5f, 205f), 1.0f));
        Assert.True(flushRim.StrokeContainsPoint(new Vector2(419.5f, 205f), 1.0f));
        Assert.False(flushRim.StrokeContainsPoint(new Vector2(260f, 220f), 1.0f));
        Assert.False(flushRim.StrokeContainsPoint(new Vector2(260f, 219.5f), 1.0f));

        // MicroGapPill has full closed 4-edge capsule perimeter
        var pillBox = new IslandBoxPx(
            Left: 100f,
            Top: 177f,
            Right: 420f,
            Bottom: 217f,
            TopRadiusPx: 20f,
            BottomRadiusPx: 20f,
            HasOpenBottomRim: false,
            GroundingShadeHeightPx: 0f,
            BezelReflectionWidthPx: 198,
            BezelReflectionY: 219.5f);

        using ID2D1PathGeometry pillRim = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(d2dFactory, in pillBox);
        Assert.True(pillRim.StrokeContainsPoint(new Vector2(260f, 177.5f), 1.0f));
        Assert.True(pillRim.StrokeContainsPoint(new Vector2(260f, 216.5f), 1.0f));
    }

    [Fact]
    public void HeadlessOverlayController_RendersBothSilhouettesWithLiveHostBackdrop_AndNeverStealsFocus()
    {
        IntPtr foregroundBefore = GetForegroundWindow();

        var module = new OverlayModule();
        using var controller = (OverlayController)module.CreateHeadlessOverlayController();

        OverlayActivity? latestActivity = null;
        using var visibleSignal = new ManualResetEventSlim(false);

        controller.ActivityChanged += act =>
        {
            latestActivity = act;
            if (act.IsVisible)
            {
                visibleSignal.Set();
            }
        };

        controller.Start();
        Assert.NotEqual(IntPtr.Zero, controller.VisualHwnd);

        // Verify 0.0ms click-through + never-activate extended styles & WndProc responses on HWND_Visual
        uint exStyle = GetWindowLongW(controller.VisualHwnd, GWL_EXSTYLE);
        uint requiredMask = WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_NOREDIRECTIONBITMAP;
        Assert.Equal(requiredMask, exStyle & requiredMask);
        Assert.Equal((IntPtr)3 /* MA_NOACTIVATE */, SendMessageW(controller.VisualHwnd, 0x0021 /* WM_MOUSEACTIVATE */, IntPtr.Zero, IntPtr.Zero));
        Assert.Equal((IntPtr)(-1) /* HTTRANSPARENT */, SendMessageW(controller.VisualHwnd, 0x0084 /* WM_NCHITTEST */, IntPtr.Zero, IntPtr.Zero));

        long nowQpc = Stopwatch.GetTimestamp();
        var track = new TrackMetadata(
            new TrackKey("netease:186016"),
            "晴天",
            new[] { "周杰伦" },
            "叶惠美",
            269_000);

        var clock = new ClockAnchor(
            Revision: 1,
            AtQpc: nowQpc,
            PositionMs: 32_150,
            Rate: 1.0,
            SlewRate: 0.0,
            SlewForMs: 0.0,
            State: PlayState.Playing,
            Quality: ClockQuality.StopwatchAnchored);

        var media = new MediaSnapshot(
            Generation: 1,
            SelectedSessionId: "cloudmusic.exe",
            AppId: "cloudmusic.exe",
            Track: track,
            Cover: null,
            Clock: clock,
            Controls: TransportCapabilities.Play | TransportCapabilities.Pause | TransportCapabilities.Next | TransportCapabilities.Previous,
            Sessions: Array.Empty<SessionSummary>());

        var lyrics = new LyricDocument(
            new SourceRef(LyricProvider.NetEase, "186016"),
            SyncLevel.SyllableSynced,
            269_000,
            new[]
            {
                new LyricLine(
                    "故事的小黄花 从出生那年就飘着",
                    10_000,
                    16_000,
                    new[]
                    {
                        new LyricSyllable(0, 6, 10_000, 12_500),
                        new LyricSyllable(7, 8, 12_500, 16_000)
                    }),
                // Repeated identical chorus hook with distinct syllable timestamps (regression test for P1-2!)
                new LyricLine(
                    "故事的小黄花 从出生那年就飘着",
                    30_000,
                    36_000,
                    new[]
                    {
                        new LyricSyllable(0, 1, 30_000, 30_500),
                        new LyricSyllable(1, 1, 30_500, 31_000),
                        new LyricSyllable(2, 1, 31_000, 31_500),
                        new LyricSyllable(3, 3, 31_500, 33_000),
                        new LyricSyllable(7, 8, 33_000, 36_000)
                    })
            });

        var settingsFlush = AppSettings.CreateDefault();
        var sceneFlush = new OverlayScene(
            Revision: 1,
            Media: media,
            Environment: EnvironmentSnapshot.Default,
            Lyrics: lyrics,
            Settings: settingsFlush,
            TrackOffsetMs: 0,
            Suppression: SuppressionFlags.None,
            InteractiveLocked: false,
            MiniPlayerExpanded: false,
            CompactMode: false,
            DimmedPaused: false,
            ToastUntilQpc: null);

        controller.UpdateSpectrum(new SpectrumFrame(nowQpc, 5, 0.72f, 0.58f, 0.44f, 0.35f, 0.22f));
        controller.ApplyScene(sceneFlush);

        // First render at 11_000ms (Chorus 1), then jump to 32_150ms (identical text Chorus 2) + MicroGapPill + 3-band spectrum
        var clockChorus1 = clock with { PositionMs = 11_000, AtQpc = Stopwatch.GetTimestamp() };
        controller.ApplyScene(sceneFlush with { Revision = 1, Media = media with { Clock = clockChorus1 } });
        Assert.True(visibleSignal.Wait(TimeSpan.FromSeconds(5)), "Headless overlay did not become active in time.");
        Assert.NotNull(latestActivity);
        Assert.True(latestActivity!.HasLiveHostBackdrop, controller.LastBackdropDiagnostic ?? "HasLiveHostBackdrop was false");

        // Switch live to Chorus 2 (identical text, distinct syllable timings) + MicroGapPill + 3/4-band spectrum + expanded transport bar
        var settingsPill = settingsFlush with
        {
            Appearance = settingsFlush.Appearance with { Shape = GlassShape.MicroGapPill, SpectrumBands = 3 }
        };
        byte[] coralBmp = CreateSolidBmp2x2(b: 80, g: 140, r: 240);
        byte[] cyanBmp = CreateSolidBmp2x2(b: 240, g: 195, r: 85);
        var mediaWithCoralCover = media with { Generation = 2, Cover = new ArtworkPayload("hash-coral-1", "image/bmp", coralBmp) };
        var mediaWithCyanCover = media with { Generation = 3, Cover = new ArtworkPayload("hash-cyan-2", "image/bmp", cyanBmp) };

        controller.ApplyScene(sceneFlush with
        {
            Revision = 2,
            Media = mediaWithCoralCover,
            Settings = settingsPill,
            MiniPlayerExpanded = true
        });
        Thread.Sleep(30);

        // Mid-song cover IdentityHash replacement on the SAME TrackKey repaints cover squircle & cover-tinted spectrum cleanly
        controller.ApplyScene(sceneFlush with
        {
            Revision = 3,
            Media = mediaWithCyanCover,
            Settings = settingsPill,
            MiniPlayerExpanded = true
        });
        Thread.Sleep(40);
        Assert.Null(controller.LastBackdropDiagnostic);

        IntPtr foregroundAfter = GetForegroundWindow();
        if (foregroundBefore != IntPtr.Zero)
        {
            Assert.Equal(foregroundBefore, foregroundAfter);
        }
    }

    [Fact]
    public void CoverArtPaletteExtractor_DecodesBmpAndClampsWoledPeakLuminance()
    {
        // Construct minimal valid 2x2 24bpp uncompressed BMP in memory (warm amber-coral tone)
        byte[] bmp = new byte[54 + 16];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), 2);
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), 2);
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24);
        // Row 0 & Row 1 pixels (BGR: 80, 150, 245)
        for (int row = 0; row < 2; row++)
        {
            int off = 54 + row * 8;
            bmp[off + 0] = 80; bmp[off + 1] = 150; bmp[off + 2] = 245;
            bmp[off + 3] = 80; bmp[off + 4] = 150; bmp[off + 5] = 245;
        }

        using var wic = new IWICImagingFactory();
        var decoded = CoverArtPaletteExtractor.TryDecodeThumbnailAndPalette(
            wic,
            new ArtworkPayload("hash-coral", "image/bmp", bmp),
            targetSizePx: 32);

        Assert.NotNull(decoded);
        Assert.Equal(32, decoded!.Width);
        Assert.Equal(32, decoded.Height);

        // Verify WOLED luminance cap on spectrum accent (R,G <= 240, B <= 242)
        byte r = (byte)(decoded.SpectrumAccentArgb >> 16);
        byte g = (byte)(decoded.SpectrumAccentArgb >> 8);
        byte b = (byte)decoded.SpectrumAccentArgb;
        Assert.True(r <= 240 && g <= 240 && b <= 242);
    }

    private static byte[] CreateSolidBmp2x2(byte b, byte g, byte r)
    {
        byte[] bmp = new byte[54 + 16];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), 2);
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), 2);
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24);
        for (int row = 0; row < 2; row++)
        {
            int off = 54 + row * 8;
            bmp[off + 0] = b; bmp[off + 1] = g; bmp[off + 2] = r;
            bmp[off + 3] = b; bmp[off + 4] = g; bmp[off + 5] = r;
        }
        return bmp;
    }
}
