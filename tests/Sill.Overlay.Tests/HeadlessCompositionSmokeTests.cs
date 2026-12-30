#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Sill.Contracts;
using Sill.Overlay.Geometry;
using Sill.Overlay.Interaction;
using Sill.Overlay.Platform;
using Sill.Overlay.Rendering;
using Vortice.Direct2D1;
using Vortice.WIC;
using Windows.UI.Composition;
using Xunit;

namespace Sill.Overlay.Tests;

public sealed class HeadlessCompositionSmokeTests
{
    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        out IntPtr dispatcherQueueController);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [Fact]
    public void Direct2DPathGeometry_FlushBottomAndTopTabsHaveZeroBezelBorders_AndPillHasClosedPerimeter()
    {
        using ID2D1Factory1 d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();

        // 1. FlushBottomTab (Bottom dock): R_top = 18.75, R_bottom = 0, border-bottom == 0
        var flushBottomBox = new IslandBoxPx(
            Left: 100f,
            Top: 180f,
            Right: 420f,
            Bottom: 220f,
            TopRadiusPx: 18.75f,
            BottomRadiusPx: 0f,
            HasOpenBottomRim: true,
            GroundingShadeHeightPx: 10.0f,
            BezelReflectionWidthPx: 0,
            BezelReflectionY: 219.5f);

        using ID2D1PathGeometry flushFill = Direct2DGeometryBuilder.CreateFillGeometry(d2dFactory, in flushBottomBox);
        using ID2D1PathGeometry flushRim = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(d2dFactory, in flushBottomBox);

        Assert.True(flushFill.FillContainsPoint(new Vector2(260f, 200f)));
        Assert.True(flushFill.FillContainsPoint(new Vector2(101f, 219.5f)));
        Assert.False(flushFill.FillContainsPoint(new Vector2(101f, 181f)));

        Assert.True(flushRim.StrokeContainsPoint(new Vector2(260f, 180.5f), 1.0f));
        Assert.True(flushRim.StrokeContainsPoint(new Vector2(100.5f, 205f), 1.0f));
        Assert.True(flushRim.StrokeContainsPoint(new Vector2(419.5f, 205f), 1.0f));
        Assert.False(flushRim.StrokeContainsPoint(new Vector2(260f, 220f), 1.0f));
        Assert.False(flushRim.StrokeContainsPoint(new Vector2(260f, 219.5f), 1.0f));

        // 2. FlushTopTab (Top dock): R_top = 0, R_bottom = 18.75, border-top == 0
        var flushTopBox = new IslandBoxPx(
            Left: 100f,
            Top: 0f,
            Right: 420f,
            Bottom: 40f,
            TopRadiusPx: 0f,
            BottomRadiusPx: 18.75f,
            HasOpenBottomRim: false,
            GroundingShadeHeightPx: 10.0f,
            BezelReflectionWidthPx: 0,
            BezelReflectionY: 0.5f,
            HasOpenTopRim: true,
            GroundingShadeAtTop: true);

        using ID2D1PathGeometry topFill = Direct2DGeometryBuilder.CreateFillGeometry(d2dFactory, in flushTopBox);
        using ID2D1PathGeometry topRim = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(d2dFactory, in flushTopBox);

        Assert.True(topFill.FillContainsPoint(new Vector2(260f, 20f)));
        Assert.True(topFill.FillContainsPoint(new Vector2(101f, 0.5f)));
        Assert.False(topFill.FillContainsPoint(new Vector2(101f, 39f)));

        Assert.True(topRim.StrokeContainsPoint(new Vector2(260f, 39.5f), 1.0f));
        Assert.True(topRim.StrokeContainsPoint(new Vector2(100.5f, 15f), 1.0f));
        Assert.True(topRim.StrokeContainsPoint(new Vector2(419.5f, 15f), 1.0f));
        Assert.False(topRim.StrokeContainsPoint(new Vector2(260f, 0f), 1.0f));
        Assert.False(topRim.StrokeContainsPoint(new Vector2(260f, 0.5f), 1.0f));

        // 3. MicroGapPill / Floating Pill has full closed 4-edge capsule perimeter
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
    public void SingleBlurLiquidGlassBrush_UsesRec709ColorMatrixChromaBoost_SupportsDynamicTintUpdate_AndHandlesFallbacks()
    {
        Exception? staFault = null;
        var sta = new Thread(() =>
        {
            IntPtr dq = IntPtr.Zero;
            try
            {
                var opts = new DispatcherQueueOptions
                {
                    dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                    threadType = 2,
                    apartmentType = 2
                };
                Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(opts, out dq));
                using var compositor = new Compositor();

                // 1. Live See-Through Dark Glass (35% alpha 0x59141418): single-blur HostBackdrop + ColorMatrix 1.32x + dynamic Tint.Color
                using var darkGlass = CompositionEffectsInterop.CreateLiquidGlassBrush(
                    compositor,
                    tintArgb: 0x59141418u,
                    transparencyAllowed: true,
                    glassBlurEnabled: true,
                    saturation: 1.32f);
                Assert.True(darkGlass.HasLiveHostBackdrop, darkGlass.DiagnosticError ?? "Expected HasLiveHostBackdrop");
                Assert.True(darkGlass.HasChromaBoostStage, darkGlass.DiagnosticError ?? "Expected ColorMatrix chroma boost stage");
                Assert.Null(darkGlass.DiagnosticError);
                Assert.True(darkGlass.SupportsDynamicTintUpdate);
                Assert.True(darkGlass.TryUpdateTint(0x80F6F8FCu, transparencyAllowed: true, glassBlurEnabled: true, saturation: 1.32f));
                Assert.False(darkGlass.TryUpdateTint(0xFFEDEFF3u, transparencyAllowed: true, glassBlurEnabled: true, saturation: 1.32f)); // >= 250 switches to solid ColorBrush

                // 2. Solid >= 98% mode: zero-blur ColorBrush
                using var solidLight = CompositionEffectsInterop.CreateLiquidGlassBrush(
                    compositor,
                    tintArgb: 0xFFEDEFF3u,
                    transparencyAllowed: true,
                    glassBlurEnabled: true);
                Assert.False(solidLight.HasLiveHostBackdrop);
                Assert.False(solidLight.HasChromaBoostStage);

                // 3. Unblurred mode (!glassBlurEnabled): zero-blur ColorBrush
                using var unblurred = CompositionEffectsInterop.CreateLiquidGlassBrush(
                    compositor,
                    tintArgb: 0x40141418u,
                    transparencyAllowed: true,
                    glassBlurEnabled: false);
                Assert.False(unblurred.HasLiveHostBackdrop);

                // 4. OS Transparency disabled (!transparencyAllowed): opaque-ish fallback ColorBrush
                using var noTransparency = CompositionEffectsInterop.CreateLiquidGlassBrush(
                    compositor,
                    tintArgb: 0x59141418u,
                    transparencyAllowed: false,
                    glassBlurEnabled: true);
                Assert.False(noTransparency.HasLiveHostBackdrop);
            }
            catch (Exception ex)
            {
                staFault = ex;
            }
            finally
            {
                if (dq != IntPtr.Zero) Marshal.Release(dq);
            }
        });
        sta.IsBackground = true;
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(staFault);
    }

    [Fact]
    public void HeadlessOverlayController_RendersSeeThroughDualTheme_UnifiedFloatingSkipDrag_WheelForward_AndCoverSync()
    {
        IntPtr foregroundBefore = GetForegroundWindow();

        var module = new OverlayModule();
        using var controller = (OverlayController)module.CreateHeadlessOverlayController();

        OverlayActivity? latestActivity = null;
        var emittedCommands = new ConcurrentQueue<AppCommand>();
        using var visibleSignal = new ManualResetEventSlim(false);

        controller.ActivityChanged += act =>
        {
            latestActivity = act;
            if (act.IsVisible)
            {
                visibleSignal.Set();
            }
        };
        controller.CommandRequested += cmd => emittedCommands.Enqueue(cmd);

        controller.Start();
        Assert.NotEqual(IntPtr.Zero, controller.VisualHwnd);
        Assert.NotEqual(IntPtr.Zero, controller.InputHwnd);

        // Verify 0.0ms click-through + never-activate extended styles WITHOUT legacy SetLayeredWindowAttributes!
        uint exStyleVis = GetWindowLongW(controller.VisualHwnd, GWL_EXSTYLE);
        uint requiredVisMask = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOREDIRECTIONBITMAP;
        Assert.Equal(requiredVisMask, exStyleVis & requiredVisMask);
        Assert.False(GetLayeredWindowAttributes(controller.VisualHwnd, out _, out _, out _)); // Proves SetLayeredWindowAttributes was NEVER called!
        Assert.Equal((IntPtr)3 /* MA_NOACTIVATE */, SendMessageW(controller.VisualHwnd, 0x0021 /* WM_MOUSEACTIVATE */, IntPtr.Zero, IntPtr.Zero));
        Assert.Equal((IntPtr)(-1) /* HTTRANSPARENT */, SendMessageW(controller.VisualHwnd, 0x0084 /* WM_NCHITTEST */, IntPtr.Zero, IntPtr.Zero));

        uint exStyleInp = GetWindowLongW(controller.InputHwnd, GWL_EXSTYLE);
        uint requiredInpMask = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
        Assert.Equal(requiredInpMask, exStyleInp & requiredInpMask);
        Assert.Equal((IntPtr)3 /* MA_NOACTIVATE */, SendMessageW(controller.InputHwnd, 0x0021 /* WM_MOUSEACTIVATE */, IntPtr.Zero, IntPtr.Zero));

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
            PositionMs: 11_000,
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
                    },
                    Translation: "The little yellow flowers of the story"),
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
                    },
                    Translation: "Drifting ever since the year we were born")
            });

        var monPrimary = new MonitorDescriptor("PRIMARY", "Primary", new RectPx(0, 0, 2560, 1440), new RectPx(0, 0, 2560, 1440), 120, true);
        var monRight = new MonitorDescriptor("MON_RIGHT", "Right 4K", new RectPx(2560, 0, 5120, 1440), new RectPx(2560, 0, 5120, 1440), 144, false);
        var darkEnv = new EnvironmentSnapshot(1, new[] { monPrimary, monRight }, monPrimary, null, false, true, false, true, AppsUseLightTheme: false, SystemUsesLightTheme: false);
        var lightEnv = darkEnv with { Revision = 2, AppsUseLightTheme = true, SystemUsesLightTheme = true };

        var settingsDefault = AppSettings.CreateDefault();
        var baseScene = new OverlayScene(
            Revision: 1,
            Media: media,
            Environment: darkEnv,
            Lyrics: lyrics,
            Settings: settingsDefault with
            {
                Appearance = settingsDefault.Appearance with
                {
                    GlassTintArgb = AppearanceSettings.DefaultGlassTintArgb,
                    TwoLines = true,
                    Secondary = SecondLineMode.Translation,
                    HideTranslation = false
                }
            },
            TrackOffsetMs: 0,
            Suppression: SuppressionFlags.None,
            InteractiveLocked: false,
            MiniPlayerExpanded: false,
            CompactMode: false,
            DimmedPaused: false,
            ToastUntilQpc: null);

        controller.UpdateSpectrum(new SpectrumFrame(nowQpc, 5, 0.72f, 0.58f, 0.44f, 0.35f, 0.22f));
        controller.ApplyScene(baseScene);
        Assert.True(visibleSignal.Wait(TimeSpan.FromSeconds(5)), "Headless overlay did not become active in time.");
        Assert.NotNull(latestActivity);
        Assert.True(latestActivity!.HasLiveHostBackdrop, controller.LastBackdropDiagnostic ?? "HasLiveHostBackdrop was false");
        Assert.Null(controller.LastBackdropDiagnostic);
        Assert.InRange(controller.CurrentLineSurfacePaddingPx, 8, 22);

        // 1. Instant Mid-Song Cover Art & Dual-Theme Spectrum Repaint (Dark vibrant vs Light luma <= 110!)
        byte[] coralBmp = CreateSolidBmp2x2(b: 40, g: 90, r: 245);
        byte[] cyanBmp = CreateSolidBmp2x2(b: 245, g: 210, r: 45);
        var mediaCoral = media with { Generation = 2, Cover = new ArtworkPayload("hash-coral-1", "image/bmp", coralBmp) };
        var mediaCyan = media with { Generation = 3, Cover = new ArtworkPayload("hash-cyan-2", "image/bmp", cyanBmp) };

        controller.ApplyScene(baseScene with { Revision = 2, Media = mediaCoral, Environment = darkEnv });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 2 && controller.LastRenderedCoverHash == "hash-coral-1", timeoutMs: 1500);
        Assert.Equal("hash-coral-1", controller.LastRenderedCoverHash);
        uint coralDarkSpectrumArgb = controller.ActiveSpectrumColorArgb;
        Assert.NotEqual(0u, coralDarkSpectrumArgb);

        controller.ApplyScene(baseScene with { Revision = 3, Media = mediaCyan, Environment = darkEnv });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 3 && controller.LastRenderedCoverHash == "hash-cyan-2", timeoutMs: 1500);
        Assert.Equal("hash-cyan-2", controller.LastRenderedCoverHash);
        uint cyanDarkSpectrumArgb = controller.ActiveSpectrumColorArgb;
        Assert.NotEqual(coralDarkSpectrumArgb, cyanDarkSpectrumArgb);

        // Live OS theme flip to Light Mode (ThemeMode.System + AppsUseLightTheme == true) -> Light glass + spectrum luma <= 110!
        controller.ApplyScene(baseScene with
        {
            Revision = 4,
            Media = mediaCyan,
            Environment = lightEnv,
            MiniPlayerExpanded = true
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 4, timeoutMs: 1500);
        Assert.Null(controller.LastBackdropDiagnostic);
        uint cyanLightSpectrumArgb = controller.ActiveSpectrumColorArgb;
        Assert.NotEqual(cyanDarkSpectrumArgb, cyanLightSpectrumArgb);
        double lightSpecLuma = ComputeLuma(cyanLightSpectrumArgb);
        Assert.True(lightSpecLuma <= 110.5, $"Expected Light glass spectrum luma <= 110, got {lightSpecLuma}");

        // 2. Top Dock Mode in Light & Dark themes (FlushTopTab + MicroGapPill)
        controller.ApplyScene(baseScene with
        {
            Revision = 5,
            Media = mediaCyan,
            Environment = lightEnv,
            Settings = baseScene.Settings with
            {
                Appearance = baseScene.Settings.Appearance with { DockMode = IslandDockMode.Top, Shape = GlassShape.MicroGapPill, Theme = ThemeMode.Light }
            },
            MiniPlayerExpanded = true
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 5, timeoutMs: 1500);
        Assert.Null(controller.LastBackdropDiagnostic);

        // 3. Unified Floating Pill Mode:
        //    - Passive Floating is ALWAYS 0.0ms click-through (IsInputCaptureActive == false)!
        //    - Summoned Floating (MiniPlayerExpanded = true) enables input capture + 240Hz multi-monitor drag!
        var floatingSettings = baseScene.Settings with
        {
            Appearance = baseScene.Settings.Appearance with
            {
                DockMode = IslandDockMode.Floating,
                FloatingNormalizedX = 0.5,
                FloatingNormalizedY = 0.85
            }
        };
        controller.ApplyScene(baseScene with
        {
            Revision = 6,
            Media = mediaCyan,
            Settings = floatingSettings,
            MiniPlayerExpanded = false
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 6 && !controller.IsInputCaptureActive, timeoutMs: 1500);
        Assert.False(controller.IsInputCaptureActive); // Passive Floating is 0.0ms click-through!

        // Summon MiniPlayerExpanded -> input capture activates once expanded height settles
        controller.ApplyScene(baseScene with
        {
            Revision = 7,
            Media = mediaCyan,
            Settings = floatingSettings,
            MiniPlayerExpanded = true
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 7 && controller.IsInputCaptureActive, timeoutMs: 1500);
        Assert.True(controller.IsInputCaptureActive);

        RectPx startBounds = controller.CurrentIslandScreenBounds;
        int startCenterX = (startBounds.Left + startBounds.Right) / 2;
        int startCenterY = (startBounds.Top + startBounds.Bottom) / 2;

        // Drag across onto secondary monitor MON_RIGHT near its right edge (X = 4850, Y = 220)
        controller.SimulateFloatingDrag(startCenterX, startCenterY, endScreenX: 4850, endScreenY: 220);

        Assert.True(emittedCommands.TryDequeue(out AppCommand? moveCmd));
        Assert.Equal(AppCommandKind.UpdateFloatingPosition, moveCmd!.Kind);
        Assert.Equal("MON_RIGHT", moveCmd.MonitorId);
        Assert.True(moveCmd.NormalizedX > IslandGeometryMath.RightEdgeAnchorThreshold,
            $"Expected right-edge anchor NormalizedX > {IslandGeometryMath.RightEdgeAnchorThreshold}, got {moveCmd.NormalizedX}");
        Assert.InRange(moveCmd.NormalizedY!.Value, 0.0, IslandGeometryMath.BottomEdgeAnchorThreshold);

        // WM_MOUSEWHEEL on HWND_Input immediately collapses capture without eating Ctrl+Scroll!
        var persistedMovedFloatingSettings = floatingSettings with
        {
            Appearance = floatingSettings.Appearance with
            {
                FloatingMonitorId = moveCmd.MonitorId,
                FloatingNormalizedX = moveCmd.NormalizedX,
                FloatingNormalizedY = moveCmd.NormalizedY
            }
        };
        controller.ApplyScene(baseScene with
        {
            Revision = 8,
            Media = mediaCyan,
            Settings = persistedMovedFloatingSettings,
            MiniPlayerExpanded = false,
            InteractiveLocked = false
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 8, timeoutMs: 1500);
        SendMessageW(controller.InputHwnd, 0x020A /* WM_MOUSEWHEEL */, (IntPtr)(120 << 16), IntPtr.Zero);
        Assert.False(controller.IsInputCaptureActive);

        // 4. Opacity & Clarity Presets: 100% Solid Light (0xFF16161A -> 0xFFEDEFF3) & 0% Invisible Backdrop (!GlassBlurEnabled)
        controller.ApplyScene(baseScene with
        {
            Revision = 9,
            Media = mediaCyan,
            Environment = lightEnv,
            Settings = floatingSettings with
            {
                Appearance = floatingSettings.Appearance with { GlassTintArgb = 0xFF16161A, GlassBlurEnabled = true, Theme = ThemeMode.Light }
            }
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 9, timeoutMs: 1500);

        controller.ApplyScene(baseScene with
        {
            Revision = 10,
            Media = mediaCyan,
            Settings = floatingSettings with
            {
                Appearance = floatingSettings.Appearance with { GlassTintArgb = 0x0016161A, GlassBlurEnabled = false }
            }
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 10, timeoutMs: 1500);
        Assert.Null(controller.LastBackdropDiagnostic);

        // 5. Drag Regressions:
        //    (a) Mid-drag suppression clears uncommitted override without stranding pill;
        //    (b) Mid-drag lyric-line transition from wide chorus to short 2-char line freezes pill width until release!
        while (emittedCommands.TryDequeue(out _)) { }

        var wideAndShortLyrics = new LyricDocument(
            new SourceRef(LyricProvider.NetEase, "186016"),
            SyncLevel.LineSynced,
            269_000,
            new[]
            {
                new LyricLine("故事的小黄花 从出生那年就飘着 童年的荡秋千 随记忆一直晃到现在", 10_000, 20_000, Array.Empty<LyricSyllable>()),
                new LyricLine("晴天", 25_000, 35_000, Array.Empty<LyricSyllable>())
            });

        controller.ApplyScene(baseScene with
        {
            Revision = 11,
            Media = mediaCyan with { Clock = clock with { PositionMs = 12_000, AtQpc = Stopwatch.GetTimestamp() } },
            Lyrics = wideAndShortLyrics,
            Settings = floatingSettings
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 11, timeoutMs: 1500);
        Thread.Sleep(120);

        RectPx initialSavedBounds = controller.CurrentIslandScreenBounds;
        int initCx = (initialSavedBounds.Left + initialSavedBounds.Right) / 2;
        int initCy = (initialSavedBounds.Top + initialSavedBounds.Bottom) / 2;

        controller.BeginFloatingDragStep(initCx, initCy);
        controller.MoveFloatingDragStep(220, 180);
        RectPx midDragBounds = controller.CurrentIslandScreenBounds;
        Assert.True(midDragBounds.Top < 350, $"Expected live mid-drag Top < 350, got {midDragBounds.Top}");

        controller.ApplyScene(baseScene with
        {
            Revision = 12,
            Media = mediaCyan,
            Lyrics = wideAndShortLyrics,
            Settings = floatingSettings,
            Suppression = SuppressionFlags.ManualHidden
        });
        Thread.Sleep(40);
        Assert.False(emittedCommands.TryDequeue(out _));

        controller.ApplyScene(baseScene with
        {
            Revision = 13,
            Media = mediaCyan with { Clock = clock with { PositionMs = 12_000, AtQpc = Stopwatch.GetTimestamp() } },
            Lyrics = wideAndShortLyrics,
            Settings = floatingSettings,
            Suppression = SuppressionFlags.None
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 13, timeoutMs: 1500);
        RectPx restoredAfterCancelBounds = controller.CurrentIslandScreenBounds;
        Assert.InRange(Math.Abs(restoredAfterCancelBounds.Top - initialSavedBounds.Top), 0, 2);
        Assert.InRange(Math.Abs(restoredAfterCancelBounds.Left - initialSavedBounds.Left), 0, 2);

        int wideCx = (restoredAfterCancelBounds.Left + restoredAfterCancelBounds.Right) / 2;
        int wideCy = (restoredAfterCancelBounds.Top + restoredAfterCancelBounds.Bottom) / 2;
        controller.BeginFloatingDragStep(wideCx, wideCy);
        controller.MoveFloatingDragStep(420, 320);
        int frozenDragWidthPx = controller.CurrentIslandScreenBounds.Width;
        Assert.True(frozenDragWidthPx > 450, $"Expected wide chorus pill width > 450px, got {frozenDragWidthPx}");

        controller.ApplyScene(baseScene with
        {
            Revision = 14,
            Media = mediaCyan with { Clock = clock with { PositionMs = 28_000, AtQpc = Stopwatch.GetTimestamp() } },
            Lyrics = wideAndShortLyrics,
            Settings = floatingSettings
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 14, timeoutMs: 1500);
        Assert.Equal(frozenDragWidthPx, controller.CurrentIslandScreenBounds.Width);

        controller.EndFloatingDragStep();
        Assert.True(emittedCommands.TryDequeue(out AppCommand? finalDragCmd));
        Assert.Equal(AppCommandKind.UpdateFloatingPosition, finalDragCmd!.Kind);

        // (c) Mixed-DPI expanded drag (PRIMARY 120 DPI -> MON_RIGHT 144 DPI = 1.20x scale):
        //     _latchedExpandedDesiredWidthPx scales proportionally across monitors so expanded pill width matches dragged DPI!
        var expandedWideOnPrimary = floatingSettings with
        {
            Appearance = floatingSettings.Appearance with
            {
                FloatingMonitorId = "PRIMARY",
                FloatingNormalizedX = 0.5,
                FloatingNormalizedY = 0.85
            }
        };
        controller.ApplyScene(baseScene with
        {
            Revision = 15,
            Media = mediaCyan with { Clock = clock with { PositionMs = 12_000, AtQpc = Stopwatch.GetTimestamp() } },
            Lyrics = wideAndShortLyrics,
            Settings = expandedWideOnPrimary,
            MiniPlayerExpanded = true
        });
        WaitUntil(() => controller.LastRenderedSceneRevision >= 15, timeoutMs: 1500);
        Thread.Sleep(120);

        RectPx primaryExpandedBounds = controller.CurrentIslandScreenBounds;
        int primaryExpW = primaryExpandedBounds.Width;
        int expStartCx = (primaryExpandedBounds.Left + primaryExpandedBounds.Right) / 2;
        int expStartCy = (primaryExpandedBounds.Top + primaryExpandedBounds.Bottom) / 2;

        controller.BeginFloatingDragStep(expStartCx, expStartCy);
        controller.MoveFloatingDragStep(3840, 600); // Center of MON_RIGHT (144 DPI = 1.50x vs PRIMARY 120 DPI = 1.25x -> 1.20x)
        int rightMonExpandedDragW = controller.CurrentIslandScreenBounds.Width;
        int expectedScaledW = IslandGeometryMath.MakeEven((int)Math.Round(primaryExpW * (144.0 / 120.0)));
        Assert.True(rightMonExpandedDragW >= primaryExpW + 100,
            $"Expected mixed-DPI expanded drag width to scale up on 144 DPI monitor: primary={primaryExpW}, right={rightMonExpandedDragW}");
        Assert.InRange(Math.Abs(rightMonExpandedDragW - expectedScaledW), 0, 8); // <= 6px SnapPx(2.0 DIP) spectrum bar pixel-hint delta
        controller.EndFloatingDragStep();
        Assert.True(emittedCommands.TryDequeue(out _));

        IntPtr foregroundAfter = GetForegroundWindow();
        if (foregroundBefore != IntPtr.Zero)
        {
            Assert.Equal(foregroundBefore, foregroundAfter);
        }
    }

    [Fact]
    public void CoverArtPaletteExtractor_DecodesBmp_ClampsWoledPeakOnDark_AndClampsLuma110OnLight()
    {
        byte[] bmp = CreateSolidBmp2x2(b: 80, g: 150, r: 245);

        using var wic = new IWICImagingFactory();
        var decoded = CoverArtPaletteExtractor.TryDecodeThumbnailAndPalette(
            wic,
            new ArtworkPayload("hash-coral", "image/bmp", bmp),
            targetSizePx: 32);

        Assert.NotNull(decoded);
        Assert.Equal(32, decoded!.Width);
        Assert.Equal(32, decoded.Height);

        byte r = (byte)(decoded.SpectrumAccentArgb >> 16);
        byte g = (byte)(decoded.SpectrumAccentArgb >> 8);
        byte b = (byte)decoded.SpectrumAccentArgb;
        Assert.True(r <= 240 && g <= 240 && b <= 242);

        var appCover = new AppearanceSettings(SpectrumAccent: AccentMode.CoverAccent);
        uint lightAccent = CoverArtPaletteExtractor.ResolveSpectrumColorArgb(appCover, decoded.RawChromaAccentArgb, isLight: true);
        Assert.True(ComputeLuma(lightAccent) <= 110.001);

        var appNeutral = new AppearanceSettings(SpectrumAccent: AccentMode.NeutralGlass);
        Assert.Equal(CoverArtPaletteExtractor.DefaultNeutralSpectrumArgb, CoverArtPaletteExtractor.ResolveSpectrumColorArgb(appNeutral, null, isLight: false));
        Assert.Equal(CoverArtPaletteExtractor.DefaultLightNeutralSpectrumArgb, CoverArtPaletteExtractor.ResolveSpectrumColorArgb(appNeutral, null, isLight: true));
    }

    [Fact]
    public void TransportButtons_CaptureMouseAcross1PxEdgeSlip_IgnoreMouseLeaveWhilePressed_CancelOffTarget_AndSyncCollapseOnReleaseOrCaptureChanged()
    {
        const uint WM_MOUSEMOVE = 0x0200;
        const uint WM_LBUTTONDOWN = 0x0201;
        const uint WM_LBUTTONUP = 0x0202;
        const uint WM_CAPTURECHANGED = 0x0215;
        const uint WM_MOUSELEAVE = 0x02A3;

        var module = new OverlayModule();
        using var controller = (OverlayController)module.CreateHeadlessOverlayController();
        var emittedCommands = new ConcurrentQueue<AppCommand>();
        controller.CommandRequested += cmd => emittedCommands.Enqueue(cmd);
        controller.Start();

        DualHwndOverlayHost host = Assert.IsType<DualHwndOverlayHost>(controller.HostForTesting);
        IntPtr inputHwnd = controller.InputHwnd;
        Assert.NotEqual(IntPtr.Zero, inputHwnd);

        // Align monitor bounds with the relocated headless canvas bottom (-32000 + 230 at 120 DPI) so unlocked Ctrl-summon & KeepOut math run in-place
        var headlessMonitor = new MonitorDescriptor(
            "HEADLESS_MON",
            "Headless Monitor",
            new RectPx(-32000, -32000, -32000 + 1040, -32000 + 230),
            new RectPx(-32000, -32000, -32000 + 1040, -32000 + 230),
            120,
            true);
        var env = new EnvironmentSnapshot(1, new[] { headlessMonitor }, headlessMonitor, null, false, true, false, true);

        long nowQpc = Stopwatch.GetTimestamp();
        var media = new MediaSnapshot(
            Generation: 1,
            SelectedSessionId: "cloudmusic.exe",
            AppId: "cloudmusic.exe",
            Track: new TrackMetadata(new TrackKey("netease:186016"), "晴天", new[] { "周杰伦" }, "叶惠美", 269_000),
            Cover: null,
            Clock: new ClockAnchor(1, nowQpc, 12_000, 1.0, 0.0, 0.0, PlayState.Playing, ClockQuality.StopwatchAnchored),
            Controls: TransportCapabilities.Play | TransportCapabilities.Pause | TransportCapabilities.Next | TransportCapabilities.Previous,
            Sessions: Array.Empty<SessionSummary>());

        var lyrics = new LyricDocument(
            new SourceRef(LyricProvider.NetEase, "186016"),
            SyncLevel.LineSynced,
            269_000,
            new[] { new LyricLine("故事的小黄花 从出生那年就飘着", 10_000, 20_000, Array.Empty<LyricSyllable>()) });

        var settings = AppSettings.CreateDefault();
        var unlockedScene = new OverlayScene(
            Revision: 1,
            Media: media,
            Environment: env,
            Lyrics: lyrics,
            Settings: settings,
            TrackOffsetMs: 0,
            Suppression: SuppressionFlags.None,
            InteractiveLocked: false,
            MiniPlayerExpanded: false,
            CompactMode: false,
            DimmedPaused: false,
            ToastUntilQpc: null);

        controller.ApplyScene(unlockedScene);
        WaitUntil(() => controller.LastRenderedSceneRevision >= 1, timeoutMs: 1500);

        double simMs = 1000.0;
        void SummonAndLatchUnlockedExpanded()
        {
            // Far idle -> approach with Ctrl held for >= 120ms -> release Ctrl inside expanded island so it stays latched open
            host.StepHeadlessCursorOnSta(new CursorObservation(simMs, -31950, -31990, false, HotModifiers.None), snapSettled: true);
            simMs += 50.0;
            RectPx passivePill = host.PresentedIslandScreenBoundsForTesting;
            int pillCenterX = (passivePill.Left + passivePill.Right) / 2;
            int pillCenterY = (passivePill.Top + passivePill.Bottom) / 2;

            host.StepHeadlessCursorOnSta(new CursorObservation(simMs, pillCenterX - 240, pillCenterY - 60, false, HotModifiers.Control));
            simMs += 150.0;
            host.StepHeadlessCursorOnSta(new CursorObservation(simMs, pillCenterX, pillCenterY, false, HotModifiers.Control), snapSettled: true);
            Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);

            RectPx expandedBounds = host.PresentedIslandScreenBoundsForTesting;
            int expandedCenterX = (expandedBounds.Left + expandedBounds.Right) / 2;
            int expandedCenterY = (expandedBounds.Top + expandedBounds.Bottom) / 2;
            simMs += 40.0;
            host.StepHeadlessCursorOnSta(new CursorObservation(simMs, expandedCenterX, expandedCenterY, false, HotModifiers.None), snapSettled: true);
            Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);
            Assert.True(controller.IsInputCaptureActive);
        }

        static IntPtr PackClientLParam(int clientX, int clientY) =>
            (IntPtr)(((ushort)(short)clientY << 16) | (ushort)(short)clientX);

        (int ClientX, int ClientY) GetButtonCenterClient(TransportButtonKind button)
        {
            RectPx inputBounds = host.CurrentInputBoundsForTesting;
            IslandLayoutMetrics layout = Assert.IsType<IslandLayoutMetrics>(host.CurrentExpandedLayoutForTesting);
            RectPx btnCanvas = button switch
            {
                TransportButtonKind.Previous => layout.TransportBar.PreviousButtonCanvasPx,
                TransportButtonKind.PlayPause => layout.TransportBar.PlayPauseButtonCanvasPx,
                TransportButtonKind.Next => layout.TransportBar.NextButtonCanvasPx,
                _ => throw new ArgumentOutOfRangeException(nameof(button))
            };
            int screenX = layout.CanvasScreenPx.Left + (btnCanvas.Left + btnCanvas.Right) / 2;
            int screenY = layout.CanvasScreenPx.Top + (btnCanvas.Top + btnCanvas.Bottom) / 2;
            return (screenX - inputBounds.Left, screenY - inputBounds.Top);
        }

        // Case 1: Press Next -> slip 2px outside top edge (clientY = -2) + receive WM_MOUSELEAVE -> move back onto Next -> release:
        //         Must capture mouse on down, survive WM_MOUSELEAVE without collapsing, fire Next on release, and pair ReleaseCapture()!
        SummonAndLatchUnlockedExpanded();
        (int nextCx, int nextCy) = GetButtonCenterClient(TransportButtonKind.Next);

        host.InvokeOnStaSynchronously(() =>
        {
            SendMessageW(inputHwnd, WM_MOUSEMOVE, IntPtr.Zero, PackClientLParam(nextCx, nextCy));
            SendMessageW(inputHwnd, WM_LBUTTONDOWN, (IntPtr)1, PackClientLParam(nextCx, nextCy));
        });
        Assert.Equal(TransportButtonKind.Next, host.PressedButtonForTesting);
        Assert.Equal(inputHwnd, host.GetThreadCaptureHwndOnSta());

        host.InvokeOnStaSynchronously(() =>
        {
            // Finger slips 2px outside the top edge of HWND_Input and triggers WM_MOUSELEAVE while LMB is still held
            SendMessageW(inputHwnd, WM_MOUSEMOVE, (IntPtr)1, PackClientLParam(nextCx, -2));
            SendMessageW(inputHwnd, WM_MOUSELEAVE, IntPtr.Zero, IntPtr.Zero);
        });
        Assert.Equal(TransportButtonKind.Next, host.PressedButtonForTesting);
        Assert.Equal(TransportButtonKind.None, host.HoveredButtonForTesting);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);
        Assert.True(controller.IsInputCaptureActive);
        Assert.Equal(inputHwnd, host.GetThreadCaptureHwndOnSta());

        host.InvokeOnStaSynchronously(() =>
        {
            // Finger returns onto Next button and releases LMB
            SendMessageW(inputHwnd, WM_MOUSEMOVE, (IntPtr)1, PackClientLParam(nextCx, nextCy));
            SendMessageW(inputHwnd, WM_LBUTTONUP, IntPtr.Zero, PackClientLParam(nextCx, nextCy));
        });
        Assert.Equal(IntPtr.Zero, host.GetThreadCaptureHwndOnSta());
        Assert.Equal(TransportButtonKind.None, host.PressedButtonForTesting);
        Assert.True(emittedCommands.TryDequeue(out AppCommand? clickedNext));
        Assert.Equal(AppCommandKind.Next, clickedNext!.Kind);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);
        Assert.True(controller.IsInputCaptureActive);

        // Case 2: Press PlayPause -> slide onto Next (different button) inside island -> release:
        //         Must NOT fire PlayPause or Next, must pair ReleaseCapture(), and must keep island open since cursor is still inside!
        (int playCx, int playCy) = GetButtonCenterClient(TransportButtonKind.PlayPause);
        host.InvokeOnStaSynchronously(() =>
        {
            SendMessageW(inputHwnd, WM_MOUSEMOVE, IntPtr.Zero, PackClientLParam(playCx, playCy));
            SendMessageW(inputHwnd, WM_LBUTTONDOWN, (IntPtr)1, PackClientLParam(playCx, playCy));
            Assert.Equal(inputHwnd, host.GetThreadCaptureHwndOnSta());

            SendMessageW(inputHwnd, WM_MOUSEMOVE, (IntPtr)1, PackClientLParam(nextCx, nextCy));
            SendMessageW(inputHwnd, WM_LBUTTONUP, IntPtr.Zero, PackClientLParam(nextCx, nextCy));
        });
        Assert.Equal(IntPtr.Zero, host.GetThreadCaptureHwndOnSta());
        Assert.False(emittedCommands.TryDequeue(out _));
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);
        Assert.True(controller.IsInputCaptureActive);

        // Case 3: Press Previous -> slip 12px outside island + WM_MOUSELEAVE -> release outside island:
        //         Must NOT fire Previous, must pair ReleaseCapture(), AND must immediately sync collapse of unlocked expanded island!
        (int prevCx, int prevCy) = GetButtonCenterClient(TransportButtonKind.Previous);
        RectPx curInputBounds = host.CurrentInputBoundsForTesting;
        host.InvokeOnStaSynchronously(() =>
        {
            SendMessageW(inputHwnd, WM_MOUSEMOVE, IntPtr.Zero, PackClientLParam(prevCx, prevCy));
            SendMessageW(inputHwnd, WM_LBUTTONDOWN, (IntPtr)1, PackClientLParam(prevCx, prevCy));
            Assert.Equal(inputHwnd, host.GetThreadCaptureHwndOnSta());

            SendMessageW(inputHwnd, WM_MOUSEMOVE, (IntPtr)1, PackClientLParam(prevCx, -12));
            SendMessageW(inputHwnd, WM_MOUSELEAVE, IntPtr.Zero, IntPtr.Zero);
            SendMessageW(inputHwnd, WM_LBUTTONUP, IntPtr.Zero, PackClientLParam(prevCx, -12));
            Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);
            Assert.False(controller.IsInputCaptureActive);
        });
        simMs += 20.0;
        host.StepHeadlessCursorOnSta(new CursorObservation(simMs, curInputBounds.Left + prevCx, curInputBounds.Top - 12, false, HotModifiers.None));
        Assert.Equal(IntPtr.Zero, host.GetThreadCaptureHwndOnSta());
        Assert.Equal(TransportButtonKind.None, host.PressedButtonForTesting);
        Assert.False(emittedCommands.TryDequeue(out _));
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);
        Assert.False(controller.IsInputCaptureActive);

        // Case 4: Re-summon -> press PlayPause -> cursor moves outside -> external WM_CAPTURECHANGED preempts capture:
        //         Must NOT fire command, must pair ReleaseCapture(), AND must sync collapse state cleanly!
        simMs += 400.0;
        SummonAndLatchUnlockedExpanded();
        (playCx, playCy) = GetButtonCenterClient(TransportButtonKind.PlayPause);
        curInputBounds = host.CurrentInputBoundsForTesting;
        host.InvokeOnStaSynchronously(() =>
        {
            SendMessageW(inputHwnd, WM_MOUSEMOVE, IntPtr.Zero, PackClientLParam(playCx, playCy));
            SendMessageW(inputHwnd, WM_LBUTTONDOWN, (IntPtr)1, PackClientLParam(playCx, playCy));
            Assert.Equal(inputHwnd, host.GetThreadCaptureHwndOnSta());

            SendMessageW(inputHwnd, WM_MOUSEMOVE, (IntPtr)1, PackClientLParam(-20, -20));
            SendMessageW(inputHwnd, WM_CAPTURECHANGED, IntPtr.Zero, IntPtr.Zero);
            Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);
            Assert.False(controller.IsInputCaptureActive);
        });
        simMs += 20.0;
        host.StepHeadlessCursorOnSta(new CursorObservation(simMs, curInputBounds.Left - 20, curInputBounds.Top - 20, false, HotModifiers.None));
        Assert.Equal(IntPtr.Zero, host.GetThreadCaptureHwndOnSta());
        Assert.Equal(TransportButtonKind.None, host.PressedButtonForTesting);
        Assert.False(emittedCommands.TryDequeue(out _));
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, host.HoverStateForTesting);
        Assert.False(controller.IsInputCaptureActive);
    }

    private static double ComputeLuma(uint argb)
    {
        byte r = (byte)(argb >> 16);
        byte g = (byte)(argb >> 8);
        byte b = (byte)argb;
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static void WaitUntil(Func<bool> predicate, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return;
            Thread.Sleep(10);
        }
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
