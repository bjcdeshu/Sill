#nullable enable
using System;
using System.Numerics;
using Sill.Contracts;
using Sill.Overlay.Geometry;
using Sill.Overlay.Interaction;
using Sill.Overlay.Karaoke;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.WIC;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

namespace Sill.Overlay.Rendering;

/// <summary>
/// DirectComposition + Direct2D1 + DirectWrite RWBG WOLED 240Hz Liquid Glass renderer.
/// - Enforces D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE (zero ClearType fringing on RWBG WOLED).
/// - Pre-bakes 3px Gaussian-blurred dark glyph scrim + unsung &amp; sung/shine surfaces once per line.
/// - Drives 240Hz syllable sweep, -1.0 DIP active-word float, and horizontal pan via zero-allocation InsetClips.
/// </summary>
public sealed class OverlayVisualRenderer : IDisposable
{
    private ID3D11Device? _d3dDevice;
    private IDXGIDevice? _dxgiDevice;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _offscreenDc;
    private IDWriteFactory? _dwriteFactory;
    private IDWriteRenderingParams? _woledGrayscaleParams;
    private IWICImagingFactory? _wicFactory;

    private Compositor? _compositor;
    private DesktopWindowTarget? _windowTarget;
    private CompositionGraphicsDevice? _compGraphics;

    private ContainerVisual? _rootVisual;
    private InsetClip? _rootClip;

    private SpriteVisual? _bezelReflectionVisual;
    private CompositionDrawingSurface? _bezelReflectionSurface;
    private CompositionSurfaceBrush? _bezelReflectionBrush;
    private int _bezelSurfW;

    private ContainerVisual? _islandMotionVisual;

    // Shaped live HostBackdrop glass layer
    private ContainerVisual? _glassClipContainer;
    private InsetClip? _glassBottomClip;
    private SpriteVisual? _glassBackdropVisual;
    private CompositionRoundedRectangleGeometry? _glassRoundedGeom;
    private CompositionGeometricClip? _glassGeometricClip;
    private CompositionEffectsInterop.LiquidGlassBrushBundle? _glassBrushBundle;
    private uint _activeGlassTintArgb;
    private bool _activeTransparencyAllowed = true;
    private float _activeBlurSigmaPx;

    // Chrome rim + grounding shade + contact shadow + transport bar layer
    private SpriteVisual? _chromeVisual;
    private CompositionDrawingSurface? _chromeSurface;
    private CompositionSurfaceBrush? _chromeBrush;
    private CompositionNineGridBrush? _chromeNineGridBrush;
    private int _chromeSurfW;
    private int _chromeSurfH;

    // Cover art squircle layer
    private SpriteVisual? _coverVisual;
    private CompositionDrawingSurface? _coverSurface;
    private CompositionSurfaceBrush? _coverBrush;
    private int _coverSurfSize;
    private string? _cachedCoverHash;
    private bool _coverSurfaceDirty = true;
    private CoverArtPaletteExtractor.DecodedArtworkResult? _decodedCover;
    private uint? _extractedCoverAccentArgb;

    // 5-bar symmetric spectrum visuals (compositor-driven heights at 240Hz, zero D2D redraw per frame!)
    private ContainerVisual? _spectrumContainer;
    private readonly SpriteVisual?[] _spectrumBars = new SpriteVisual?[5];
    private readonly CompositionRoundedRectangleGeometry?[] _spectrumBarGeoms = new CompositionRoundedRectangleGeometry?[5];
    private CompositionColorBrush? _spectrumBarBrush;
    private uint _activeSpectrumColorArgb;
    private readonly float[] _smoothedBands = new float[5];
    private double _lastSpectrumTickMs;

    // 240Hz 3-slice zero-ghosting karaoke lyric viewport
    private ContainerVisual? _lyricViewportVisual;
    private InsetClip? _lyricViewportClip;
    private ContainerVisual? _lyricPanContainer;

    private SpriteVisual? _pastSungVisual;
    private InsetClip? _pastSungClip;

    private ContainerVisual? _activeWordContainer;
    private SpriteVisual? _activeUnsungVisual;
    private InsetClip? _activeUnsungClip;
    private SpriteVisual? _activeSungVisual;
    private InsetClip? _activeSungClip;

    private SpriteVisual? _futureUnsungVisual;
    private InsetClip? _futureUnsungClip;

    private SpriteVisual? _secondaryLineVisual;

    private CompositionDrawingSurface? _unsungLineSurface;
    private CompositionSurfaceBrush? _unsungLineBrush;
    private CompositionDrawingSurface? _sungLineSurface;
    private CompositionSurfaceBrush? _sungLineBrush;
    private CompositionDrawingSurface? _secondaryLineSurface;
    private CompositionSurfaceBrush? _secondaryLineBrush;
    private int _lineSurfW;
    private int _lineSurfH;
    private int _lineSurfOriginXPx;
    private int _secSurfW;
    private int _secSurfH;

    // Cached state keys to avoid redundant D2D rasterization during 240Hz ticks
    private LyricSurfaceCacheKey _cachedLyricKey;
    private LyricLine? _cachedSourceLine;
    private MeasuredLyricLine? _cachedMeasuredLine;
    private ChromeCacheKey _cachedChromeKey;
    private float _smoothedIslandWidthPx;
    private float _smoothedIslandHeightPx;
    private float _smoothedPanOffsetPx;
    private double _lastRenderFrameMs;
    private bool _hasInitializedDimensions;
    private bool _isMotionSettling;

    public bool IsInitialized => _compositor is not null && _windowTarget is not null;
    public bool HasLiveHostBackdrop => _glassBrushBundle?.HasLiveHostBackdrop ?? false;
    public string? LastBackdropDiagnostic => _glassBrushBundle?.DiagnosticError;
    public MeasuredLyricLine? CurrentMeasuredLine => _cachedMeasuredLine;
    public bool IsMotionSettling => _isMotionSettling;
    public float CurrentSmoothedWidthPx => _hasInitializedDimensions ? _smoothedIslandWidthPx : 0f;
    public float CurrentSmoothedPanOffsetPx => _hasInitializedDimensions ? _smoothedPanOffsetPx : 0f;

    public bool IsExpandedHeightSettled(float targetHeightPx, float tolerancePx = 2.0f) =>
        _hasInitializedDimensions && MathF.Abs(_smoothedIslandHeightPx - targetHeightPx) <= tolerancePx;

    public bool IsExpandedBoxSettled(float targetWidthPx, float targetHeightPx, float tolerancePx = 2.0f) =>
        _hasInitializedDimensions
        && MathF.Abs(_smoothedIslandWidthPx - targetWidthPx) <= tolerancePx
        && MathF.Abs(_smoothedIslandHeightPx - targetHeightPx) <= tolerancePx;

    private readonly record struct LyricSurfaceCacheKey(
        string PrimaryText,
        string SecondaryText,
        string FontFamily,
        int FontSizeMilliPx,
        int FontWeight,
        uint PrimaryArgb,
        uint UnsungArgb,
        uint SecondaryArgb,
        bool WordShine,
        int SurfaceOriginXPx);

    private readonly record struct ChromeCacheKey(
        int WidthPx,
        int HeightPx,
        GlassShape Shape,
        bool IsExpanded,
        int RimBoostMilli,
        string TrackTitle,
        string TrackArtist,
        PlayState PlayState,
        TransportButtonKind HoveredButton,
        TransportButtonKind PressedButton,
        int BezelReflectionWidthPx);

