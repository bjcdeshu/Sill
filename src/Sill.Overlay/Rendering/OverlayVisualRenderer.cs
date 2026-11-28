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
/// DirectComposition + Direct2D1 + DirectWrite RWBG WOLED 240Hz See-Through Liquid Glass renderer supporting
/// Dual-Theme (Dark &amp; Light) island optics, Two-Stage Localized Glyph Micro-Scrim / Frost Halo,
/// Bottom dock, Top dock, and Unified Ctrl Skip+Drag Floating Pill silhouettes.
/// </summary>
public sealed class OverlayVisualRenderer : IDisposable
{
    private static readonly Guid CLSID_D2D1Morphology = new("EAE6C40D-626A-4C2D-BFCB-391001ABE202");

    private ID3D11Device? _d3dDevice;
    private IDXGIDevice? _dxgiDevice;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _offscreenDc;
    private IDWriteFactory? _dwriteFactory;
    private IDWriteRenderingParams? _woledDarkParams;
    private IDWriteRenderingParams? _woledLightParams;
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

    // Shaped live HostBackdrop / ColorBrush glass layer
    private ContainerVisual? _glassClipContainer;
    private InsetClip? _glassBottomClip;
    private SpriteVisual? _glassBackdropVisual;
    private CompositionRoundedRectangleGeometry? _glassRoundedGeom;
    private CompositionGeometricClip? _glassGeometricClip;
    private CompositionEffectsInterop.LiquidGlassBrushBundle? _glassBrushBundle;
    private uint _activeGlassTintArgb;
    private bool _activeTransparencyAllowed = true;
    private bool _activeGlassBlurEnabled = true;

    // Chrome rim + grounding shade + contact/floating shadow + transport bar layer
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
    private float _coverSurfRadiusPx;
    private bool _coverSurfIsLight;
    private string? _cachedCoverToken;
    private string? _lastRenderedCoverHash;
    private bool _coverSurfaceDirty = true;
    private CoverArtPaletteExtractor.DecodedArtworkResult? _decodedCover;
    private uint? _extractedDarkCoverAccentArgb;
    private uint? _extractedLightCoverAccentArgb;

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
    private int _lineSurfPadPx = 12;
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
    private IslandDockMode _lastRenderedDockMode = IslandDockMode.Bottom;
    private bool _isMotionSettling;

    public bool IsInitialized => _compositor is not null && _windowTarget is not null;
    public bool HasLiveHostBackdrop => _glassBrushBundle?.HasLiveHostBackdrop ?? false;
    public string? LastBackdropDiagnostic => _glassBrushBundle?.DiagnosticError;
    public string? LastRenderedCoverHash => System.Threading.Volatile.Read(ref _lastRenderedCoverHash);
    public uint ActiveSpectrumColorArgb => _activeSpectrumColorArgb;
    public MeasuredLyricLine? CurrentMeasuredLine => _cachedMeasuredLine;
    public bool IsMotionSettling => _isMotionSettling;
    public int CurrentLineSurfacePaddingPx => _lineSurfPadPx;
    public float CurrentSmoothedWidthPx => _hasInitializedDimensions ? _smoothedIslandWidthPx : 0f;
    public float CurrentSmoothedHeightPx => _hasInitializedDimensions ? _smoothedIslandHeightPx : 0f;
    public float CurrentSmoothedPanOffsetPx => _hasInitializedDimensions ? _smoothedPanOffsetPx : 0f;