    public void Initialize(IntPtr visualHwnd, int canvasWidthPx, int canvasHeightPx)
    {
        Dispose();

        _d3dDevice = CreateResilientD3D11Device();
        _dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
        _d2dDevice = _d2dFactory.CreateDevice(_dxgiDevice);
        _offscreenDc = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _offscreenDc.SetDpi(96f, 96f);

        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();
        // RWBG WOLED protection: clearTypeLevel = 0.0f, PixelGeometry.Flat, RenderingMode.NaturalSymmetric
        _woledGrayscaleParams = _dwriteFactory.CreateCustomRenderingParams(
            gamma: 1.8f,
            enhancedContrast: 0.1f,
            clearTypeLevel: 0.0f,
            pixelGeometry: PixelGeometry.Flat,
            renderingMode: RenderingMode.NaturalSymmetric);

        _wicFactory = new IWICImagingFactory();

        _compositor = new Compositor();
        _windowTarget = CompositionEffectsInterop.BindDesktopWindowTarget(_compositor, visualHwnd, isTopmost: true);
        _compGraphics = CompositionEffectsInterop.CreateCompositionGraphicsDevice(_compositor, _d2dDevice);

        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(canvasWidthPx, canvasHeightPx);
        _rootClip = _compositor.CreateInsetClip(0f, 0f, 0f, 0f);
        _rootVisual.Clip = _rootClip;
        _windowTarget.Root = _rootVisual;

        // Bezel reflection line (MicroGapPill Candidate B at Y = CH - 1)
        _bezelReflectionVisual = _compositor.CreateSpriteVisual();
        _bezelReflectionVisual.IsVisible = false;
        _rootVisual.Children.InsertAtTop(_bezelReflectionVisual);

        // Main island motion container
        _islandMotionVisual = _compositor.CreateContainerVisual();
        _rootVisual.Children.InsertAtTop(_islandMotionVisual);

        // Shaped live HostBackdrop glass container
        _glassClipContainer = _compositor.CreateContainerVisual();
        _glassBottomClip = _compositor.CreateInsetClip(0f, 0f, 0f, 0f);
        _glassClipContainer.Clip = _glassBottomClip;

        _glassBackdropVisual = _compositor.CreateSpriteVisual();
        _glassRoundedGeom = _compositor.CreateRoundedRectangleGeometry();
        _glassGeometricClip = _compositor.CreateGeometricClip(_glassRoundedGeom);
        _glassBackdropVisual.Clip = _glassGeometricClip;
        _glassClipContainer.Children.InsertAtTop(_glassBackdropVisual);
        _islandMotionVisual.Children.InsertAtTop(_glassClipContainer);

        // Chrome surface (hairline rim + bottom grounding shade + contact shadow + transport header)
        _chromeVisual = _compositor.CreateSpriteVisual();
        _islandMotionVisual.Children.InsertAtTop(_chromeVisual);

        // Cover art squircle visual
        _coverVisual = _compositor.CreateSpriteVisual();
        _islandMotionVisual.Children.InsertAtTop(_coverVisual);

        // Lyric viewport & 3-slice 240Hz karaoke container
        _lyricViewportVisual = _compositor.CreateContainerVisual();
        _lyricViewportClip = _compositor.CreateInsetClip(0f, 0f, 0f, 0f);
        _lyricViewportVisual.Clip = _lyricViewportClip;

        _lyricPanContainer = _compositor.CreateContainerVisual();
        _lyricViewportVisual.Children.InsertAtTop(_lyricPanContainer);

        _pastSungVisual = _compositor.CreateSpriteVisual();
        _pastSungClip = _compositor.CreateInsetClip();
        _pastSungVisual.Clip = _pastSungClip;
        _lyricPanContainer.Children.InsertAtTop(_pastSungVisual);

        _activeWordContainer = _compositor.CreateContainerVisual();
        _activeUnsungVisual = _compositor.CreateSpriteVisual();
        _activeUnsungClip = _compositor.CreateInsetClip();
        _activeUnsungVisual.Clip = _activeUnsungClip;
        _activeSungVisual = _compositor.CreateSpriteVisual();
        _activeSungClip = _compositor.CreateInsetClip();
        _activeSungVisual.Clip = _activeSungClip;
        _activeWordContainer.Children.InsertAtTop(_activeUnsungVisual);
        _activeWordContainer.Children.InsertAtTop(_activeSungVisual);
        _lyricPanContainer.Children.InsertAtTop(_activeWordContainer);

        _futureUnsungVisual = _compositor.CreateSpriteVisual();
        _futureUnsungClip = _compositor.CreateInsetClip();
        _futureUnsungVisual.Clip = _futureUnsungClip;
        _lyricPanContainer.Children.InsertAtTop(_futureUnsungVisual);

        _secondaryLineVisual = _compositor.CreateSpriteVisual();
        _secondaryLineVisual.IsVisible = false;
        _lyricViewportVisual.Children.InsertAtTop(_secondaryLineVisual);

        _islandMotionVisual.Children.InsertAtTop(_lyricViewportVisual);

        // 5-bar symmetric spectrum container
        _spectrumContainer = _compositor.CreateContainerVisual();
        _spectrumBarBrush = _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(224, 228, 230, 236));
        for (int i = 0; i < 5; i++)
        {
            SpriteVisual bar = _compositor.CreateSpriteVisual();
            bar.Brush = _spectrumBarBrush;
            CompositionRoundedRectangleGeometry barGeom = _compositor.CreateRoundedRectangleGeometry();
            bar.Clip = _compositor.CreateGeometricClip(barGeom);
            _spectrumBars[i] = bar;
            _spectrumBarGeoms[i] = barGeom;
            _spectrumContainer.Children.InsertAtTop(bar);
        }
        _islandMotionVisual.Children.InsertAtTop(_spectrumContainer);
    }

    public bool IsDeviceLost()
    {
        if (_d3dDevice is null) return false;
        return _d3dDevice.DeviceRemovedReason.Failure;
    }

    public void UpdateCanvasSize(int canvasWidthPx, int canvasHeightPx)
    {
        if (_rootVisual is not null)
        {
            _rootVisual.Size = new Vector2(canvasWidthPx, canvasHeightPx);
        }
    }

    public MeasuredLyricLine MeasureAndEnsureLineSurfaces(
        OverlayScene scene,
        in KaraokeLayoutEngine.ResolvedLineSelection lineSel,
        double dpiScale,
        float currentPanOffsetPx = 0f)
    {
        if (_dwriteFactory is null || _compGraphics is null || _compositor is null || _d2dFactory is null || _offscreenDc is null)
        {
            throw new InvalidOperationException("OverlayVisualRenderer is not initialized.");
        }

        AppearanceSettings app = scene.Settings.Appearance;
        double u = Math.Clamp(app.ScalePercent, 50, 200) / 100.0;
        float fontPx = Math.Max(11.0f, (float)(app.BaseFontSizeDip * u * dpiScale));
        float secFontPx = Math.Max(9.5f, fontPx * 0.80f);
        string fontFamily = ResolveFontFamily(app.FontFamily);
        int clampedWeight = Math.Clamp(app.FontWeight, 300, 700);

        int padPx = 6; // Room for 3px Gaussian glyph scrim and soft word shine
        int maxHwWidth = Math.Clamp((int)_offscreenDc.MaximumBitmapSize, 4096, 16384);

        var probeKey = new LyricSurfaceCacheKey(
            PrimaryText: lineSel.PrimaryText,
            SecondaryText: lineSel.SecondaryText ?? string.Empty,
            FontFamily: fontFamily,
            FontSizeMilliPx: (int)Math.Round(fontPx * 1000f),
            FontWeight: clampedWeight,
            PrimaryArgb: app.PrimaryTextArgb,
            UnsungArgb: app.UnsungTextArgb,
            SecondaryArgb: app.SecondaryTextArgb,
            WordShine: app.KaraokeWordShine,
            SurfaceOriginXPx: _lineSurfOriginXPx);

        if (_cachedMeasuredLine is not null
            && probeKey == _cachedLyricKey
            && ReferenceEquals(lineSel.Line, _cachedSourceLine))
        {
            int fullW = (int)Math.Ceiling(_cachedMeasuredLine.PrimaryWidthPx) + padPx * 2;
            if (fullW <= maxHwWidth ||
                (currentPanOffsetPx >= _lineSurfOriginXPx + 128f &&
                 currentPanOffsetPx + 960f <= _lineSurfOriginXPx + _lineSurfW - padPx * 2 - 128f))
            {
                return _cachedMeasuredLine;
            }
        }

        using IDWriteTextFormat primaryFormat = _dwriteFactory.CreateTextFormat(
            fontFamily,
            fontCollection: null!,
            (FontWeight)clampedWeight,
            FontStyle.Normal,
            FontStretch.Normal,
            fontPx,
            "zh-CN");
        primaryFormat.WordWrapping = WordWrapping.NoWrap;

        using IDWriteTextFormat secondaryFormat = _dwriteFactory.CreateTextFormat(
            fontFamily,
            fontCollection: null!,
            FontWeight.Regular,
            FontStyle.Normal,
            FontStretch.Normal,
            secFontPx,
            "zh-CN");
        secondaryFormat.WordWrapping = WordWrapping.NoWrap;

        MeasuredLyricLine measured = KaraokeLayoutEngine.MeasureWithDirectWrite(
            _dwriteFactory,
            primaryFormat,
            string.IsNullOrWhiteSpace(lineSel.SecondaryText) ? null : secondaryFormat,
            lineSel.PrimaryText,
            lineSel.SecondaryText,
            lineSel.Line?.Syllables);

        // Preserve full measured.PrimaryWidthPx; slide a hardware-bounded surface window when an ultra-long line exceeds maxHwWidth
        int rawTotalW = (int)Math.Ceiling(measured.PrimaryWidthPx) + padPx * 2;
        int surfW = Math.Clamp(rawTotalW, 16, maxHwWidth);
        int surfH = Math.Clamp((int)Math.Ceiling(measured.PrimaryHeightPx) + padPx * 2, 16, 256);

        int desiredOriginX = 0;
        if (rawTotalW > maxHwWidth)
        {
            int maxOrigin = rawTotalW - maxHwWidth;
            bool sameText = _cachedMeasuredLine is not null && string.Equals(_cachedMeasuredLine.PrimaryText, measured.PrimaryText, StringComparison.Ordinal);
            if (sameText &&
                currentPanOffsetPx >= _lineSurfOriginXPx + 128f &&
                currentPanOffsetPx + 960f <= _lineSurfOriginXPx + surfW - padPx * 2 - 128f)
            {
                desiredOriginX = Math.Clamp(_lineSurfOriginXPx, 0, maxOrigin);
            }
            else
            {
                desiredOriginX = Math.Clamp((int)Math.Floor(Math.Max(0f, currentPanOffsetPx)) - 1024, 0, maxOrigin);
            }
        }

        var key = probeKey with { SurfaceOriginXPx = desiredOriginX };

        // If text/font/colors/tile match a repeated chorus line and only LyricLine syllable timings changed, skip D2D redraw!
        if (_cachedMeasuredLine is not null && key == _cachedLyricKey && _unsungLineSurface is not null && _sungLineSurface is not null)
        {
            _lineSurfOriginXPx = desiredOriginX;
            _cachedSourceLine = lineSel.Line;
            _cachedMeasuredLine = measured;
            return measured;
        }

        EnsureLineSurfaces(surfW, surfH);

        using IDWriteTextLayout primaryLayout = _dwriteFactory.CreateTextLayout(
            measured.PrimaryText,
            primaryFormat,
            Math.Max(surfW, rawTotalW),
            surfH);
        primaryLayout.WordWrapping = WordWrapping.NoWrap;

        float drawOffsetX = padPx - desiredOriginX;

        // Build temporary offscreen alpha glyph bitmap for 3px scrim & word shine blur
        var targetProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target);

        using ID2D1Bitmap1 scrimSourceBmp = _offscreenDc.CreateBitmap(new SizeI(surfW, surfH), IntPtr.Zero, 0, targetProps);
        _offscreenDc.Target = scrimSourceBmp;
        _offscreenDc.BeginDraw();
        _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
        ConfigureGrayscaleText(_offscreenDc);
        using (ID2D1SolidColorBrush blackScrimBrush = _offscreenDc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.30f)))
        {
            _offscreenDc.DrawTextLayout(new Vector2(drawOffsetX, padPx), primaryLayout, blackScrimBrush, DrawTextOptions.None);
        }
        _offscreenDc.EndDraw();
        _offscreenDc.Target = null;

        // Draw Surface 1: 3px dark glyph scrim + unsung text
        Color4 unsungColor = IslandGeometryMath.ArgbToColor4(app.UnsungTextArgb, clampWoledPeak: true);
        CompositionEffectsInterop.DrawOnSurface(_unsungLineSurface!, surfW, surfH, (dc, _) =>
        {
            ConfigureGrayscaleText(dc);
            DrawBlurredBitmap(dc, scrimSourceBmp, blurSigma: 3.0f);
            using ID2D1SolidColorBrush unsungBrush = dc.CreateSolidColorBrush(unsungColor);
            dc.DrawTextLayout(new Vector2(drawOffsetX, padPx), primaryLayout, unsungBrush, DrawTextOptions.None);
        });

        // Draw Surface 2: 3px dark glyph scrim + optional soft word shine + peak-white sung text (0xFFF2F2F5)
        Color4 sungColor = IslandGeometryMath.ArgbToColor4(app.PrimaryTextArgb, clampWoledPeak: true);
        ID2D1Bitmap1? shineSourceBmp = null;
        if (app.KaraokeWordShine)
        {
            shineSourceBmp = _offscreenDc.CreateBitmap(new SizeI(surfW, surfH), IntPtr.Zero, 0, targetProps);
            _offscreenDc.Target = shineSourceBmp;
            _offscreenDc.BeginDraw();
            _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
            ConfigureGrayscaleText(_offscreenDc);
            using (ID2D1SolidColorBrush glowBrush = _offscreenDc.CreateSolidColorBrush(new Color4(0.95f, 0.95f, 0.97f, 0.22f)))
            {
                _offscreenDc.DrawTextLayout(new Vector2(drawOffsetX, padPx), primaryLayout, glowBrush, DrawTextOptions.None);
            }
            _offscreenDc.EndDraw();
            _offscreenDc.Target = null;
        }

        try
        {
            CompositionEffectsInterop.DrawOnSurface(_sungLineSurface!, surfW, surfH, (dc, _) =>
            {
                ConfigureGrayscaleText(dc);
                DrawBlurredBitmap(dc, scrimSourceBmp, blurSigma: 3.0f);
                if (shineSourceBmp is not null)
                {
                    DrawBlurredBitmap(dc, shineSourceBmp, blurSigma: 2.4f);
                }
                using ID2D1SolidColorBrush sungBrush = dc.CreateSolidColorBrush(sungColor);
                dc.DrawTextLayout(new Vector2(drawOffsetX, padPx), primaryLayout, sungBrush, DrawTextOptions.None);
            });
        }
        finally
        {
            shineSourceBmp?.Dispose();
        }

        // Optional Secondary Line Surface (when TwoLines = true & not hidden)
        if (!string.IsNullOrWhiteSpace(measured.SecondaryText))
        {
            int secW = Math.Clamp((int)Math.Ceiling(measured.SecondaryWidthPx) + padPx * 2, 16, 4096);
            int secH = Math.Clamp((int)Math.Ceiling(measured.SecondaryHeightPx) + padPx * 2, 14, 192);
            EnsureSecondarySurface(secW, secH);

            using IDWriteTextLayout secLayout = _dwriteFactory.CreateTextLayout(
                measured.SecondaryText,
                secondaryFormat,
                secW,
                secH);
            secLayout.WordWrapping = WordWrapping.NoWrap;

            Color4 secColor = IslandGeometryMath.ArgbToColor4(app.SecondaryTextArgb, clampWoledPeak: true);
            CompositionEffectsInterop.DrawOnSurface(_secondaryLineSurface!, secW, secH, (dc, _) =>
            {
                ConfigureGrayscaleText(dc);
                using ID2D1SolidColorBrush scrim = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.25f));
                dc.DrawTextLayout(new Vector2(padPx, padPx + 1f), secLayout, scrim, DrawTextOptions.None);
                using ID2D1SolidColorBrush secBrush = dc.CreateSolidColorBrush(secColor);
                dc.DrawTextLayout(new Vector2(padPx, padPx), secLayout, secBrush, DrawTextOptions.None);
            });
        }

        _lineSurfOriginXPx = desiredOriginX;
        _cachedLyricKey = key;
        _cachedSourceLine = lineSel.Line;
        _cachedMeasuredLine = measured;
        return measured;
    }

    public void HideAndResetMotion()
    {
        if (_islandMotionVisual is not null) _islandMotionVisual.IsVisible = false;
        if (_bezelReflectionVisual is not null) _bezelReflectionVisual.IsVisible = false;
        _hasInitializedDimensions = false;
        _isMotionSettling = false;
        _lastRenderFrameMs = 0.0;
    }

    public void RenderFrame(
        OverlayScene scene,
        IslandLayoutMetrics layout,
        MeasuredLyricLine measuredLine,
        in KaraokeSweepState sweep,
        in HoverVanishVisualSample vanishSample,
        SpectrumFrame latestSpectrum,
        TransportButtonKind hoveredButton,
        TransportButtonKind pressedButton,
        double nowMs,
        bool isVisible)
    {
        if (_compositor is null || _rootVisual is null || _islandMotionVisual is null)
        {
            return;
        }

        if (!isVisible || vanishSample.Opacity <= 0.001f)
        {
            _islandMotionVisual.IsVisible = false;
            if (_bezelReflectionVisual is not null) _bezelReflectionVisual.IsVisible = false;
            _isMotionSettling = false;
            _lastRenderFrameMs = nowMs;
            return;
        }

        _islandMotionVisual.IsVisible = true;
        AppearanceSettings app = scene.Settings.Appearance;
        IslandBoxPx targetBox = layout.IslandCanvasPx;

        // Frame-rate-independent 240Hz QPC exponential spring interpolation on width/height & horizontal pan
        if (!_hasInitializedDimensions)
        {
            _smoothedIslandWidthPx = targetBox.Width;
            _smoothedIslandHeightPx = targetBox.Height;
            _smoothedPanOffsetPx = sweep.HorizontalPanOffsetPx;
            _hasInitializedDimensions = true;
        }
        else
        {
            float dtMs = _lastRenderFrameMs <= 0.0
                ? 4.167f
                : (float)Math.Clamp(nowMs - _lastRenderFrameMs, 0.5, 100.0);
            float alphaW = 1.0f - MathF.Exp(-dtMs / 18.0f);
            float alphaH = 1.0f - MathF.Exp(-dtMs / 16.0f);
            float alphaPan = 1.0f - MathF.Exp(-dtMs / 20.0f);

            _smoothedIslandWidthPx = LerpSnap(_smoothedIslandWidthPx, targetBox.Width, alphaW);
            _smoothedIslandHeightPx = LerpSnap(_smoothedIslandHeightPx, targetBox.Height, alphaH);
            _smoothedPanOffsetPx = LerpSnap(_smoothedPanOffsetPx, sweep.HorizontalPanOffsetPx, alphaPan);
        }
        _lastRenderFrameMs = nowMs;

        _isMotionSettling =
            MathF.Abs(_smoothedIslandWidthPx - targetBox.Width) > 0.30f
            || MathF.Abs(_smoothedIslandHeightPx - targetBox.Height) > 0.30f
            || MathF.Abs(_smoothedPanOffsetPx - sweep.HorizontalPanOffsetPx) > 0.30f;

        float animW = Math.Max(64f, _smoothedIslandWidthPx);
        float animH = Math.Max(20f, _smoothedIslandHeightPx);
        float animLeft = targetBox.CenterX - animW * 0.5f;
        float animTop = targetBox.Bottom - animH;

        // Pause dim factor (8s paused -> 55% opacity for WOLED protection)
        float dimFactor = scene.DimmedPaused ? 0.55f : 1.0f;
        float effectiveOpacity = Math.Clamp(vanishSample.Opacity * dimFactor, 0f, 1f);

        // Position IslandMotionVisual in canvas coordinates
        _islandMotionVisual.Size = new Vector2(animW, animH);
        _islandMotionVisual.Offset = new Vector3(animLeft, animTop + vanishSample.TranslateYPx, 0f);
        _islandMotionVisual.CenterPoint = new Vector3(animW * 0.5f, animH, 0f); // BottomCenter pivot
        _islandMotionVisual.Scale = new Vector3(vanishSample.Scale, vanishSample.Scale, 1f);
        _islandMotionVisual.Opacity = effectiveOpacity;

        // 1. Update Live Liquid Glass Backdrop & Antialiased Geometric Clip
        uint desiredTint = IslandGeometryMath.ResolveEffectiveGlassTintArgb(app);
        bool transparencyAllowed = scene.Environment.TransparencyEffectsAllowed;
        EnsureGlassBackdropBrush(desiredTint, transparencyAllowed, (float)(IslandGeometryMath.GlassBlurSigmaDip * layout.DpiScale));

        _glassClipContainer!.Size = new Vector2(animW, animH);
        _glassBackdropVisual!.Size = new Vector2(animW, animH);

        if (app.Shape == GlassShape.FlushBottomTab)
        {
            // Flush-bottom trick: extend rounded-rect clip below animH so bottom corners fall outside _glassBottomClip,
            // leaving top corners antialiased at R_top (15/17 DIP) and bottom corners strictly 90-degree R_bottom = 0!
            float rt = Math.Min(targetBox.TopRadiusPx, Math.Min(animH, animW * 0.5f));
            _glassRoundedGeom!.Offset = Vector2.Zero;
            _glassRoundedGeom.Size = new Vector2(animW, animH + rt * 2f + 4f);
            _glassRoundedGeom.CornerRadius = new Vector2(rt, rt);
        }
        else
        {
            // MicroGapPill: full 4-corner capsule / 16 DIP expanded rounded rect
            float r = Math.Min(targetBox.TopRadiusPx, Math.Min(animH * 0.5f, animW * 0.5f));
            _glassRoundedGeom!.Offset = Vector2.Zero;
            _glassRoundedGeom.Size = new Vector2(animW, animH);
            _glassRoundedGeom.CornerRadius = new Vector2(r, r);
        }

        // 2. Update Chrome Surface (3-edge / full hairline + 10 DIP grounding shade + transport controls)
        int settledW = (int)Math.Round(targetBox.Width);
        int settledH = (int)Math.Round(targetBox.Height);
        UpdateChromeAndBezelSurfaces(
            scene,
            layout,
            settledW,
            settledH,
            vanishSample.RimBoostMultiplier,
            hoveredButton,
            pressedButton,
            effectiveOpacity);

        // 3. Update Cover Art Squircle
        UpdateCoverArtVisual(scene.Media.Cover, layout, animLeft, animTop);

        // 4. Update 240Hz 3-Slice Karaoke Lyric Visuals
        UpdateKaraokeVisuals(scene, layout, measuredLine, sweep, _smoothedPanOffsetPx, animLeft, animTop);

        // 5. Update 5-Bar Cover-Tinted Symmetric Audio Spectrum
        UpdateSpectrumVisuals(scene, layout, latestSpectrum, nowMs, animLeft, animTop);
    }

    private void EnsureGlassBackdropBrush(uint smokyTintArgb, bool transparencyAllowed, float blurSigmaPx)
    {
        if (_compositor is null || _glassBackdropVisual is null) return;

        if (_glassBrushBundle is not null
            && _activeGlassTintArgb == smokyTintArgb
            && _activeTransparencyAllowed == transparencyAllowed
            && MathF.Abs(_activeBlurSigmaPx - blurSigmaPx) < 0.05f)
        {
            return;
        }

        _glassBackdropVisual.Brush = null;
        _glassBrushBundle?.Dispose();
        _glassBrushBundle = CompositionEffectsInterop.CreateLiquidGlassBrush(
            _compositor,
            smokyTintArgb,
            transparencyAllowed,
            blurSigmaPx,
            IslandGeometryMath.GlassSaturation);
        _glassBackdropVisual.Brush = _glassBrushBundle.Brush;
        _activeGlassTintArgb = smokyTintArgb;
        _activeTransparencyAllowed = transparencyAllowed;
        _activeBlurSigmaPx = blurSigmaPx;
    }

    private void UpdateChromeAndBezelSurfaces(
        OverlayScene scene,
        IslandLayoutMetrics layout,
        int widthPx,
        int heightPx,
        float rimBoost,
        TransportButtonKind hoveredButton,
        TransportButtonKind pressedButton,
        float islandOpacity)
    {
        if (_compositor is null || _compGraphics is null || _d2dFactory is null || _dwriteFactory is null) return;

        AppearanceSettings app = scene.Settings.Appearance;
        string title = scene.Media.Track?.Title ?? string.Empty;
        string artist = scene.Media.Track?.PrimaryArtist ?? string.Empty;
        int bezelW = layout.IslandCanvasPx.BezelReflectionWidthPx;

        var key = new ChromeCacheKey(
            WidthPx: widthPx,
            HeightPx: heightPx,
            Shape: app.Shape,
            IsExpanded: layout.IsExpanded,
            RimBoostMilli: (int)Math.Round(rimBoost * 1000f),
            TrackTitle: layout.IsExpanded ? title : string.Empty,
            TrackArtist: layout.IsExpanded ? artist : string.Empty,
            PlayState: layout.IsExpanded ? scene.Media.Clock.State : PlayState.Unknown,
            HoveredButton: layout.IsExpanded ? hoveredButton : TransportButtonKind.None,
            PressedButton: layout.IsExpanded ? pressedButton : TransportButtonKind.None,
            BezelReflectionWidthPx: bezelW);

        if (key != _cachedChromeKey || _chromeSurface is null)
        {
            int padShadow = app.Shape == GlassShape.MicroGapPill ? 6 : 2;
            int surfW = Math.Max(32, widthPx + padShadow * 2);
            int surfH = Math.Max(24, heightPx + padShadow * 2);

            if (_chromeSurface is null)
            {
                _chromeSurface = CompositionEffectsInterop.CreatePremultipliedSurface(_compGraphics, surfW, surfH);
                _chromeBrush = _compositor.CreateSurfaceBrush(_chromeSurface);
                _chromeBrush.Stretch = CompositionStretch.Fill;
                _chromeNineGridBrush = _compositor.CreateNineGridBrush();
                _chromeNineGridBrush.Source = _chromeBrush;
                _chromeVisual!.Brush = _chromeNineGridBrush;
                _chromeSurfW = surfW;
                _chromeSurfH = surfH;
            }
            else if (_chromeSurfW != surfW || _chromeSurfH != surfH)
            {
                CompositionEffectsInterop.ResizeDrawingSurface(_chromeSurface, surfW, surfH);
                _chromeSurfW = surfW;
                _chromeSurfH = surfH;
            }

            if (_chromeNineGridBrush is not null)
            {
                if (layout.IsExpanded)
                {
                    // Expanded transport bar carries typography/icons; keep 1:1 non-sliced
                    _chromeNineGridBrush.SetInsets(0f, 0f, 0f, 0f);
                }
                else
                {
                    // Preserve 1.0px vertical side hairlines and circular R_top corners during 240Hz width morphs
                    float maxR = Math.Max(layout.IslandCanvasPx.TopRadiusPx, layout.IslandCanvasPx.BottomRadiusPx);
                    float insetX = MathF.Min(surfW * 0.45f, MathF.Ceiling(maxR + padShadow + 2f));
                    float insetTop = MathF.Min(surfH * 0.45f, MathF.Ceiling(layout.IslandCanvasPx.TopRadiusPx + padShadow + 1f));
                    float insetBottom = MathF.Min(
                        surfH * 0.45f,
                        MathF.Ceiling(Math.Max(layout.IslandCanvasPx.BottomRadiusPx, layout.IslandCanvasPx.GroundingShadeHeightPx) + padShadow + 1f));
                    _chromeNineGridBrush.SetInsets(insetX, insetTop, insetX, insetBottom);
                }
            }

            var localBox = new IslandBoxPx(
                Left: padShadow,
                Top: padShadow,
                Right: padShadow + widthPx,
                Bottom: padShadow + (app.Shape == GlassShape.FlushBottomTab ? heightPx + padShadow : heightPx),
                TopRadiusPx: layout.IslandCanvasPx.TopRadiusPx,
                BottomRadiusPx: layout.IslandCanvasPx.BottomRadiusPx,
                HasOpenBottomRim: layout.IslandCanvasPx.HasOpenBottomRim,
                GroundingShadeHeightPx: layout.IslandCanvasPx.GroundingShadeHeightPx,
                BezelReflectionWidthPx: bezelW,
                BezelReflectionY: 0f);

            // Adjust FlushBottomTab local bottom so it aligns exactly with IslandMotionVisual bottom
            if (app.Shape == GlassShape.FlushBottomTab)
            {
                localBox = localBox with { Bottom = padShadow + heightPx };
            }

            CompositionEffectsInterop.DrawOnSurface(_chromeSurface, surfW, surfH, (dc, _) =>
            {
                dc.AntialiasMode = AntialiasMode.PerPrimitive;
                ConfigureGrayscaleText(dc);

                using ID2D1PathGeometry fillGeom = Direct2DGeometryBuilder.CreateFillGeometry(_d2dFactory, in localBox);
                using ID2D1PathGeometry rimGeom = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(_d2dFactory, in localBox);

                // Subtle downward contact shadow on MicroGapPill (Candidate B), punching out pill interior so glass tint stays pure
                if (app.Shape == GlassShape.MicroGapPill)
                {
                    var shadowRect = new RoundedRectangle
                    {
                        Rect = new Rect(localBox.Left + 1f, localBox.Top + 2f, localBox.Width - 2f, localBox.Height),
                        RadiusX = localBox.TopRadiusPx,
                        RadiusY = localBox.TopRadiusPx
                    };
                    using ID2D1SolidColorBrush shadowBrush = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.34f));
                    dc.FillRoundedRectangle(shadowRect, shadowBrush);

                    PrimitiveBlend prevBlend = dc.PrimitiveBlend;
                    dc.PrimitiveBlend = PrimitiveBlend.Copy;
                    try
                    {
                        using ID2D1SolidColorBrush punchOutBrush = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0f));
                        dc.FillGeometry(fillGeom, punchOutBrush);
                    }
                    finally
                    {
                        dc.PrimitiveBlend = prevBlend;
                    }
                }

                // Subtle luminance veil + top glass sheen + 10 DIP inner bottom grounding shade (Candidate A)
                using ID2D1Layer glassMaskLayer = dc.CreateLayer(null);
                var glassLayerParams = new LayerParameters1
                {
                    ContentBounds = new Rect(localBox.Left, localBox.Top, localBox.Width, localBox.Height),
                    GeometricMask = fillGeom,
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = 1.0f,
                    LayerOptions = LayerOptions1.None
                };
                dc.PushLayer(ref glassLayerParams, glassMaskLayer);
                try
                {
                    // Top 40% specular body sheen
                    float sheenH = Math.Max(6f, localBox.Height * 0.42f);
                    using ID2D1GradientStopCollection sheenStops = dc.CreateGradientStopCollection(new[]
                    {
                        new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, 0.055f) },
                        new GradientStop { Position = 1.0f, Color = new Color4(1f, 1f, 1f, 0.0f) }
                    });
                    using ID2D1LinearGradientBrush sheenBrush = dc.CreateLinearGradientBrush(
                        new LinearGradientBrushProperties
                        {
                            StartPoint = new Vector2(localBox.CenterX, localBox.Top),
                            EndPoint = new Vector2(localBox.CenterX, localBox.Top + sheenH)
                        },
                        sheenStops);
                    dc.FillRectangle(new Rect(localBox.Left, localBox.Top, localBox.Width, sheenH), sheenBrush);

                    // FlushBottomTab 10 DIP bottom inner grounding shade into #000000 bezel
                    if (localBox.GroundingShadeHeightPx > 0.5f)
                    {
                        float shadeTop = localBox.Bottom - localBox.GroundingShadeHeightPx;
                        using ID2D1GradientStopCollection shadeStops = dc.CreateGradientStopCollection(new[]
                        {
                            new GradientStop { Position = 0.0f, Color = new Color4(0f, 0f, 0f, 0.0f) },
                            new GradientStop { Position = 1.0f, Color = new Color4(0f, 0f, 0f, 0.26f) }
                        });
                        using ID2D1LinearGradientBrush shadeBrush = dc.CreateLinearGradientBrush(
                            new LinearGradientBrushProperties
                            {
                                StartPoint = new Vector2(localBox.CenterX, shadeTop),
                                EndPoint = new Vector2(localBox.CenterX, localBox.Bottom)
                            },
                            shadeStops);
                        dc.FillRectangle(new Rect(localBox.Left, shadeTop, localBox.Width, localBox.GroundingShadeHeightPx), shadeBrush);
                    }

                    // Expanded Upward Transport Bar (Track/Artist + Previous / PlayPause / Next ONLY!)
                    if (layout.IsExpanded)
                    {
                        DrawTransportBarInLocalSpace(
                            dc,
                            layout,
                            padShadow - layout.IslandCanvasPx.Left,
                            padShadow - layout.IslandCanvasPx.Top,
                            title,
                            artist,
                            scene.Media.Clock.State,
                            hoveredButton,
                            pressedButton);
                    }
                }
                finally
                {
                    dc.PopLayer();
                }

                // 0.5px-inset 1.0 physical-px specular hairline
                if (localBox.HasOpenBottomRim)
                {
                    // FlushBottomTab: open 3-edge hairline tapering 0.15 -> 0.11 -> 0.00 at Y = 1440 (border-bottom: 0)
                    float topAlpha = Math.Clamp(0.15f * rimBoost, 0f, 0.32f);
                    float midAlpha = Math.Clamp(0.11f * rimBoost, 0f, 0.24f);
                    using ID2D1GradientStopCollection rimStops = dc.CreateGradientStopCollection(new[]
                    {
                        new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, topAlpha) },
                        new GradientStop { Position = 0.35f, Color = new Color4(1f, 1f, 1f, midAlpha) },
                        new GradientStop { Position = 0.82f, Color = new Color4(1f, 1f, 1f, midAlpha * 0.75f) },
                        new GradientStop { Position = 1.0f, Color = new Color4(1f, 1f, 1f, 0.0f) }
                    });
                    using ID2D1LinearGradientBrush rimGrad = dc.CreateLinearGradientBrush(
                        new LinearGradientBrushProperties
                        {
                            StartPoint = new Vector2(localBox.CenterX, localBox.Top),
                            EndPoint = new Vector2(localBox.CenterX, localBox.Bottom)
                        },
                        rimStops);
                    dc.DrawGeometry(rimGeom, rimGrad, strokeWidth: 1.0f);
                }
                else
                {
                    // MicroGapPill: full 1.0px rgba(255,255,255,0.13) perimeter rim
                    float pillAlpha = Math.Clamp(0.13f * rimBoost, 0f, 0.28f);
                    using ID2D1SolidColorBrush rimBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, pillAlpha));
                    dc.DrawGeometry(rimGeom, rimBrush, strokeWidth: 1.0f);
                }
            });

            _chromeVisual!.Offset = new Vector3(-padShadow, -padShadow, 0f);
            _chromeVisual.Size = new Vector2(surfW, surfH);

            // Optional 1px ambient bezel reflection line at Y = 1440 (MicroGapPill Candidate B, 0.62 * W)
            if (app.Shape == GlassShape.MicroGapPill && bezelW > 8)
            {
                if (_bezelReflectionSurface is null)
                {
                    _bezelReflectionSurface = CompositionEffectsInterop.CreatePremultipliedSurface(_compGraphics, bezelW, 2);
                    _bezelReflectionBrush = _compositor.CreateSurfaceBrush(_bezelReflectionSurface);
                    _bezelReflectionVisual!.Brush = _bezelReflectionBrush;
                    _bezelSurfW = bezelW;
                }
                else if (_bezelSurfW != bezelW)
                {
                    CompositionEffectsInterop.ResizeDrawingSurface(_bezelReflectionSurface, bezelW, 2);
                    _bezelSurfW = bezelW;
                }

                CompositionEffectsInterop.DrawOnSurface(_bezelReflectionSurface, bezelW, 2, (dc, _) =>
                {
                    using ID2D1GradientStopCollection reflStops = dc.CreateGradientStopCollection(new[]
                    {
                        new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, 0.0f) },
                        new GradientStop { Position = 0.5f, Color = new Color4(1f, 1f, 1f, 0.22f) },
                        new GradientStop { Position = 1.0f, Color = new Color4(1f, 1f, 1f, 0.0f) }
                    });
                    using ID2D1LinearGradientBrush reflBrush = dc.CreateLinearGradientBrush(
                        new LinearGradientBrushProperties
                        {
                            StartPoint = new Vector2(0f, 1.5f),
                            EndPoint = new Vector2(bezelW, 1.5f)
                        },
                        reflStops);
                    dc.DrawLine(new Vector2(0f, 1.5f), new Vector2(bezelW, 1.5f), reflBrush, strokeWidth: 1.0f);
                });
            }

            _cachedChromeKey = key;
        }

        // Positionchrome & bezel reflection visual
        int pad = app.Shape == GlassShape.MicroGapPill ? 6 : 2;
        _chromeVisual!.Size = new Vector2(_islandMotionVisual!.Size.X + pad * 2, _islandMotionVisual.Size.Y + pad * 2);

        if (_bezelReflectionVisual is not null)
        {
            if (app.Shape == GlassShape.MicroGapPill && bezelW > 8)
            {
                _bezelReflectionVisual.IsVisible = true;
                _bezelReflectionVisual.Size = new Vector2(bezelW, 2f);
                _bezelReflectionVisual.Offset = new Vector3(
                    layout.IslandCanvasPx.CenterX - bezelW * 0.5f,
                    layout.CanvasScreenPx.Height - 2f,
                    0f);
                _bezelReflectionVisual.Opacity = islandOpacity;
            }
            else
            {
                _bezelReflectionVisual.IsVisible = false;
            }
        }
    }

    private void DrawTransportBarInLocalSpace(
        ID2D1DeviceContext dc,
        IslandLayoutMetrics layout,
        float dx,
        float dy,
        string title,
        string artist,
        PlayState playState,
        TransportButtonKind hoveredButton,
        TransportButtonKind pressedButton)
    {
        TransportBarLayoutPx bar = layout.TransportBar;
        double s = layout.DpiScale;

        // 1px rgba(255,255,255,0.08) horizontal divider between upward transport bar and lyric row
        float divY = bar.DividerYCanvasPx + dy;
        using (ID2D1SolidColorBrush divBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.08f)))
        {
            dc.DrawLine(
                new Vector2(bar.RowBoundsCanvasPx.Left + dx + (float)(10 * s), divY),
                new Vector2(bar.RowBoundsCanvasPx.Right + dx - (float)(10 * s), divY),
                divBrush,
                strokeWidth: 1.0f);
        }

        // Track Title & Artist on the left (clean single-line jewel typography, zero clutter)
        RectPx textBox = bar.TitleArtistBoundsCanvasPx;
        if (textBox.Width > 20 && !string.IsNullOrWhiteSpace(title))
        {
            float titlePx = Math.Max(11.5f, (float)(12.5 * s));
            float artistPx = Math.Max(10.0f, (float)(10.8 * s));
            string fontName = ResolveFontFamily(string.Empty);

            using IDWriteTextFormat titleFmt = _dwriteFactory!.CreateTextFormat(
                fontName, null!, FontWeight.Medium, FontStyle.Normal, FontStretch.Normal, titlePx, "zh-CN");
            titleFmt.WordWrapping = WordWrapping.NoWrap;
            using IDWriteInlineObject ellipsis = _dwriteFactory.CreateEllipsisTrimmingSign(titleFmt);
            titleFmt.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, ellipsis);

            bool hasArtist = !string.IsNullOrWhiteSpace(artist);
            float tx = textBox.Left + dx;
            float ty = textBox.Top + dy + (hasArtist ? 1f : (textBox.Height - titlePx) * 0.45f);

            using ID2D1SolidColorBrush scrim = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.28f));
            using ID2D1SolidColorBrush titleBrush = dc.CreateSolidColorBrush(new Color4(0.95f, 0.95f, 0.96f, 0.96f));
            using IDWriteTextLayout titleLayout = _dwriteFactory.CreateTextLayout(title, titleFmt, textBox.Width, titlePx + 6f);
            dc.DrawTextLayout(new Vector2(tx, ty + 1f), titleLayout, scrim, DrawTextOptions.None);
            dc.DrawTextLayout(new Vector2(tx, ty), titleLayout, titleBrush, DrawTextOptions.None);

            if (hasArtist)
            {
                using IDWriteTextFormat artistFmt = _dwriteFactory.CreateTextFormat(
                    fontName, null!, FontWeight.Regular, FontStyle.Normal, FontStretch.Normal, artistPx, "zh-CN");
                artistFmt.WordWrapping = WordWrapping.NoWrap;
                using IDWriteInlineObject artEllipsis = _dwriteFactory.CreateEllipsisTrimmingSign(artistFmt);
                artistFmt.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, artEllipsis);

                float ay = ty + titlePx + 1.5f;
                using ID2D1SolidColorBrush artistBrush = dc.CreateSolidColorBrush(new Color4(0.77f, 0.77f, 0.80f, 0.78f));
                using IDWriteTextLayout artistLayout = _dwriteFactory.CreateTextLayout(artist, artistFmt, textBox.Width, artistPx + 4f);
                dc.DrawTextLayout(new Vector2(tx, ay), artistLayout, artistBrush, DrawTextOptions.None);
            }
        }

        // Jewel-like vector Previous / PlayPause / Next controls ONLY
        DrawTransportButton(dc, bar.PreviousButtonCanvasPx, dx, dy, TransportButtonKind.Previous, playState, hoveredButton, pressedButton, s);
        DrawTransportButton(dc, bar.PlayPauseButtonCanvasPx, dx, dy, TransportButtonKind.PlayPause, playState, hoveredButton, pressedButton, s);
        DrawTransportButton(dc, bar.NextButtonCanvasPx, dx, dy, TransportButtonKind.Next, playState, hoveredButton, pressedButton, s);
    }

    private void DrawTransportButton(
        ID2D1DeviceContext dc,
        RectPx btnCanvas,
        float dx,
        float dy,
        TransportButtonKind kind,
        PlayState playState,
        TransportButtonKind hoveredButton,
        TransportButtonKind pressedButton,
        double dpiScale)
    {
        if (btnCanvas.Width <= 0) return;

        float x = btnCanvas.Left + dx;
        float y = btnCanvas.Top + dy;
        float w = btnCanvas.Width;
        float h = btnCanvas.Height;
        float cx = x + w * 0.5f;
        float cy = y + h * 0.5f;

        bool isPressed = pressedButton == kind;
        bool isHovered = hoveredButton == kind;

        if (isPressed || isHovered)
        {
            float bgAlpha = isPressed ? 0.10f : 0.06f;
            float r = Math.Min(w, h) * 0.30f;
            using ID2D1SolidColorBrush hoverBg = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, bgAlpha));
            dc.FillRoundedRectangle(new RoundedRectangle { Rect = new Rect(x, y, w, h), RadiusX = r, RadiusY = r }, hoverBg);
        }

        // WinShun tactile press scale (0.86x on press)
        float iconScale = isPressed ? 0.86f : 1.0f;
        float unit = (float)(4.6 * dpiScale) * iconScale;
        using ID2D1SolidColorBrush iconBrush = dc.CreateSolidColorBrush(new Color4(0.95f, 0.95f, 0.96f, isHovered ? 0.98f : 0.88f));

        switch (kind)
        {
            case TransportButtonKind.Previous:
            {
                float barW = Math.Max(1.5f, unit * 0.34f);
                dc.FillRoundedRectangle(
                    new RoundedRectangle { Rect = new Rect(cx - unit * 1.15f, cy - unit, barW, unit * 2f), RadiusX = barW * 0.4f, RadiusY = barW * 0.4f },
                    iconBrush);
                DrawFilledTriangle(dc, iconBrush,
                    new Vector2(cx - unit * 0.55f, cy),
                    new Vector2(cx + unit * 1.05f, cy - unit),
                    new Vector2(cx + unit * 1.05f, cy + unit));
                break;
            }

            case TransportButtonKind.PlayPause:
            {
                if (playState == PlayState.Playing)
                {
                    float barW = Math.Max(2.0f, unit * 0.52f);
                    float gap = unit * 0.42f;
                    dc.FillRoundedRectangle(
                        new RoundedRectangle { Rect = new Rect(cx - gap - barW, cy - unit * 1.05f, barW, unit * 2.1f), RadiusX = 1.0f, RadiusY = 1.0f },
                        iconBrush);
                    dc.FillRoundedRectangle(
                        new RoundedRectangle { Rect = new Rect(cx + gap, cy - unit * 1.05f, barW, unit * 2.1f), RadiusX = 1.0f, RadiusY = 1.0f },
                        iconBrush);
                }
                else
                {
                    DrawFilledTriangle(dc, iconBrush,
                        new Vector2(cx + unit * 1.15f, cy),
                        new Vector2(cx - unit * 0.85f, cy - unit * 1.1f),
                        new Vector2(cx - unit * 0.85f, cy + unit * 1.1f));
                }
                break;
            }

            case TransportButtonKind.Next:
            {
                float barW = Math.Max(1.5f, unit * 0.34f);
                DrawFilledTriangle(dc, iconBrush,
                    new Vector2(cx + unit * 0.55f, cy),
                    new Vector2(cx - unit * 1.05f, cy - unit),
                    new Vector2(cx - unit * 1.05f, cy + unit));
                dc.FillRoundedRectangle(
                    new RoundedRectangle { Rect = new Rect(cx + unit * 1.15f - barW, cy - unit, barW, unit * 2f), RadiusX = barW * 0.4f, RadiusY = barW * 0.4f },
                    iconBrush);
                break;
            }
        }
    }

    private void DrawFilledTriangle(ID2D1DeviceContext dc, ID2D1Brush brush, Vector2 p0, Vector2 p1, Vector2 p2)
    {
        using ID2D1PathGeometry tri = _d2dFactory!.CreatePathGeometry();
        using (ID2D1GeometrySink sink = tri.Open())
        {
            sink.BeginFigure(p0, FigureBegin.Filled);
            sink.AddLine(p1);
            sink.AddLine(p2);
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }
        dc.FillGeometry(tri, brush);
    }

    private unsafe void UpdateCoverArtVisual(
        ArtworkPayload? cover,
        IslandLayoutMetrics layout,
        float islandLeftCanvas,
        float islandTopCanvas)
    {
        if (_coverVisual is null || _compGraphics is null || _compositor is null || _wicFactory is null || _d2dFactory is null)
        {
            return;
        }

        string identity = cover?.IdentityHash ?? string.Empty;
        if (identity != _cachedCoverHash)
        {
            _cachedCoverHash = identity;
            _decodedCover = CoverArtPaletteExtractor.TryDecodeThumbnailAndPalette(_wicFactory, cover, targetSizePx: 64);
            _extractedCoverAccentArgb = _decodedCover?.SpectrumAccentArgb ?? cover?.SuggestedAccentArgb;
            _coverSurfaceDirty = true;
        }

        RectPx coverBox = layout.CoverArtCanvasPx;
        if (coverBox.Width <= 0 || coverBox.Height <= 0)
        {
            _coverVisual.IsVisible = false;
            return;
        }

        _coverVisual.IsVisible = true;
        int sizePx = Math.Max(16, coverBox.Width);

        if (_coverSurface is null || _coverSurfSize != sizePx || _coverSurfaceDirty)
        {
            if (_coverSurface is null)
            {
                _coverSurface = CompositionEffectsInterop.CreatePremultipliedSurface(_compGraphics, sizePx, sizePx);
                _coverBrush = _compositor.CreateSurfaceBrush(_coverSurface);
                _coverVisual.Brush = _coverBrush;
                _coverSurfSize = sizePx;
            }
            else if (_coverSurfSize != sizePx)
            {
                CompositionEffectsInterop.ResizeDrawingSurface(_coverSurface, sizePx, sizePx);
                _coverSurfSize = sizePx;
            }
            _coverSurfaceDirty = false;

            float r = Math.Clamp(layout.CoverArtRadiusPx, 2f, sizePx * 0.45f);
            CompositionEffectsInterop.DrawOnSurface(_coverSurface, sizePx, sizePx, (dc, _) =>
            {
                dc.AntialiasMode = AntialiasMode.PerPrimitive;
                var sqBox = new IslandBoxPx(0f, 0f, sizePx, sizePx, r, r, false, 0f, 0, 0f);
                using ID2D1PathGeometry clipPath = Direct2DGeometryBuilder.CreateFillGeometry(_d2dFactory, in sqBox);

                using ID2D1Layer coverMaskLayer = dc.CreateLayer(null);
                var coverLayerParams = new LayerParameters1
                {
                    ContentBounds = new Rect(0f, 0f, sizePx, sizePx),
                    GeometricMask = clipPath,
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = 1.0f
                };
                dc.PushLayer(ref coverLayerParams, coverMaskLayer);
                try
                {
                    if (_decodedCover is { } art)
                    {
                        fixed (byte* ptr = art.PremultipliedBgraPixels)
                        {
                            var props = new BitmapProperties(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96f, 96f);
                            using ID2D1Bitmap bmp = dc.CreateBitmap(new SizeI(art.Width, art.Height), (IntPtr)ptr, (uint)(art.Width * 4), props);
                            dc.DrawBitmap(
                                bmp,
                                new Rect(0f, 0f, sizePx, sizePx),
                                1.0f,
                                Vortice.Direct2D1.BitmapInterpolationMode.Linear,
                                new Rect(0f, 0f, art.Width, art.Height));
                        }
                    }
                    else
                    {
                        // Restrained dark glass vinyl placeholder when player sends no cover bytes
                        using ID2D1SolidColorBrush bg = dc.CreateSolidColorBrush(new Color4(0.16f, 0.16f, 0.20f, 0.85f));
                        dc.FillRectangle(new Rect(0f, 0f, sizePx, sizePx), bg);
                        using ID2D1SolidColorBrush disc = dc.CreateSolidColorBrush(new Color4(0.88f, 0.88f, 0.92f, 0.35f));
                        dc.DrawEllipse(new Ellipse(new Vector2(sizePx * 0.5f, sizePx * 0.5f), sizePx * 0.24f, sizePx * 0.24f), disc, 1.2f);
                    }
                }
                finally
                {
                    dc.PopLayer();
                }

                // 1px rgba(255,255,255,0.16) cover squircle border
                using ID2D1SolidColorBrush ringBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.16f));
                dc.DrawRoundedRectangle(
                    new RoundedRectangle { Rect = new Rect(0.5f, 0.5f, sizePx - 1f, sizePx - 1f), RadiusX = Math.Max(1f, r - 0.5f), RadiusY = Math.Max(1f, r - 0.5f) },
                    ringBrush,
                    strokeWidth: 1.0f);
            });
        }

        _coverVisual.Offset = new Vector3(coverBox.Left - islandLeftCanvas, coverBox.Top - islandTopCanvas, 0f);
        _coverVisual.Size = new Vector2(sizePx, sizePx);
    }

    private void UpdateKaraokeVisuals(
        OverlayScene scene,
        IslandLayoutMetrics layout,
        MeasuredLyricLine measured,
        in KaraokeSweepState sweep,
        float panOffsetPx,
        float islandLeftCanvas,
        float islandTopCanvas)
    {
        if (_lyricViewportVisual is null || _lyricPanContainer is null) return;

        RectPx vp = layout.LyricViewportCanvasPx;
        if (scene.CompactMode || vp.Width <= 4 || vp.Height <= 4 || string.IsNullOrEmpty(measured.PrimaryText))
        {
            _lyricViewportVisual.IsVisible = false;
            return;
        }

        _lyricViewportVisual.IsVisible = true;
        _lyricViewportVisual.Offset = new Vector3(vp.Left - islandLeftCanvas, vp.Top - islandTopCanvas, 0f);
        _lyricViewportVisual.Size = new Vector2(vp.Width, vp.Height);

        const float padPx = 6f;
        float surfW = _lineSurfW;
        float surfH = _lineSurfH;

        // Center horizontally inside viewport when shorter than viewport; pan smoothly (with sliding tile origin) when overflowing
        float baseX = (measured.PrimaryWidthPx < vp.Width
            ? (float)Math.Floor((vp.Width - measured.PrimaryWidthPx) * 0.5f) - padPx
            : -panOffsetPx - padPx) + _lineSurfOriginXPx;

        float primaryTopY = layout.IsTwoLine && _secondaryLineSurface is not null
            ? (float)Math.Floor((vp.Height - (measured.PrimaryHeightPx + measured.SecondaryHeightPx + 2f)) * 0.5f) - padPx
            : (float)Math.Floor((vp.Height - measured.PrimaryHeightPx) * 0.5f) - 1f - padPx; // -1px optical bias

        _lyricPanContainer.Offset = new Vector3(baseX, primaryTopY, 0f);
        _lyricPanContainer.Size = new Vector2(surfW, surfH);

        Vector2 surfSize = new(surfW, surfH);
        _pastSungVisual!.Size = surfSize;
        _activeWordContainer!.Size = surfSize;
        _activeUnsungVisual!.Size = surfSize;
        _activeSungVisual!.Size = surfSize;
        _futureUnsungVisual!.Size = surfSize;

        // Convert text-space X coordinates into sliding tile surface coordinates (+padPx - _lineSurfOriginXPx)
        float shiftX = padPx - _lineSurfOriginXPx;
        float pastRight = sweep.PastSungRightPx <= 0.01f ? 0f : Math.Clamp(sweep.PastSungRightPx + shiftX, 0f, surfW);
        float wordLeft = sweep.ActiveWordLeftPx <= 0.01f ? 0f : Math.Clamp(sweep.ActiveWordLeftPx + shiftX, 0f, surfW);
        float wordSweep = sweep.ActiveWordSweepPx <= 0.01f ? 0f : Math.Clamp(sweep.ActiveWordSweepPx + shiftX, wordLeft, surfW);
        float wordRight = sweep.ActiveWordRightPx >= measured.PrimaryWidthPx - 0.05f
            ? surfW
            : Math.Clamp(sweep.ActiveWordRightPx + shiftX, wordSweep, surfW);

        // Slice 1: [0 .. wordLeft] Past sung syllables (stationary Y = 0)
        _pastSungVisual.IsVisible = pastRight > 0.2f;
        _pastSungClip!.LeftInset = 0f;
        _pastSungClip.RightInset = Math.Max(0f, surfW - pastRight);

        // Slice 2: [wordLeft .. wordRight] Active floating word (-1.0 DIP micro-float!)
        bool hasActiveSlice = (wordRight - wordLeft) > 0.2f;
        _activeWordContainer.IsVisible = hasActiveSlice;
        if (hasActiveSlice)
        {
            _activeWordContainer.Offset = new Vector3(0f, sweep.ActiveWordFloatOffsetYPx, 0f);

            _activeSungClip!.LeftInset = wordLeft;
            _activeSungClip.RightInset = Math.Max(0f, surfW - wordSweep);

            _activeUnsungClip!.LeftInset = wordSweep;
            _activeUnsungClip.RightInset = Math.Max(0f, surfW - wordRight);
        }

        // Slice 3: [wordRight .. surfW] Future unsung syllables (stationary Y = 0)
        _futureUnsungVisual.IsVisible = (surfW - wordRight) > 0.2f;
        _futureUnsungClip!.LeftInset = wordRight;
        _futureUnsungClip.RightInset = 0f;

        // Optional secondary line (Translation / Romanization / Next line)
        if (layout.IsTwoLine && !string.IsNullOrWhiteSpace(measured.SecondaryText) && _secondaryLineSurface is not null)
        {
            _secondaryLineVisual!.IsVisible = true;
            _secondaryLineVisual.Size = new Vector2(_secSurfW, _secSurfH);
            float secX = (float)Math.Floor((vp.Width - measured.SecondaryWidthPx) * 0.5f) - padPx;
            float secY = primaryTopY + measured.PrimaryHeightPx + 2f;
            _secondaryLineVisual.Offset = new Vector3(Math.Max(-padPx, secX), secY, 0f);
        }
        else if (_secondaryLineVisual is not null)
        {
            _secondaryLineVisual.IsVisible = false;
        }
    }

    private void UpdateSpectrumVisuals(
        OverlayScene scene,
        IslandLayoutMetrics layout,
        SpectrumFrame frame,
        double nowMs,
        float islandLeftCanvas,
        float islandTopCanvas)
    {
        if (_spectrumContainer is null || _spectrumBarBrush is null) return;

        RectPx specBox = layout.SpectrumCanvasPx;
        AppearanceSettings app = scene.Settings.Appearance;
        if (!app.ShowSpectrum || specBox.Width <= 0 || specBox.Height <= 0)
        {
            _spectrumContainer.IsVisible = false;
            return;
        }

        _spectrumContainer.IsVisible = true;
        _spectrumContainer.Offset = new Vector3(specBox.Left - islandLeftCanvas, specBox.Top - islandTopCanvas, 0f);
        _spectrumContainer.Size = new Vector2(specBox.Width, specBox.Height);

        uint targetArgb = CoverArtPaletteExtractor.ResolveSpectrumColorArgb(app, _extractedCoverAccentArgb);
        if (targetArgb != _activeSpectrumColorArgb)
        {
            _activeSpectrumColorArgb = targetArgb;
            byte a = (byte)(targetArgb >> 24);
            byte r = (byte)(targetArgb >> 16);
            byte g = (byte)(targetArgb >> 8);
            byte b = (byte)targetArgb;
            _spectrumBarBrush.Color = Windows.UI.Color.FromArgb(a, r, g, b);
        }

        int count = Math.Clamp(app.SpectrumBands, 3, 5);
        bool isPlaying = scene.Media.Clock.State == PlayState.Playing;
        Span<float> targetBands = stackalloc float[5];
        if (isPlaying)
        {
            if (count == 3)
            {
                // Center-symmetric 3-bar permutation: [B1, B0, B2]
                targetBands[0] = Math.Clamp(frame.B1, 0f, 1f);
                targetBands[1] = Math.Clamp(frame.B0, 0f, 1f);
                targetBands[2] = Math.Clamp(frame.B2, 0f, 1f);
            }
            else if (count == 4)
            {
                // Center-symmetric 4-bar permutation: [B2, B0, B1, B3]
                targetBands[0] = Math.Clamp(frame.B2, 0f, 1f);
                targetBands[1] = Math.Clamp(frame.B0, 0f, 1f);
                targetBands[2] = Math.Clamp(frame.B1, 0f, 1f);
                targetBands[3] = Math.Clamp(frame.B3, 0f, 1f);
            }
            else
            {
                // Center-symmetric 5-bar permutation: [B3, B1, B0, B2, B4]
                targetBands[0] = Math.Clamp(frame.B3, 0f, 1f);
                targetBands[1] = Math.Clamp(frame.B1, 0f, 1f);
                targetBands[2] = Math.Clamp(frame.B0, 0f, 1f);
                targetBands[3] = Math.Clamp(frame.B2, 0f, 1f);
                targetBands[4] = Math.Clamp(frame.B4, 0f, 1f);
            }
        }

        float dtMs = _lastSpectrumTickMs <= 0.0 ? 4.167f : (float)Math.Clamp(nowMs - _lastSpectrumTickMs, 0.5, 100.0);
        _lastSpectrumTickMs = nowMs;
        float attackAlpha = 1.0f - MathF.Exp(-dtMs / 20.0f);   // 20ms fast attack
        float releaseAlpha = 1.0f - MathF.Exp(-dtMs / 150.0f); // 150ms smooth release
        double u = layout.UserScale;
        double s = layout.DpiScale;
        int barW = Math.Max(2, IslandGeometryMath.SnapPx(2.0 * Math.Max(0.85, u), s));
        int barGap = Math.Max(2, IslandGeometryMath.SnapPx(2.0 * Math.Max(0.85, u), s));
        float minBarH = Math.Max(3f, (float)(3.0 * s));
        float maxBarH = Math.Max(minBarH + 2f, specBox.Height);

        for (int i = 0; i < 5; i++)
        {
            SpriteVisual? bar = _spectrumBars[i];
            CompositionRoundedRectangleGeometry? geom = _spectrumBarGeoms[i];
            if (bar is null || geom is null) continue;

            if (i >= count)
            {
                bar.IsVisible = false;
                continue;
            }

            bar.IsVisible = true;
            float tgt = targetBands[i];
            float cur = _smoothedBands[i];
            cur += (tgt - cur) * (tgt > cur ? attackAlpha : releaseAlpha);
            _smoothedBands[i] = cur;

            float h = minBarH + (maxBarH - minBarH) * cur;
            float x = i * (barW + barGap);
            float y = (specBox.Height - h) * 0.5f; // Center-symmetric origin!

            bar.Offset = new Vector3(x, y, 0f);
            bar.Size = new Vector2(barW, h);
            float r = barW * 0.5f;
            geom.Size = new Vector2(barW, h);
            geom.CornerRadius = new Vector2(r, r);
        }
    }

    private void EnsureLineSurfaces(int widthPx, int heightPx)
    {
        if (_unsungLineSurface is null || _sungLineSurface is null)
        {
            _unsungLineSurface = CompositionEffectsInterop.CreatePremultipliedSurface(_compGraphics!, widthPx, heightPx);
            _unsungLineBrush = _compositor!.CreateSurfaceBrush(_unsungLineSurface);
            _unsungLineBrush.Stretch = CompositionStretch.None;

            _sungLineSurface = CompositionEffectsInterop.CreatePremultipliedSurface(_compGraphics!, widthPx, heightPx);
            _sungLineBrush = _compositor!.CreateSurfaceBrush(_sungLineSurface);
            _sungLineBrush.Stretch = CompositionStretch.None;

            _pastSungVisual!.Brush = _sungLineBrush;
            _activeSungVisual!.Brush = _sungLineBrush;
            _activeUnsungVisual!.Brush = _unsungLineBrush;
            _futureUnsungVisual!.Brush = _unsungLineBrush;

            _lineSurfW = widthPx;
            _lineSurfH = heightPx;
        }
        else if (_lineSurfW != widthPx || _lineSurfH != heightPx)
        {
            CompositionEffectsInterop.ResizeDrawingSurface(_unsungLineSurface, widthPx, heightPx);
            CompositionEffectsInterop.ResizeDrawingSurface(_sungLineSurface, widthPx, heightPx);
            _lineSurfW = widthPx;
            _lineSurfH = heightPx;
        }
    }

    private void EnsureSecondarySurface(int widthPx, int heightPx)
    {
        if (_secondaryLineSurface is null)
        {
            _secondaryLineSurface = CompositionEffectsInterop.CreatePremultipliedSurface(_compGraphics!, widthPx, heightPx);
            _secondaryLineBrush = _compositor!.CreateSurfaceBrush(_secondaryLineSurface);
            _secondaryLineBrush.Stretch = CompositionStretch.None;
            _secondaryLineVisual!.Brush = _secondaryLineBrush;
            _secSurfW = widthPx;
            _secSurfH = heightPx;
        }
        else if (_secSurfW != widthPx || _secSurfH != heightPx)
        {
            CompositionEffectsInterop.ResizeDrawingSurface(_secondaryLineSurface, widthPx, heightPx);
            _secSurfW = widthPx;
            _secSurfH = heightPx;
        }
    }

    private void ConfigureGrayscaleText(ID2D1DeviceContext dc)
    {
        // Strictly enforce D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE for 4-subpixel RWBG WOLED crispness
        dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        if (_woledGrayscaleParams is not null)
        {
            dc.TextRenderingParams = _woledGrayscaleParams;
        }
    }

    private static unsafe void DrawBlurredBitmap(ID2D1DeviceContext dc, ID2D1Bitmap1 sourceBmp, float blurSigma)
    {
        using var blur = new ID2D1Effect(dc.CreateEffect(EffectGuids.GaussianBlur));
        blur.SetInput(0, sourceBmp, invalidate: true);
        blur.SetValue((uint)GaussianBlurProperties.StandardDeviation, PropertyType.Float, &blurSigma, sizeof(float));
        using ID2D1Image blurredImg = blur.Output;
        dc.DrawImage(blurredImg, Vector2.Zero, null, Vortice.Direct2D1.InterpolationMode.Linear, CompositeMode.SourceOver);
    }

    private static ID3D11Device CreateResilientD3D11Device()
    {
        try
        {
            return D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport);
        }
        catch
        {
            return D3D11.D3D11CreateDevice(DriverType.Warp, DeviceCreationFlags.BgraSupport);
        }
    }

    private static string ResolveFontFamily(string configured)
    {
        return string.IsNullOrWhiteSpace(configured) ? "Segoe UI Variable Text" : configured.Trim();
    }

    private static float LerpSnap(float current, float target, float factor)
    {
        float diff = target - current;
        if (MathF.Abs(diff) < 0.25f) return target;
        return current + diff * factor;
    }

    public void Dispose()
    {
        for (int i = 0; i < 5; i++)
        {
            _spectrumBarGeoms[i]?.Dispose();
            _spectrumBarGeoms[i] = null;
            _spectrumBars[i]?.Dispose();
            _spectrumBars[i] = null;
        }
        _spectrumBarBrush?.Dispose();
        _spectrumBarBrush = null;
        _spectrumContainer?.Dispose();
        _spectrumContainer = null;

        _secondaryLineBrush?.Dispose();
        _secondaryLineBrush = null;
        _secondaryLineSurface?.Dispose();
        _secondaryLineSurface = null;
        _secondaryLineVisual?.Dispose();
        _secondaryLineVisual = null;

        _sungLineBrush?.Dispose();
        _sungLineBrush = null;
        _sungLineSurface?.Dispose();
        _sungLineSurface = null;
        _unsungLineBrush?.Dispose();
        _unsungLineBrush = null;
        _unsungLineSurface?.Dispose();
        _unsungLineSurface = null;

        _futureUnsungClip?.Dispose();
        _futureUnsungClip = null;
        _futureUnsungVisual?.Dispose();
        _futureUnsungVisual = null;
        _activeSungClip?.Dispose();
        _activeSungClip = null;
        _activeSungVisual?.Dispose();
        _activeSungVisual = null;
        _activeUnsungClip?.Dispose();
        _activeUnsungClip = null;
        _activeUnsungVisual?.Dispose();
        _activeUnsungVisual = null;
        _activeWordContainer?.Dispose();
        _activeWordContainer = null;
        _pastSungClip?.Dispose();
        _pastSungClip = null;
        _pastSungVisual?.Dispose();
        _pastSungVisual = null;
        _lyricPanContainer?.Dispose();
        _lyricPanContainer = null;
        _lyricViewportClip?.Dispose();
        _lyricViewportClip = null;
        _lyricViewportVisual?.Dispose();
        _lyricViewportVisual = null;

        _coverBrush?.Dispose();
        _coverBrush = null;
        _coverSurface?.Dispose();
        _coverSurface = null;
        _coverVisual?.Dispose();
        _coverVisual = null;

        _chromeNineGridBrush?.Dispose();
        _chromeNineGridBrush = null;
        _chromeBrush?.Dispose();
        _chromeBrush = null;
        _chromeSurface?.Dispose();
        _chromeSurface = null;
        _chromeVisual?.Dispose();
        _chromeVisual = null;

        _glassBrushBundle?.Dispose();
        _glassBrushBundle = null;
        _glassGeometricClip?.Dispose();
        _glassGeometricClip = null;
        _glassRoundedGeom?.Dispose();
        _glassRoundedGeom = null;
        _glassBackdropVisual?.Dispose();
        _glassBackdropVisual = null;
        _glassBottomClip?.Dispose();
        _glassBottomClip = null;
        _glassClipContainer?.Dispose();
        _glassClipContainer = null;

        _islandMotionVisual?.Dispose();
        _islandMotionVisual = null;

        _bezelReflectionBrush?.Dispose();
        _bezelReflectionBrush = null;
        _bezelReflectionSurface?.Dispose();
        _bezelReflectionSurface = null;
        _bezelReflectionVisual?.Dispose();
        _bezelReflectionVisual = null;

        _rootClip?.Dispose();
        _rootClip = null;
        _rootVisual?.Dispose();
        _rootVisual = null;

        _compGraphics?.Dispose();
        _compGraphics = null;
        _windowTarget?.Dispose();
        _windowTarget = null;
        _compositor?.Dispose();
        _compositor = null;

        _wicFactory?.Dispose();
        _wicFactory = null;
        _woledGrayscaleParams?.Dispose();
        _woledGrayscaleParams = null;
        _dwriteFactory?.Dispose();
        _dwriteFactory = null;

        _offscreenDc?.Dispose();
        _offscreenDc = null;
        _d2dDevice?.Dispose();
        _d2dDevice = null;
        _d2dFactory?.Dispose();
        _d2dFactory = null;
        _dxgiDevice?.Dispose();
        _dxgiDevice = null;
        _d3dDevice?.Dispose();
        _d3dDevice = null;

        _hasInitializedDimensions = false;
        _isMotionSettling = false;
        _lastRenderFrameMs = 0.0;
        _lastSpectrumTickMs = 0.0;
        _activeSpectrumColorArgb = 0;
        _activeGlassTintArgb = 0;
        _activeBlurSigmaPx = 0f;
        _lineSurfOriginXPx = 0;
        _cachedMeasuredLine = null;
        _cachedSourceLine = null;
        _cachedLyricKey = default;
        _cachedChromeKey = default;
        _coverSurfSize = 0;
        _cachedCoverHash = null;
        _coverSurfaceDirty = true;
        _decodedCover = null;
        _extractedCoverAccentArgb = null;
    }
}