    public (RectPx ScreenRect, float TopRadiusPx, float BottomRadiusPx) ResolveRenderedScreenSilhouette(IslandLayoutMetrics layout)
    {
        IslandBoxPx targetBox = layout.IslandCanvasPx;
        if (!_hasInitializedDimensions)
        {
            return (layout.IslandScreenPx, targetBox.TopRadiusPx, targetBox.BottomRadiusPx);
        }

        float animW = Math.Max(64f, _smoothedIslandWidthPx);
        float animH = Math.Max(20f, _smoothedIslandHeightPx);
        float animLeft = layout.HorizontalAnchor switch
        {
            HorizontalGrowthAnchor.Left => targetBox.Left,
            HorizontalGrowthAnchor.Right => targetBox.Right - animW,
            _ => targetBox.CenterX - animW * 0.5f
        };
        float animTop = layout.VerticalAnchor == VerticalGrowthAnchor.Top
            ? targetBox.Top
            : targetBox.Bottom - animH;

        int sl = layout.CanvasScreenPx.Left + (int)Math.Round(animLeft);
        int st = layout.CanvasScreenPx.Top + (int)Math.Round(animTop);
        int sr = layout.CanvasScreenPx.Left + (int)Math.Round(animLeft + animW);
        int sb = layout.CanvasScreenPx.Top + (int)Math.Round(animTop + animH);

        float rt;
        float rb;
        if (targetBox.HasOpenBottomRim)
        {
            rt = Math.Min(targetBox.TopRadiusPx, Math.Min(animH, animW * 0.5f));
            rb = 0f;
        }
        else if (targetBox.HasOpenTopRim)
        {
            rt = 0f;
            rb = Math.Min(targetBox.BottomRadiusPx, Math.Min(animH, animW * 0.5f));
        }
        else
        {
            rt = Math.Min(Math.Max(targetBox.TopRadiusPx, targetBox.BottomRadiusPx), Math.Min(animH * 0.5f, animW * 0.5f));
            rb = rt;
        }

        return (new RectPx(sl, st, Math.Max(sl + 16, sr), Math.Max(st + 16, sb)), rt, rb);
    }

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
        bool IsLight,
        uint PrimaryArgb,
        uint UnsungArgb,
        uint SecondaryArgb,
        bool WordShine,
        int ScrimBucket,
        int PadPx,
        int SurfaceOriginXPx);

    private readonly record struct ChromeCacheKey(
        int WidthPx,
        int HeightPx,
        IslandDockMode DockMode,
        GlassShape Shape,
        VerticalGrowthAnchor VerticalAnchor,
        bool IsLight,
        bool GlassBlurEnabled,
        byte GlassTintAlpha,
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
        // RWBG WOLED protection: clearTypeLevel = 0.0f, PixelGeometry.Flat, RenderingMode.NaturalSymmetric,
        // plus IDWriteFactory1 grayscaleEnhancedContrast (0.10f Dark / 0.35f Light) so Grayscale ink strokes stay razor-sharp!
        _woledDarkParams = CreateWoledRenderingParams(_dwriteFactory, contrast: 0.10f);
        _woledLightParams = CreateWoledRenderingParams(_dwriteFactory, contrast: 0.35f);

        _wicFactory = new IWICImagingFactory();

        _compositor = new Compositor();
        _windowTarget = CompositionEffectsInterop.BindDesktopWindowTarget(_compositor, visualHwnd, isTopmost: true);
        _compGraphics = CompositionEffectsInterop.CreateCompositionGraphicsDevice(_compositor, _d2dDevice);

        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(canvasWidthPx, canvasHeightPx);
        _rootClip = _compositor.CreateInsetClip(0f, 0f, 0f, 0f);
        _rootVisual.Clip = _rootClip;
        _windowTarget.Root = _rootVisual;

        // Bezel reflection line (MicroGapPill Candidate B at bottom Y = CH - 1 or top Y = 0)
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

        // Chrome surface (hairline rim + grounding shade + contact/floating shadow + transport header)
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
        _spectrumBarBrush = _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(217, 228, 230, 236));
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
        bool isLight = SillTheme.IsLight(app, scene.Environment, ThemeSurface.Island);
        uint resolvedTintArgb = IslandGeometryMath.ResolveEffectiveGlassTintArgb(app, isLight);
        IslandTextColors textColors = SillTheme.ResolveIslandTextColors(app, isLight);

        double u = Math.Clamp(app.ScalePercent, 50, 200) / 100.0;
        float fontPx = Math.Max(11.0f, (float)(app.BaseFontSizeDip * u * dpiScale));
        float secFontPx = Math.Max(9.5f, fontPx * 0.80f);
        string fontFamily = ResolveFontFamily(app.FontFamily);
        int clampedWeight = Math.Clamp(app.FontWeight, 300, 700);

        // v0.3.0 Localized Two-Stage Glyph Micro-Scrim / Frost Halo:
        // Black (0,0,0) on Dark glass; Pure Frost White (1,1,1) on Light glass; skipped on >= 98% solid glass.
        byte glassAlpha = (byte)(resolvedTintArgb >> 24);
        float t = glassAlpha / 255.0f;
        bool skipScrim = t >= 0.98f && app.GlassBlurEnabled;
        float unblurredBoost = app.GlassBlurEnabled ? 0.0f : 0.10f;

        int rc = Math.Clamp((int)Math.Round(0.055f * fontPx), 1, 3);
        float sigmaTight = Math.Max(0.8f, 0.045f * fontPx);
        float sigmaSoft = Math.Clamp(0.22f * fontPx, 3.0f, 6.5f);
        float aTight = skipScrim ? 0.0f : Math.Clamp(0.68f - 0.58f * t + unblurredBoost, 0.14f, 0.76f);
        float aSoft = skipScrim ? 0.0f : Math.Clamp(0.32f - 0.28f * t + unblurredBoost, 0.06f, 0.42f);
        int padPx = Math.Clamp((int)Math.Ceiling(2.5f * sigmaSoft) + rc + 2, 8, 22);
        int scrimBucket = skipScrim ? 0 : Math.Max(1, (int)Math.Round(aTight * 25.0f));

        int maxHwWidth = Math.Clamp((int)_offscreenDc.MaximumBitmapSize, 4096, 16384);

        var probeKey = new LyricSurfaceCacheKey(
            PrimaryText: lineSel.PrimaryText,
            SecondaryText: lineSel.SecondaryText ?? string.Empty,
            FontFamily: fontFamily,
            FontSizeMilliPx: (int)Math.Round(fontPx * 1000f),
            FontWeight: clampedWeight,
            IsLight: isLight,
            PrimaryArgb: textColors.SungArgb,
            UnsungArgb: textColors.UnsungArgb,
            SecondaryArgb: textColors.SecondaryArgb,
            WordShine: app.KaraokeWordShine,
            ScrimBucket: scrimBucket,
            PadPx: padPx,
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

        if (_cachedMeasuredLine is not null && key == _cachedLyricKey && _unsungLineSurface is not null && _sungLineSurface is not null)
        {
            _lineSurfPadPx = padPx;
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
        float scrimChannel = isLight ? 1.0f : 0.0f;

        var targetProps = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            BitmapOptions.Target);

        ID2D1Bitmap1? bakedScrimBmp = null;
        ID2D1Bitmap1? shineSourceBmp = null;

        try
        {
            if (!skipScrim)
            {
                using ID2D1Bitmap1 scratchBmp = _offscreenDc.CreateBitmap(new SizeI(surfW, surfH), IntPtr.Zero, 0, targetProps);
                bakedScrimBmp = _offscreenDc.CreateBitmap(new SizeI(surfW, surfH), IntPtr.Zero, 0, targetProps);

                // Stage A: Soft Ambient Halo (GaussianBlur sigmaSoft at opacity aSoft)
                RenderTextMaskToOffscreenBitmap(
                    scratchBmp,
                    primaryLayout,
                    new Vector2(drawOffsetX, padPx),
                    new Color4(scrimChannel, scrimChannel, scrimChannel, aSoft),
                    isLight);

                _offscreenDc.Target = bakedScrimBmp;
                try
                {
                    _offscreenDc.BeginDraw();
                    _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
                    DrawBlurredBitmap(_offscreenDc, scratchBmp, sigmaSoft);
                    _offscreenDc.EndDraw();
                }
                finally
                {
                    _offscreenDc.Target = null;
                }

                // Stage B: Tight Dilated Contour (Morphology Dilate r_c -> GaussianBlur sigmaTight at opacity aTight)
                RenderTextMaskToOffscreenBitmap(
                    scratchBmp,
                    primaryLayout,
                    new Vector2(drawOffsetX, padPx),
                    new Color4(scrimChannel, scrimChannel, scrimChannel, aTight),
                    isLight);

                _offscreenDc.Target = bakedScrimBmp;
                try
                {
                    _offscreenDc.BeginDraw();
                    DrawDilatedBlurredBitmap(_offscreenDc, scratchBmp, rc, sigmaTight);
                    _offscreenDc.EndDraw();
                }
                finally
                {
                    _offscreenDc.Target = null;
                }
            }

            if (app.KaraokeWordShine)
            {
                shineSourceBmp = _offscreenDc.CreateBitmap(new SizeI(surfW, surfH), IntPtr.Zero, 0, targetProps);
                Color4 glowColor = isLight
                    ? new Color4(1.0f, 1.0f, 1.0f, 0.18f)
                    : new Color4(0.95f, 0.95f, 0.97f, 0.22f);
                RenderTextMaskToOffscreenBitmap(
                    shineSourceBmp,
                    primaryLayout,
                    new Vector2(drawOffsetX, padPx),
                    glowColor,
                    isLight);
            }

            Rect fullBmpRect = new(0f, 0f, surfW, surfH);

            // Surface 1: Localized two-stage glyph scrim/halo + unsung text
            Color4 unsungColor = IslandGeometryMath.ArgbToColor4(textColors.UnsungArgb, clampWoledPeak: !isLight);
            CompositionEffectsInterop.DrawOnSurface(_unsungLineSurface!, surfW, surfH, (dc, _) =>
            {
                ConfigureGrayscaleText(dc, isLight);
                if (bakedScrimBmp is not null)
                {
                    dc.DrawBitmap(bakedScrimBmp, fullBmpRect, 1.0f, Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, fullBmpRect);
                }
                using ID2D1SolidColorBrush unsungBrush = dc.CreateSolidColorBrush(unsungColor);
                dc.DrawTextLayout(new Vector2(drawOffsetX, padPx), primaryLayout, unsungBrush, DrawTextOptions.None);
            });

            // Surface 2: Localized two-stage glyph scrim/halo + optional word shine + sung text
            Color4 sungColor = IslandGeometryMath.ArgbToColor4(textColors.SungArgb, clampWoledPeak: !isLight);
            CompositionEffectsInterop.DrawOnSurface(_sungLineSurface!, surfW, surfH, (dc, _) =>
            {
                ConfigureGrayscaleText(dc, isLight);
                if (bakedScrimBmp is not null)
                {
                    dc.DrawBitmap(bakedScrimBmp, fullBmpRect, 1.0f, Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, fullBmpRect);
                }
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
            bakedScrimBmp?.Dispose();
        }

        if (!string.IsNullOrWhiteSpace(measured.SecondaryText))
        {
            int secW = Math.Clamp((int)Math.Ceiling(measured.SecondaryWidthPx) + padPx * 2, 16, 4096);
            int secH = Math.Clamp((int)Math.Ceiling(measured.SecondaryHeightPx) + padPx * 2, 16, 256);
            EnsureSecondarySurface(secW, secH);

            using IDWriteTextLayout secLayout = _dwriteFactory.CreateTextLayout(
                measured.SecondaryText,
                secondaryFormat,
                secW,
                secH);
            secLayout.WordWrapping = WordWrapping.NoWrap;

            ID2D1Bitmap1? secScrimSourceBmp = null;
            try
            {
                if (!skipScrim)
                {
                    secScrimSourceBmp = _offscreenDc.CreateBitmap(new SizeI(secW, secH), IntPtr.Zero, 0, targetProps);
                    float secTightAlpha = Math.Clamp(0.80f * aTight, 0.10f, 0.65f);
                    RenderTextMaskToOffscreenBitmap(
                        secScrimSourceBmp,
                        secLayout,
                        new Vector2(padPx, padPx),
                        new Color4(scrimChannel, scrimChannel, scrimChannel, secTightAlpha),
                        isLight);
                }

                float secSigmaTight = Math.Max(0.8f, 0.045f * secFontPx);
                Color4 secColor = IslandGeometryMath.ArgbToColor4(textColors.SecondaryArgb, clampWoledPeak: !isLight);
                CompositionEffectsInterop.DrawOnSurface(_secondaryLineSurface!, secW, secH, (dc, _) =>
                {
                    ConfigureGrayscaleText(dc, isLight);
                    if (secScrimSourceBmp is not null)
                    {
                        DrawDilatedBlurredBitmap(dc, secScrimSourceBmp, dilateRadiusPx: 1, blurSigma: secSigmaTight);
                    }
                    using ID2D1SolidColorBrush secBrush = dc.CreateSolidColorBrush(secColor);
                    dc.DrawTextLayout(new Vector2(padPx, padPx), secLayout, secBrush, DrawTextOptions.None);
                });
            }
            finally
            {
                secScrimSourceBmp?.Dispose();
            }
        }

        _lineSurfPadPx = padPx;
        _lineSurfOriginXPx = desiredOriginX;
        _cachedLyricKey = key;
        _cachedSourceLine = lineSel.Line;
        _cachedMeasuredLine = measured;
        return measured;
    }

    private void RenderTextMaskToOffscreenBitmap(
        ID2D1Bitmap1 targetBmp,
        IDWriteTextLayout textLayout,
        Vector2 origin,
        Color4 color,
        bool isLight)
    {
        _offscreenDc!.Target = targetBmp;
        try
        {
            _offscreenDc.BeginDraw();
            _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
            ConfigureGrayscaleText(_offscreenDc, isLight);
            using ID2D1SolidColorBrush brush = _offscreenDc.CreateSolidColorBrush(color);
            _offscreenDc.DrawTextLayout(origin, textLayout, brush, DrawTextOptions.None);
            _offscreenDc.EndDraw();
        }
        finally
        {
            _offscreenDc.Target = null;
        }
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
        bool isVisible,
        bool snapImmediately = false)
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
        bool isLight = SillTheme.IsLight(app, scene.Environment, ThemeSurface.Island);
        IslandBoxPx targetBox = layout.IslandCanvasPx;

        bool dockModeChanged = _hasInitializedDimensions && _lastRenderedDockMode != layout.DockMode;
        _lastRenderedDockMode = layout.DockMode;

        // Frame-rate-independent 240Hz QPC exponential spring interpolation on width/height & horizontal pan
        if (!_hasInitializedDimensions || snapImmediately || dockModeChanged)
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

        // Anchor-locked spring expansion: Left grows rightward, Right grows leftward, Center grows symmetrically;
        // Top expands downward, Bottom expands upward!
        float animLeft = layout.HorizontalAnchor switch
        {
            HorizontalGrowthAnchor.Left => targetBox.Left,
            HorizontalGrowthAnchor.Right => targetBox.Right - animW,
            _ => targetBox.CenterX - animW * 0.5f
        };

        float animTop = layout.VerticalAnchor == VerticalGrowthAnchor.Top
            ? targetBox.Top
            : targetBox.Bottom - animH;

        float pivotX = layout.HorizontalAnchor switch
        {
            HorizontalGrowthAnchor.Left => 0f,
            HorizontalGrowthAnchor.Right => animW,
            _ => animW * 0.5f
        };
        float pivotY = layout.VerticalAnchor == VerticalGrowthAnchor.Top ? 0f : animH;

        // Pause dim factor (8s paused -> 55% opacity for WOLED protection)
        float dimFactor = scene.DimmedPaused ? 0.55f : 1.0f;
        float effectiveOpacity = Math.Clamp(vanishSample.Opacity * dimFactor, 0f, 1f);

        _islandMotionVisual.Size = new Vector2(animW, animH);
        _islandMotionVisual.Offset = new Vector3(animLeft, animTop + vanishSample.TranslateYPx, 0f);
        _islandMotionVisual.CenterPoint = new Vector3(pivotX, pivotY, 0f);
        _islandMotionVisual.Scale = new Vector3(vanishSample.Scale, vanishSample.Scale, 1f);
        _islandMotionVisual.Opacity = effectiveOpacity;

        // 1. Update Single-Blur See-Through Liquid Glass Backdrop & Antialiased Geometric Clip
        uint desiredTint = IslandGeometryMath.ResolveEffectiveGlassTintArgb(app, isLight);
        bool transparencyAllowed = scene.Environment.TransparencyEffectsAllowed;
        EnsureGlassBackdropBrush(
            desiredTint,
            transparencyAllowed,
            app.GlassBlurEnabled);

        _glassClipContainer!.Size = new Vector2(animW, animH);
        _glassBackdropVisual!.Size = new Vector2(animW, animH);

        if (targetBox.HasOpenBottomRim)
        {
            // FlushBottomTab: push bottom rounded corners below _glassBottomClip [0..animH] -> sharp 90° bottom!
            float rt = Math.Min(targetBox.TopRadiusPx, Math.Min(animH, animW * 0.5f));
            _glassRoundedGeom!.Offset = Vector2.Zero;
            _glassRoundedGeom.Size = new Vector2(animW, animH + rt * 2f + 4f);
            _glassRoundedGeom.CornerRadius = new Vector2(rt, rt);
        }
        else if (targetBox.HasOpenTopRim)
        {
            // FlushTopTab: push top rounded corners above _glassBottomClip [0..animH] -> sharp 90° top & rounded bottom rb!
            float rb = Math.Min(targetBox.BottomRadiusPx, Math.Min(animH, animW * 0.5f));
            float extra = rb * 2f + 4f;
            _glassRoundedGeom!.Offset = new Vector2(0f, -extra);
            _glassRoundedGeom.Size = new Vector2(animW, animH + extra);
            _glassRoundedGeom.CornerRadius = new Vector2(rb, rb);
        }
        else
        {
            // MicroGapPill / Floating Pill: full 4-corner capsule / 16 DIP expanded rounded rect
            float r = Math.Min(Math.Max(targetBox.TopRadiusPx, targetBox.BottomRadiusPx), Math.Min(animH * 0.5f, animW * 0.5f));
            _glassRoundedGeom!.Offset = Vector2.Zero;
            _glassRoundedGeom.Size = new Vector2(animW, animH);
            _glassRoundedGeom.CornerRadius = new Vector2(r, r);
        }

        // 2. Update Dual-Theme Chrome Surface (specular rim + inner refraction / exterior contact + sheen + grounding shade + transport)
        int settledW = (int)Math.Round(targetBox.Width);
        int settledH = (int)Math.Round(targetBox.Height);
        UpdateChromeAndBezelSurfaces(
            scene,
            layout,
            isLight,
            desiredTint,
            settledW,
            settledH,
            vanishSample.RimBoostMultiplier,
            hoveredButton,
            pressedButton,
            effectiveOpacity);

        // 3. Update Cover Art Squircle (instant repaint on IdentityHash or Light/Dark theme change!)
        UpdateCoverArtVisual(scene.Media.Cover, layout, isLight, animLeft, animTop);

        // 4. Update 240Hz 3-Slice Karaoke Lyric Visuals
        UpdateKaraokeVisuals(scene, layout, measuredLine, sweep, _smoothedPanOffsetPx, animLeft, animTop);

        // 5. Update 5-Bar Cover-Tinted Symmetric Audio Spectrum
        UpdateSpectrumVisuals(scene, layout, isLight, latestSpectrum, nowMs, animLeft, animTop);

        // Publish LastRenderedCoverHash strictly AFTER both cover squircle & spectrum accent brush have updated!
        System.Threading.Volatile.Write(ref _lastRenderedCoverHash, scene.Media.Cover?.IdentityHash);
    }

    private void EnsureGlassBackdropBrush(
        uint tintArgb,
        bool transparencyAllowed,
        bool glassBlurEnabled)
    {
        if (_compositor is null || _glassBackdropVisual is null) return;

        if (_glassBrushBundle is not null
            && _activeGlassTintArgb == tintArgb
            && _activeTransparencyAllowed == transparencyAllowed
            && _activeGlassBlurEnabled == glassBlurEnabled)
        {
            return;
        }

        if (_glassBrushBundle is not null
            && _activeTransparencyAllowed == transparencyAllowed
            && _activeGlassBlurEnabled == glassBlurEnabled
            && _glassBrushBundle.TryUpdateTint(tintArgb, transparencyAllowed, glassBlurEnabled, IslandGeometryMath.GlassSaturation))
        {
            _activeGlassTintArgb = tintArgb;
            return;
        }

        _glassBackdropVisual.Brush = null;
        _glassBrushBundle?.Dispose();
        _glassBrushBundle = CompositionEffectsInterop.CreateLiquidGlassBrush(
            _compositor,
            tintArgb,
            transparencyAllowed,
            glassBlurEnabled,
            IslandGeometryMath.GlassSaturation);
        _glassBackdropVisual.Brush = _glassBrushBundle.Brush;
        _activeGlassTintArgb = tintArgb;
        _activeTransparencyAllowed = transparencyAllowed;
        _activeGlassBlurEnabled = glassBlurEnabled;
    }

    private void UpdateChromeAndBezelSurfaces(
        OverlayScene scene,
        IslandLayoutMetrics layout,
        bool isLight,
        uint resolvedTintArgb,
        int widthPx,
        int heightPx,
        float rimBoost,
        TransportButtonKind hoveredButton,
        TransportButtonKind pressedButton,
        float islandOpacity)
    {
        if (_compositor is null || _compGraphics is null || _d2dFactory is null || _dwriteFactory is null) return;

        AppearanceSettings app = scene.Settings.Appearance;
        IslandBoxPx targetBox = layout.IslandCanvasPx;
        bool isPill = !targetBox.HasOpenBottomRim && !targetBox.HasOpenTopRim;
        int padShadow = layout.DockMode == IslandDockMode.Floating ? 8 : (isPill ? 6 : 4);
        byte tintAlpha = (byte)(resolvedTintArgb >> 24);
        float t = tintAlpha / 255.0f;
        float p = app.GlassBlurEnabled ? 1.0f : Math.Clamp(t / 0.43f, 0.0f, 1.0f);
        bool invisibleBackdrop = !app.GlassBlurEnabled && tintAlpha == 0 && !layout.IsExpanded;

        if (invisibleBackdrop)
        {
            if (_chromeVisual is not null) _chromeVisual.IsVisible = false;
            if (_bezelReflectionVisual is not null) _bezelReflectionVisual.IsVisible = false;
            return;
        }

        _chromeVisual!.IsVisible = true;
        string title = scene.Media.Track?.Title ?? string.Empty;
        string artist = scene.Media.Track?.PrimaryArtist ?? string.Empty;
        int bezelW = targetBox.BezelReflectionWidthPx;

        var key = new ChromeCacheKey(
            WidthPx: widthPx,
            HeightPx: heightPx,
            DockMode: layout.DockMode,
            Shape: app.Shape,
            VerticalAnchor: layout.VerticalAnchor,
            IsLight: isLight,
            GlassBlurEnabled: app.GlassBlurEnabled,
            GlassTintAlpha: tintAlpha,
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
            int surfW = Math.Max(32, widthPx + padShadow * 2);
            int surfH = Math.Max(24, heightPx + padShadow * 2);

            if (_chromeSurface is null)
            {
                _chromeSurface = CompositionEffectsInterop.CreatePremultipliedSurface(_compGraphics, surfW, surfH);
                _chromeBrush = _compositor.CreateSurfaceBrush(_chromeSurface);
                _chromeBrush.Stretch = CompositionStretch.Fill;
                _chromeNineGridBrush = _compositor.CreateNineGridBrush();
                _chromeNineGridBrush.Source = _chromeBrush;
                _chromeVisual.Brush = _chromeNineGridBrush;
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
                    _chromeNineGridBrush.SetInsets(0f, 0f, 0f, 0f);
                }
                else
                {
                    float maxR = Math.Max(targetBox.TopRadiusPx, targetBox.BottomRadiusPx);
                    float topFeature = targetBox.GroundingShadeAtTop
                        ? Math.Max(targetBox.TopRadiusPx, targetBox.GroundingShadeHeightPx)
                        : targetBox.TopRadiusPx;
                    float botFeature = !targetBox.GroundingShadeAtTop
                        ? Math.Max(targetBox.BottomRadiusPx, targetBox.GroundingShadeHeightPx)
                        : targetBox.BottomRadiusPx;

                    float insetX = MathF.Min(surfW * 0.45f, MathF.Ceiling(maxR + padShadow + 2f));
                    float insetTop = MathF.Min(surfH * 0.45f, MathF.Ceiling(topFeature + padShadow + 1f));
                    float insetBottom = MathF.Min(surfH * 0.45f, MathF.Ceiling(botFeature + padShadow + 1f));
                    _chromeNineGridBrush.SetInsets(insetX, insetTop, insetX, insetBottom);
                }
            }

            var localBox = new IslandBoxPx(
                Left: padShadow,
                Top: padShadow,
                Right: padShadow + widthPx,
                Bottom: padShadow + heightPx,
                TopRadiusPx: targetBox.TopRadiusPx,
                BottomRadiusPx: targetBox.BottomRadiusPx,
                HasOpenBottomRim: targetBox.HasOpenBottomRim,
                GroundingShadeHeightPx: targetBox.GroundingShadeHeightPx,
                BezelReflectionWidthPx: bezelW,
                BezelReflectionY: 0f,
                HasOpenTopRim: targetBox.HasOpenTopRim,
                GroundingShadeAtTop: targetBox.GroundingShadeAtTop);

            CompositionEffectsInterop.DrawOnSurface(_chromeSurface, surfW, surfH, (dc, _) =>
            {
                dc.AntialiasMode = AntialiasMode.PerPrimitive;
                ConfigureGrayscaleText(dc, isLight);

                using ID2D1PathGeometry fillGeom = Direct2DGeometryBuilder.CreateFillGeometry(_d2dFactory, in localBox);
                using ID2D1PathGeometry rimGeom = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(_d2dFactory, in localBox, insetPx: 0.5f);

                // 1. Pill Contact / Floating Outer Shadow (interior punched out cleanly so glass body stays 100% pure!)
                if (isPill && p > 0.02f)
                {
                    float rad = Math.Max(localBox.TopRadiusPx, localBox.BottomRadiusPx);
                    float shadowR = isLight ? (20f / 255f) : 0f;
                    float shadowG = isLight ? (24f / 255f) : 0f;
                    float shadowB = isLight ? (40f / 255f) : 0f;
                    float outerShadowAlpha = (isLight ? 0.08f : 0.14f) * p;
                    float contactShadowAlpha = (isLight ? 0.12f : 0.20f) * p;

                    if (layout.DockMode == IslandDockMode.Floating)
                    {
                        var outerShadow = new RoundedRectangle
                        {
                            Rect = new Rect(localBox.Left - 1.5f, localBox.Top + 2.5f, localBox.Width + 3f, localBox.Height + 2f),
                            RadiusX = rad + 1.5f,
                            RadiusY = rad + 1.5f
                        };
                        using ID2D1SolidColorBrush outerBrush = dc.CreateSolidColorBrush(new Color4(shadowR, shadowG, shadowB, outerShadowAlpha));
                        dc.FillRoundedRectangle(outerShadow, outerBrush);
                    }

                    var contactShadow = new RoundedRectangle
                    {
                        Rect = new Rect(localBox.Left + 1f, localBox.Top + 2f, localBox.Width - 2f, localBox.Height),
                        RadiusX = rad,
                        RadiusY = rad
                    };
                    using ID2D1SolidColorBrush shadowBrush = dc.CreateSolidColorBrush(new Color4(shadowR, shadowG, shadowB, contactShadowAlpha));
                    dc.FillRoundedRectangle(contactShadow, shadowBrush);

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

                // 2. Light Glass 0.5px-outside Exterior Contact Hairline rgba(20, 22, 28, 0.14 * p) so Light glass stays crisp over #FFFFFF windows!
                if (isLight && p > 0.02f)
                {
                    using ID2D1PathGeometry extGeom = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(_d2dFactory, in localBox, insetPx: -0.5f);
                    float extAlpha = 0.14f * p;
                    var extColor = new Color4(20f / 255f, 22f / 255f, 28f / 255f, extAlpha);
                    var extZero = new Color4(20f / 255f, 22f / 255f, 28f / 255f, 0f);

                    if (localBox.HasOpenBottomRim)
                    {
                        using ID2D1GradientStopCollection extStops = dc.CreateGradientStopCollection(new[]
                        {
                            new GradientStop { Position = 0.0f, Color = extColor },
                            new GradientStop { Position = 0.85f, Color = extColor },
                            new GradientStop { Position = 1.0f, Color = extZero }
                        });
                        using ID2D1LinearGradientBrush extGrad = dc.CreateLinearGradientBrush(
                            new LinearGradientBrushProperties
                            {
                                StartPoint = new Vector2(localBox.CenterX, localBox.Top - 0.5f),
                                EndPoint = new Vector2(localBox.CenterX, localBox.Bottom)
                            },
                            extStops);
                        dc.DrawGeometry(extGeom, extGrad, strokeWidth: 1.0f);
                    }
                    else if (localBox.HasOpenTopRim)
                    {
                        using ID2D1GradientStopCollection extStops = dc.CreateGradientStopCollection(new[]
                        {
                            new GradientStop { Position = 0.0f, Color = extZero },
                            new GradientStop { Position = 0.15f, Color = extColor },
                            new GradientStop { Position = 1.0f, Color = extColor }
                        });
                        using ID2D1LinearGradientBrush extGrad = dc.CreateLinearGradientBrush(
                            new LinearGradientBrushProperties
                            {
                                StartPoint = new Vector2(localBox.CenterX, localBox.Top),
                                EndPoint = new Vector2(localBox.CenterX, localBox.Bottom + 0.5f)
                            },
                            extStops);
                        dc.DrawGeometry(extGeom, extGrad, strokeWidth: 1.0f);
                    }
                    else
                    {
                        using ID2D1SolidColorBrush extBrush = dc.CreateSolidColorBrush(extColor);
                        dc.DrawGeometry(extGeom, extBrush, strokeWidth: 1.0f);
                    }
                }

                // 3. Top Specular Sheen (top 42% -> 0) + Subtle 8 DIP Bezel Grounding Shade + Optional Expanded Transport Bar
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
                    if (p > 0.02f)
                    {
                        float sheenAlpha = (isLight ? 0.10f : 0.040f) * p;
                        float sheenH = Math.Max(6f, localBox.Height * 0.42f);

                        if (localBox.HasOpenTopRim)
                        {
                            float sheenTop = localBox.Bottom - sheenH;
                            using ID2D1GradientStopCollection sheenStops = dc.CreateGradientStopCollection(new[]
                            {
                                new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, 0.0f) },
                                new GradientStop { Position = 1.0f, Color = new Color4(1f, 1f, 1f, sheenAlpha * 0.85f) }
                            });
                            using ID2D1LinearGradientBrush sheenBrush = dc.CreateLinearGradientBrush(
                                new LinearGradientBrushProperties
                                {
                                    StartPoint = new Vector2(localBox.CenterX, sheenTop),
                                    EndPoint = new Vector2(localBox.CenterX, localBox.Bottom)
                                },
                                sheenStops);
                            dc.FillRectangle(new Rect(localBox.Left, sheenTop, localBox.Width, sheenH), sheenBrush);
                        }
                        else
                        {
                            using ID2D1GradientStopCollection sheenStops = dc.CreateGradientStopCollection(new[]
                            {
                                new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, sheenAlpha) },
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
                        }

                        // 8 DIP subtle bezel grounding shade (0.10*p Dark / 0.04*p Light)
                        if (localBox.GroundingShadeHeightPx > 0.5f)
                        {
                            float shadeR = isLight ? (20f / 255f) : 0f;
                            float shadeG = isLight ? (24f / 255f) : 0f;
                            float shadeB = isLight ? (40f / 255f) : 0f;
                            float shadeAlpha = (isLight ? 0.04f : 0.10f) * p;
                            var shadeFull = new Color4(shadeR, shadeG, shadeB, shadeAlpha);
                            var shadeZero = new Color4(shadeR, shadeG, shadeB, 0f);

                            if (localBox.GroundingShadeAtTop)
                            {
                                float shadeBottom = localBox.Top + localBox.GroundingShadeHeightPx;
                                using ID2D1GradientStopCollection shadeStops = dc.CreateGradientStopCollection(new[]
                                {
                                    new GradientStop { Position = 0.0f, Color = shadeFull },
                                    new GradientStop { Position = 1.0f, Color = shadeZero }
                                });
                                using ID2D1LinearGradientBrush shadeBrush = dc.CreateLinearGradientBrush(
                                    new LinearGradientBrushProperties
                                    {
                                        StartPoint = new Vector2(localBox.CenterX, localBox.Top),
                                        EndPoint = new Vector2(localBox.CenterX, shadeBottom)
                                    },
                                    shadeStops);
                                dc.FillRectangle(new Rect(localBox.Left, localBox.Top, localBox.Width, localBox.GroundingShadeHeightPx), shadeBrush);
                            }
                            else
                            {
                                float shadeTop = localBox.Bottom - localBox.GroundingShadeHeightPx;
                                using ID2D1GradientStopCollection shadeStops = dc.CreateGradientStopCollection(new[]
                                {
                                    new GradientStop { Position = 0.0f, Color = shadeZero },
                                    new GradientStop { Position = 1.0f, Color = shadeFull }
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
                        }
                    }

                    if (layout.IsExpanded)
                    {
                        DrawTransportBarInLocalSpace(
                            dc,
                            layout,
                            isLight,
                            padShadow - targetBox.Left,
                            padShadow - targetBox.Top,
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

                // 4. Outer 0.5px-inset 1.0px Specular Hairline (#FFFFFF) + Dark 1.5px-inset Inner Refraction Line
                float baseRimTop = IslandGeometryMath.ComputeHairlineRimAlpha(app, isLight);
                float rimTop = Math.Clamp(baseRimTop * rimBoost, 0f, 0.95f);

                if (rimTop > 0.002f)
                {
                    if (localBox.HasOpenBottomRim)
                    {
                        using ID2D1GradientStopCollection rimStops = dc.CreateGradientStopCollection(new[]
                        {
                            new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, rimTop) },
                            new GradientStop { Position = 0.35f, Color = new Color4(1f, 1f, 1f, 0.62f * rimTop) },
                            new GradientStop { Position = 0.82f, Color = new Color4(1f, 1f, 1f, 0.40f * rimTop) },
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
                    else if (localBox.HasOpenTopRim)
                    {
                        using ID2D1GradientStopCollection rimStops = dc.CreateGradientStopCollection(new[]
                        {
                            new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, 0.0f) },
                            new GradientStop { Position = 0.18f, Color = new Color4(1f, 1f, 1f, 0.40f * rimTop) },
                            new GradientStop { Position = 0.65f, Color = new Color4(1f, 1f, 1f, 0.62f * rimTop) },
                            new GradientStop { Position = 1.0f, Color = new Color4(1f, 1f, 1f, rimTop) }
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
                        // Closed Pill (MicroGapPill & Floating): Top rimTop -> Bottom 0.45 * rimTop
                        using ID2D1GradientStopCollection pillStops = dc.CreateGradientStopCollection(new[]
                        {
                            new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, rimTop) },
                            new GradientStop { Position = 1.0f, Color = new Color4(1f, 1f, 1f, 0.45f * rimTop) }
                        });
                        using ID2D1LinearGradientBrush pillGrad = dc.CreateLinearGradientBrush(
                            new LinearGradientBrushProperties
                            {
                                StartPoint = new Vector2(localBox.CenterX, localBox.Top),
                                EndPoint = new Vector2(localBox.CenterX, localBox.Bottom)
                            },
                            pillStops);
                        dc.DrawGeometry(rimGeom, pillGrad, strokeWidth: 1.0f);
                    }

                    // Dark Glass 1.5px-inset 1px Inner Refraction Line (White 0.30 * rimTop -> 0 at 55% height)
                    if (!isLight && localBox.Width > 8f && localBox.Height > 8f)
                    {
                        using ID2D1PathGeometry innerGeom = Direct2DGeometryBuilder.CreateHairlineStrokeGeometry(_d2dFactory, in localBox, insetPx: 1.5f);
                        float innerPeak = 0.30f * rimTop;
                        GradientStop[] innerStopsArr = localBox.HasOpenTopRim
                            ? new[]
                            {
                                new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, 0.0f) },
                                new GradientStop { Position = 0.45f, Color = new Color4(1f, 1f, 1f, 0.0f) },
                                new GradientStop { Position = 1.0f, Color = new Color4(1f, 1f, 1f, innerPeak) }
                            }
                            : new[]
                            {
                                new GradientStop { Position = 0.0f, Color = new Color4(1f, 1f, 1f, innerPeak) },
                                new GradientStop { Position = 0.55f, Color = new Color4(1f, 1f, 1f, 0.0f) },
                                new GradientStop { Position = 1.0f, Color = new Color4(1f, 1f, 1f, 0.0f) }
                            };
                        using ID2D1GradientStopCollection innerStops = dc.CreateGradientStopCollection(innerStopsArr);
                        using ID2D1LinearGradientBrush innerGrad = dc.CreateLinearGradientBrush(
                            new LinearGradientBrushProperties
                            {
                                StartPoint = new Vector2(localBox.CenterX, localBox.Top),
                                EndPoint = new Vector2(localBox.CenterX, localBox.Bottom)
                            },
                            innerStops);
                        dc.DrawGeometry(innerGeom, innerGrad, strokeWidth: 1.0f);
                    }
                }
            });

            _chromeVisual.Offset = new Vector3(-padShadow, -padShadow, 0f);
            _chromeVisual.Size = new Vector2(surfW, surfH);

            // Optional 1px ambient bezel reflection line (Bottom or Top MicroGapPill, 0.62 * W)
            if (layout.DockMode != IslandDockMode.Floating && app.Shape == GlassShape.MicroGapPill && bezelW > 8)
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

                float reflR = isLight ? (20f / 255f) : 1f;
                float reflG = isLight ? (24f / 255f) : 1f;
                float reflB = isLight ? (40f / 255f) : 1f;
                float reflPeakAlpha = (isLight ? 0.18f : 0.22f) * p;

                CompositionEffectsInterop.DrawOnSurface(_bezelReflectionSurface, bezelW, 2, (dc, _) =>
                {
                    using ID2D1GradientStopCollection reflStops = dc.CreateGradientStopCollection(new[]
                    {
                        new GradientStop { Position = 0.0f, Color = new Color4(reflR, reflG, reflB, 0.0f) },
                        new GradientStop { Position = 0.5f, Color = new Color4(reflR, reflG, reflB, reflPeakAlpha) },
                        new GradientStop { Position = 1.0f, Color = new Color4(reflR, reflG, reflB, 0.0f) }
                    });
                    using ID2D1LinearGradientBrush reflBrush = dc.CreateLinearGradientBrush(
                        new LinearGradientBrushProperties
                        {
                            StartPoint = new Vector2(0f, 0.5f),
                            EndPoint = new Vector2(bezelW, 0.5f)
                        },
                        reflStops);
                    dc.DrawLine(new Vector2(0f, 0.5f), new Vector2(bezelW, 0.5f), reflBrush, strokeWidth: 1.0f);
                });
            }

            _cachedChromeKey = key;
        }

        _chromeVisual.Offset = new Vector3(-padShadow, -padShadow, 0f);
        _chromeVisual.Size = new Vector2(_islandMotionVisual!.Size.X + padShadow * 2, _islandMotionVisual.Size.Y + padShadow * 2);

        if (_bezelReflectionVisual is not null)
        {
            if (layout.DockMode != IslandDockMode.Floating && app.Shape == GlassShape.MicroGapPill && bezelW > 8 && p > 0.02f)
            {
                float reflTopY = layout.DockMode == IslandDockMode.Top
                    ? 0f
                    : layout.CanvasScreenPx.Height - 1f;
                _bezelReflectionVisual.IsVisible = true;
                _bezelReflectionVisual.Size = new Vector2(bezelW, 2f);
                _bezelReflectionVisual.Offset = new Vector3(
                    targetBox.CenterX - bezelW * 0.5f,
                    reflTopY,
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
        bool isLight,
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

        // 1px horizontal divider between transport bar and lyric row
        float divY = bar.DividerYCanvasPx + dy;
        Color4 divColor = isLight
            ? new Color4(20f / 255f, 22f / 255f, 28f / 255f, 0.10f)
            : new Color4(1f, 1f, 1f, 0.10f);
        using (ID2D1SolidColorBrush divBrush = dc.CreateSolidColorBrush(divColor))
        {
            dc.DrawLine(
                new Vector2(bar.RowBoundsCanvasPx.Left + dx + (float)(10 * s), divY),
                new Vector2(bar.RowBoundsCanvasPx.Right + dx - (float)(10 * s), divY),
                divBrush,
                strokeWidth: 1.0f);
        }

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

            Color4 haloOrShadowColor = isLight
                ? new Color4(1f, 1f, 1f, 0.45f)
                : new Color4(0f, 0f, 0f, 0.28f);
            Color4 titleColor = isLight
                ? new Color4(20f / 255f, 22f / 255f, 28f / 255f, 0.96f)
                : new Color4(242f / 255f, 242f / 255f, 245f / 255f, 0.96f);

            using ID2D1SolidColorBrush scrim = dc.CreateSolidColorBrush(haloOrShadowColor);
            using ID2D1SolidColorBrush titleBrush = dc.CreateSolidColorBrush(titleColor);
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
                Color4 artistColor = isLight
                    ? new Color4(74f / 255f, 79f / 255f, 92f / 255f, 0.86f)
                    : new Color4(196f / 255f, 196f / 255f, 204f / 255f, 0.78f);
                using ID2D1SolidColorBrush artistBrush = dc.CreateSolidColorBrush(artistColor);
                using IDWriteTextLayout artistLayout = _dwriteFactory.CreateTextLayout(artist, artistFmt, textBox.Width, artistPx + 4f);
                dc.DrawTextLayout(new Vector2(tx, ay + 1f), artistLayout, scrim, DrawTextOptions.None);
                dc.DrawTextLayout(new Vector2(tx, ay), artistLayout, artistBrush, DrawTextOptions.None);
            }
        }

        DrawTransportButton(dc, bar.PreviousButtonCanvasPx, isLight, dx, dy, TransportButtonKind.Previous, playState, hoveredButton, pressedButton, s);
        DrawTransportButton(dc, bar.PlayPauseButtonCanvasPx, isLight, dx, dy, TransportButtonKind.PlayPause, playState, hoveredButton, pressedButton, s);
        DrawTransportButton(dc, bar.NextButtonCanvasPx, isLight, dx, dy, TransportButtonKind.Next, playState, hoveredButton, pressedButton, s);
    }

    private void DrawTransportButton(
        ID2D1DeviceContext dc,
        RectPx btnCanvas,
        bool isLight,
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
            float bgAlpha = isLight
                ? (isPressed ? 0.09f : 0.05f)
                : (isPressed ? 0.10f : 0.06f);
            float bgCh = isLight ? 0f : 1f;
            float r = Math.Min(w, h) * 0.30f;
            using ID2D1SolidColorBrush hoverBg = dc.CreateSolidColorBrush(new Color4(bgCh, bgCh, bgCh, bgAlpha));
            dc.FillRoundedRectangle(new RoundedRectangle { Rect = new Rect(x, y, w, h), RadiusX = r, RadiusY = r }, hoverBg);
        }

        float iconScale = isPressed ? 0.86f : 1.0f;
        float unit = (float)(4.6 * dpiScale) * iconScale;
        Color4 iconColor = isLight
            ? new Color4(20f / 255f, 22f / 255f, 28f / 255f, isHovered || isPressed ? 0.96f : 0.82f)
            : new Color4(242f / 255f, 242f / 255f, 245f / 255f, isHovered || isPressed ? 0.98f : 0.88f);
        using ID2D1SolidColorBrush iconBrush = dc.CreateSolidColorBrush(iconColor);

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

    private static string BuildCoverCacheToken(ArtworkPayload? cover)
    {
        if (cover is null)
        {
            return "<none>";
        }
        if (!string.IsNullOrEmpty(cover.IdentityHash))
        {
            return $"{cover.IdentityHash}|{cover.SuggestedAccentArgb?.ToString("X8") ?? "-"}";
        }
        if (cover.EncodedBytes is { Length: > 0 } b)
        {
            return $"bytes:{b.Length}:{b[0]}:{b[b.Length / 2]}:{b[^1]}|{cover.SuggestedAccentArgb?.ToString("X8") ?? "-"}";
        }
        return "<empty>";
    }

    private unsafe void UpdateCoverArtVisual(
        ArtworkPayload? cover,
        IslandLayoutMetrics layout,
        bool isLight,
        float islandLeftCanvas,
        float islandTopCanvas)
    {
        if (_coverVisual is null || _compGraphics is null || _compositor is null || _wicFactory is null || _d2dFactory is null)
        {
            return;
        }

        string token = BuildCoverCacheToken(cover);
        if (!string.Equals(token, _cachedCoverToken, StringComparison.Ordinal))
        {
            _cachedCoverToken = token;
            _decodedCover = CoverArtPaletteExtractor.TryDecodeThumbnailAndPalette(_wicFactory, cover, targetSizePx: 64);
            _extractedDarkCoverAccentArgb = _decodedCover?.SpectrumAccentArgb ?? cover?.SuggestedAccentArgb;
            _extractedLightCoverAccentArgb = (_decodedCover is { RawChromaAccentArgb: not 0u } dec ? (uint?)dec.RawChromaAccentArgb : null)
                ?? cover?.SuggestedAccentArgb;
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
        float r = Math.Clamp(layout.CoverArtRadiusPx, 2f, sizePx * 0.45f);

        if (_coverSurface is null
            || _coverSurfSize != sizePx
            || MathF.Abs(_coverSurfRadiusPx - r) > 0.05f
            || _coverSurfIsLight != isLight
            || _coverSurfaceDirty)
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
            _coverSurfRadiusPx = r;
            _coverSurfIsLight = isLight;
            _coverSurfaceDirty = false;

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
                        Color4 placeholderBg = isLight
                            ? new Color4(228f / 255f, 230f / 255f, 235f / 255f, 0.90f)
                            : new Color4(41f / 255f, 41f / 255f, 51f / 255f, 0.85f);
                        Color4 discColor = isLight
                            ? new Color4(40f / 255f, 44f / 255f, 56f / 255f, 0.32f)
                            : new Color4(0.88f, 0.88f, 0.92f, 0.35f);
                        using ID2D1SolidColorBrush bg = dc.CreateSolidColorBrush(placeholderBg);
                        dc.FillRectangle(new Rect(0f, 0f, sizePx, sizePx), bg);
                        using ID2D1SolidColorBrush disc = dc.CreateSolidColorBrush(discColor);
                        dc.DrawEllipse(new Ellipse(new Vector2(sizePx * 0.5f, sizePx * 0.5f), sizePx * 0.24f, sizePx * 0.24f), disc, 1.2f);
                    }
                }
                finally
                {
                    dc.PopLayer();
                }

                Color4 ringColor = isLight
                    ? new Color4(0f, 0f, 0f, 0.10f)
                    : new Color4(1f, 1f, 1f, 0.16f);
                using ID2D1SolidColorBrush ringBrush = dc.CreateSolidColorBrush(ringColor);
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

        float padPx = _lineSurfPadPx;
        bool hasHorizontalOverflow = measured.EffectiveContentWidthPx > vp.Width + 1.5f;
        if (_lyricViewportClip is not null)
        {
            float sideSlack = hasHorizontalOverflow ? 0f : -Math.Min(6f, padPx);
            _lyricViewportClip.LeftInset = sideSlack;
            _lyricViewportClip.RightInset = sideSlack;
            _lyricViewportClip.TopInset = -4f;
            _lyricViewportClip.BottomInset = -4f;
        }

        float surfW = _lineSurfW;
        float surfH = _lineSurfH;

        float baseX = (measured.PrimaryWidthPx < vp.Width
            ? (float)Math.Floor((vp.Width - measured.PrimaryWidthPx) * 0.5f) - padPx
            : -panOffsetPx - padPx) + _lineSurfOriginXPx;

        float primaryTopY = layout.IsTwoLine && _secondaryLineSurface is not null
            ? (float)Math.Floor((vp.Height - (measured.PrimaryHeightPx + measured.SecondaryHeightPx + 2f)) * 0.5f) - padPx
            : (float)Math.Floor((vp.Height - measured.PrimaryHeightPx) * 0.5f) - 1f - padPx;

        _lyricPanContainer.Offset = new Vector3(baseX, primaryTopY, 0f);
        _lyricPanContainer.Size = new Vector2(surfW, surfH);

        Vector2 surfSize = new(surfW, surfH);
        _pastSungVisual!.Size = surfSize;
        _activeWordContainer!.Size = surfSize;
        _activeUnsungVisual!.Size = surfSize;
        _activeSungVisual!.Size = surfSize;
        _futureUnsungVisual!.Size = surfSize;

        float shiftX = padPx - _lineSurfOriginXPx;
        bool fullySung = sweep.PastSungRightPx >= measured.PrimaryWidthPx - 0.05f;

        float pastRight = sweep.PastSungRightPx <= 0.01f
            ? 0f
            : (fullySung ? surfW : Math.Clamp(sweep.PastSungRightPx + shiftX, 0f, surfW));
        float wordLeft = sweep.ActiveWordLeftPx <= 0.01f
            ? 0f
            : (fullySung ? surfW : Math.Clamp(sweep.ActiveWordLeftPx + shiftX, 0f, surfW));
        float wordSweep = sweep.ActiveWordSweepPx <= 0.01f
            ? 0f
            : (fullySung ? surfW : Math.Clamp(sweep.ActiveWordSweepPx + shiftX, wordLeft, surfW));
        float wordRight = sweep.ActiveWordRightPx >= measured.PrimaryWidthPx - 0.05f
            ? surfW
            : Math.Clamp(sweep.ActiveWordRightPx + shiftX, wordSweep, surfW);

        _pastSungVisual.IsVisible = pastRight > 0.2f;
        _pastSungClip!.LeftInset = 0f;
        _pastSungClip.RightInset = Math.Max(0f, surfW - pastRight);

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

        _futureUnsungVisual.IsVisible = (surfW - wordRight) > 0.2f;
        _futureUnsungClip!.LeftInset = wordRight;
        _futureUnsungClip.RightInset = 0f;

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
        bool isLight,
        SpectrumFrame frame,
        double nowMs,
        float islandLeftCanvas,
        float islandTopCanvas)
    {
        if (_spectrumContainer is null || _spectrumBarBrush is null) return;

        AppearanceSettings app = scene.Settings.Appearance;
        uint? extracted = isLight ? _extractedLightCoverAccentArgb : _extractedDarkCoverAccentArgb;
        uint targetArgb = CoverArtPaletteExtractor.ResolveSpectrumColorArgb(app, extracted, isLight);
        if (targetArgb != _activeSpectrumColorArgb)
        {
            _activeSpectrumColorArgb = targetArgb;
            byte a = (byte)(targetArgb >> 24);
            byte r = (byte)(targetArgb >> 16);
            byte g = (byte)(targetArgb >> 8);
            byte b = (byte)targetArgb;
            _spectrumBarBrush.Color = Windows.UI.Color.FromArgb(a, r, g, b);
        }

        RectPx specBox = layout.SpectrumCanvasPx;
        if (!app.ShowSpectrum || specBox.Width <= 0 || specBox.Height <= 0)
        {
            _spectrumContainer.IsVisible = false;
            return;
        }

        _spectrumContainer.IsVisible = true;
        _spectrumContainer.Offset = new Vector3(specBox.Left - islandLeftCanvas, specBox.Top - islandTopCanvas, 0f);
        _spectrumContainer.Size = new Vector2(specBox.Width, specBox.Height);

        int count = Math.Clamp(app.SpectrumBands, 3, 5);
        bool isPlaying = scene.Media.Clock.State == PlayState.Playing;
        Span<float> targetBands = stackalloc float[5];
        if (isPlaying)
        {
            if (count == 3)
            {
                targetBands[0] = Math.Clamp(frame.B1, 0f, 1f);
                targetBands[1] = Math.Clamp(frame.B0, 0f, 1f);
                targetBands[2] = Math.Clamp(frame.B2, 0f, 1f);
            }
            else if (count == 4)
            {
                targetBands[0] = Math.Clamp(frame.B2, 0f, 1f);
                targetBands[1] = Math.Clamp(frame.B0, 0f, 1f);
                targetBands[2] = Math.Clamp(frame.B1, 0f, 1f);
                targetBands[3] = Math.Clamp(frame.B3, 0f, 1f);
            }
            else
            {
                targetBands[0] = Math.Clamp(frame.B3, 0f, 1f);
                targetBands[1] = Math.Clamp(frame.B1, 0f, 1f);
                targetBands[2] = Math.Clamp(frame.B0, 0f, 1f);
                targetBands[3] = Math.Clamp(frame.B2, 0f, 1f);
                targetBands[4] = Math.Clamp(frame.B4, 0f, 1f);
            }
        }

        float dtMs = _lastSpectrumTickMs <= 0.0 ? 4.167f : (float)Math.Clamp(nowMs - _lastSpectrumTickMs, 0.5, 100.0);
        _lastSpectrumTickMs = nowMs;
        float attackAlpha = 1.0f - MathF.Exp(-dtMs / 20.0f);
        float releaseAlpha = 1.0f - MathF.Exp(-dtMs / 150.0f);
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
            float y = (specBox.Height - h) * 0.5f;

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

    private void ConfigureGrayscaleText(ID2D1DeviceContext dc, bool isLight)
    {
        dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        IDWriteRenderingParams? targetParams = isLight ? _woledLightParams : _woledDarkParams;
        if (targetParams is not null)
        {
            dc.TextRenderingParams = targetParams;
        }
    }

    private static IDWriteRenderingParams CreateWoledRenderingParams(IDWriteFactory dwriteFactory, float contrast)
    {
        using IDWriteFactory1? dwrite1 = dwriteFactory.QueryInterfaceOrNull<IDWriteFactory1>();
        if (dwrite1 is not null)
        {
            return dwrite1.CreateCustomRenderingParams(
                1.8f,
                contrast,
                contrast,
                0.0f,
                PixelGeometry.Flat,
                RenderingMode.NaturalSymmetric);
        }

        return dwriteFactory.CreateCustomRenderingParams(
            1.8f,
            contrast,
            0.0f,
            PixelGeometry.Flat,
            RenderingMode.NaturalSymmetric);
    }

    private static unsafe void DrawBlurredBitmap(ID2D1DeviceContext dc, ID2D1Bitmap1 sourceBmp, float blurSigma)
    {
        using var blur = new ID2D1Effect(dc.CreateEffect(EffectGuids.GaussianBlur));
        blur.SetInput(0, sourceBmp, invalidate: true);
        blur.SetValue((uint)GaussianBlurProperties.StandardDeviation, PropertyType.Float, &blurSigma, sizeof(float));
        using ID2D1Image blurredImg = blur.Output;
        dc.DrawImage(blurredImg, Vector2.Zero, null, Vortice.Direct2D1.InterpolationMode.Linear, CompositeMode.SourceOver);
    }

    private static unsafe void DrawDilatedBlurredBitmap(
        ID2D1DeviceContext dc,
        ID2D1Bitmap1 sourceBmp,
        int dilateRadiusPx,
        float blurSigma)
    {
        uint kernelSize = (uint)Math.Clamp(2 * dilateRadiusPx + 1, 3, 15);
        uint modeDilate = 1u; // D2D1_MORPHOLOGY_MODE_DILATE = 1

        try
        {
            using var morph = new ID2D1Effect(dc.CreateEffect(CLSID_D2D1Morphology));
            morph.SetInput(0, sourceBmp, invalidate: true);
            morph.SetValue(0u, PropertyType.Enum, &modeDilate, sizeof(uint));
            morph.SetValue(1u, PropertyType.UInt32, &kernelSize, sizeof(uint));
            morph.SetValue(2u, PropertyType.UInt32, &kernelSize, sizeof(uint));
            using ID2D1Image dilatedImg = morph.Output;

            using var blur = new ID2D1Effect(dc.CreateEffect(EffectGuids.GaussianBlur));
            blur.SetInput(0, dilatedImg, invalidate: true);
            blur.SetValue((uint)GaussianBlurProperties.StandardDeviation, PropertyType.Float, &blurSigma, sizeof(float));
            using ID2D1Image blurredImg = blur.Output;
            dc.DrawImage(blurredImg, Vector2.Zero, null, Vortice.Direct2D1.InterpolationMode.Linear, CompositeMode.SourceOver);
        }
        catch
        {
            DrawBlurredBitmap(dc, sourceBmp, Math.Max(blurSigma, 1.4f));
        }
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
        _woledLightParams?.Dispose();
        _woledLightParams = null;
        _woledDarkParams?.Dispose();
        _woledDarkParams = null;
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
        _activeGlassBlurEnabled = true;
        _lineSurfPadPx = 12;
        _lineSurfOriginXPx = 0;
        _cachedMeasuredLine = null;
        _cachedSourceLine = null;
        _cachedLyricKey = default;
        _cachedChromeKey = default;
        _coverSurfSize = 0;
        _coverSurfRadiusPx = 0f;
        _coverSurfIsLight = false;
        _cachedCoverToken = null;
        _lastRenderedCoverHash = null;
        _coverSurfaceDirty = true;
        _decodedCover = null;
        _extractedDarkCoverAccentArgb = null;
        _extractedLightCoverAccentArgb = null;
    }
}
