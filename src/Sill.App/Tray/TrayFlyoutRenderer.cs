#nullable enable
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Sill.App.Branding;
using Sill.Contracts;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.WIC;

namespace Sill.App.Tray;

/// <summary>
/// Reusable Direct2D1 + DirectWrite resources scoped to a single open <see cref="TrayFlyoutWindow"/>
/// (or a single offscreen render call). Eliminates per-frame DirectWrite COM churn during 120Hz slider
/// drags while retaining zero objects once the flyout closes.
/// </summary>
internal sealed class TrayFlyoutResources : IDisposable
{
    private const string UiFontFamily = "Segoe UI Variable Text";

    public ID2D1StrokeStyle RoundStroke { get; }
    public IDWriteTextFormat BrandTitleFormat { get; }
    public IDWriteTextFormat CardTitleFormat { get; }
    public IDWriteTextFormat BodyRegularFormat { get; }
    public IDWriteTextFormat BodyMediumFormat { get; }
    public IDWriteTextFormat ReadoutSemiBoldFormat { get; }
    public IDWriteTextFormat SmallRegularFormat { get; }
    public ID2D1Bitmap? ActiveEmblemBitmap { get; }
    public ID2D1Bitmap? DimmedEmblemBitmap { get; }

    public TrayFlyoutResources(ID2D1Factory d2dFactory, IDWriteFactory dwriteFactory, ID2D1RenderTarget rt, float dpi)
    {
        RoundStroke = d2dFactory.CreateStrokeStyle(new StrokeStyleProperties
        {
            StartCap = CapStyle.Round,
            EndCap = CapStyle.Round,
            LineJoin = LineJoin.Round
        });

        BrandTitleFormat = CreateFormat(dwriteFactory, 13.5f, FontWeight.SemiBold);
        CardTitleFormat = CreateFormat(dwriteFactory, 13.0f, FontWeight.SemiBold);
        BodyRegularFormat = CreateFormat(dwriteFactory, 12.0f, FontWeight.Regular);
        BodyMediumFormat = CreateFormat(dwriteFactory, 12.0f, FontWeight.Medium);
        ReadoutSemiBoldFormat = CreateFormat(dwriteFactory, 12.0f, FontWeight.SemiBold);
        SmallRegularFormat = CreateFormat(dwriteFactory, 11.2f, FontWeight.Regular);

        int emblemPx = Math.Clamp((int)MathF.Round(TrayFlyoutLayout.EmblemRect.Width * dpi / 96f), 16, 96);
        ActiveEmblemBitmap = CreateEmblemD2DBitmap(rt, emblemPx, dimmed: false, dpi);
        DimmedEmblemBitmap = CreateEmblemD2DBitmap(rt, emblemPx, dimmed: true, dpi);
    }

    private static IDWriteTextFormat CreateFormat(IDWriteFactory dwrite, float sizeDip, FontWeight weight)
    {
        IDWriteTextFormat fmt = dwrite.CreateTextFormat(
            UiFontFamily,
            null!,
            weight,
            Vortice.DirectWrite.FontStyle.Normal,
            FontStretch.Normal,
            sizeDip,
            "zh-CN");
        fmt.WordWrapping = WordWrapping.NoWrap;
        fmt.ParagraphAlignment = ParagraphAlignment.Center;
        using IDWriteInlineObject ellipsis = dwrite.CreateEllipsisTrimmingSign(fmt);
        fmt.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, ellipsis);
        return fmt;
    }

    private static unsafe ID2D1Bitmap? CreateEmblemD2DBitmap(ID2D1RenderTarget rt, int px, bool dimmed, float dpi)
    {
        try
        {
            using Bitmap straightBmp = SillVectorIconFactory.RenderVectorBitmap(px, dimmed);
            int stride = px * 4;
            byte[] pbgra = new byte[stride * px];

            BitmapData locked = straightBmp.LockBits(
                new System.Drawing.Rectangle(0, 0, px, px),
                ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < px; y++)
                {
                    Marshal.Copy(IntPtr.Add(locked.Scan0, y * locked.Stride), pbgra, y * stride, stride);
                }
            }
            finally
            {
                straightBmp.UnlockBits(locked);
            }

            // Premultiply straight ARGB -> PBGRA for Direct2D1
            for (int i = 0; i < pbgra.Length; i += 4)
            {
                byte a = pbgra[i + 3];
                if (a == 0)
                {
                    pbgra[i] = 0;
                    pbgra[i + 1] = 0;
                    pbgra[i + 2] = 0;
                }
                else if (a < 255)
                {
                    pbgra[i] = (byte)((pbgra[i] * a + 127) / 255);
                    pbgra[i + 1] = (byte)((pbgra[i + 1] * a + 127) / 255);
                    pbgra[i + 2] = (byte)((pbgra[i + 2] * a + 127) / 255);
                }
            }

            var props = new BitmapProperties(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                dpi,
                dpi);
            fixed (byte* ptr = pbgra)
            {
                return rt.CreateBitmap(new SizeI(px, px), (IntPtr)ptr, (uint)stride, props);
            }
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        DimmedEmblemBitmap?.Dispose();
        ActiveEmblemBitmap?.Dispose();
        SmallRegularFormat.Dispose();
        ReadoutSemiBoldFormat.Dispose();
        BodyMediumFormat.Dispose();
        BodyRegularFormat.Dispose();
        CardTitleFormat.Dispose();
        BrandTitleFormat.Dispose();
        RoundStroke.Dispose();
    }
}

/// <summary>
/// Pure Direct2D1 + DirectWrite + WIC vector/text renderer for the 344×340 DIP Tray Flyout.
/// Renders identically onto live <see cref="ID2D1HwndRenderTarget"/> and offscreen WIC bitmaps,
/// snapping all containers and 1-physical-pixel hairlines to the target monitor's device pixel grid.
/// </summary>
public static class TrayFlyoutRenderer
{
    private static readonly string[] ThemeLabels = { "跟随系统", "浅色", "深色" };
    private static readonly string[] DockLabels = { "下吸附", "上吸附", "灵动药丸" };

    public static unsafe ID2D1Bitmap? TryDecodeCoverBitmap(
        IWICImagingFactory wicFactory,
        ID2D1RenderTarget rt,
        ArtworkPayload? cover,
        int targetSizePx,
        float dpi)
    {
        if (wicFactory is null || rt is null || cover?.EncodedBytes is not { Length: > 8 })
        {
            return null;
        }

        int sz = Math.Clamp(targetSizePx, 24, 192);
        try
        {
            using var ms = new MemoryStream(cover.EncodedBytes, writable: false);
            using IWICStream stream = wicFactory.CreateStream(ms);
            using IWICBitmapDecoder decoder = wicFactory.CreateDecoderFromStream(stream, DecodeOptions.CacheOnDemand);
            using IWICBitmapFrameDecode frame = decoder.GetFrame(0);

            SizeI srcSize = frame.Size;
            int srcW = Math.Max(1, srcSize.Width);
            int srcH = Math.Max(1, srcSize.Height);

            // Preserve aspect ratio during scaling, then center-crop to exact sz × sz square so 16:9 covers never stretch!
            int scaledW;
            int scaledH;
            if (srcW == srcH)
            {
                scaledW = sz;
                scaledH = sz;
            }
            else if (srcW > srcH)
            {
                scaledH = sz;
                scaledW = Math.Clamp((int)Math.Round((double)sz * srcW / srcH), sz, sz * 4);
            }
            else
            {
                scaledW = sz;
                scaledH = Math.Clamp((int)Math.Round((double)sz * srcH / srcW), sz, sz * 4);
            }

            using IWICBitmapScaler scaler = wicFactory.CreateBitmapScaler();
            scaler.Initialize(frame, (uint)scaledW, (uint)scaledH, Vortice.WIC.BitmapInterpolationMode.HighQualityCubic);

            using IWICFormatConverter converter = wicFactory.CreateFormatConverter();
            converter.Initialize(
                scaler,
                Vortice.WIC.PixelFormat.Format32bppPBGRA,
                BitmapDitherType.None,
                null,
                0.0,
                BitmapPaletteType.MedianCut);

            int stride = sz * 4;
            byte[] pixels = new byte[stride * sz];

            if (scaledW == sz && scaledH == sz)
            {
                converter.CopyPixels((uint)stride, pixels);
            }
            else
            {
                int fullStride = scaledW * 4;
                byte[] fullPixels = new byte[fullStride * scaledH];
                converter.CopyPixels((uint)fullStride, fullPixels);

                int cropX = (scaledW - sz) / 2;
                int cropY = (scaledH - sz) / 2;
                for (int y = 0; y < sz; y++)
                {
                    Buffer.BlockCopy(
                        fullPixels,
                        (cropY + y) * fullStride + cropX * 4,
                        pixels,
                        y * stride,
                        stride);
                }
            }

            var bmpProps = new BitmapProperties(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                dpi,
                dpi);

            fixed (byte* ptr = pixels)
            {
                return rt.CreateBitmap(new SizeI(sz, sz), (IntPtr)ptr, (uint)stride, bmpProps);
            }
        }
        catch
        {
            return null;
        }
    }

    public static byte[] RenderOffscreenPngBytes(
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover = default,
        uint dpi = 192,
        bool roundedCardPreview = false)
    {
        uint effectiveDpi = Math.Clamp(dpi, 96u, 384u);
        float scale = effectiveDpi / 96f;
        int pxW = (int)Math.Ceiling(TrayFlyoutLayout.WidthDip * scale);
        int pxH = (int)Math.Ceiling(TrayFlyoutLayout.HeightDip * scale);

        using ID2D1Factory1 d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
        using IDWriteFactory dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();
        using var wicFactory = new IWICImagingFactory();
        using IWICBitmap wicBitmap = wicFactory.CreateBitmap(
            (uint)pxW,
            (uint)pxH,
            Vortice.WIC.PixelFormat.Format32bppPBGRA,
            BitmapCreateCacheOption.CacheOnLoad);

        var rtProps = new RenderTargetProperties(
            RenderTargetType.Default,
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            effectiveDpi,
            effectiveDpi,
            RenderTargetUsage.None,
            FeatureLevel.Default);

        using ID2D1RenderTarget rt = d2dFactory.CreateWicBitmapRenderTarget(wicBitmap, rtProps);
        using var resources = new TrayFlyoutResources(d2dFactory, dwriteFactory, rt, effectiveDpi);
        using ID2D1Bitmap? coverBmp = TryDecodeCoverBitmap(
            wicFactory,
            rt,
            model.Cover,
            (int)Math.Ceiling(44.0 * scale),
            effectiveDpi);

        rt.BeginDraw();
        if (roundedCardPreview)
        {
            rt.Clear(new Color4(0f, 0f, 0f, 0f));
            Rect outerRect = SnapRect(new Rect(0f, 0f, TrayFlyoutLayout.WidthDip, TrayFlyoutLayout.HeightDip), scale);
            var cardRound = new RoundedRectangle
            {
                Rect = outerRect,
                RadiusX = 8f,
                RadiusY = 8f
            };
            using ID2D1RoundedRectangleGeometry clipGeom = d2dFactory.CreateRoundedRectangleGeometry(cardRound);
            using ID2D1Layer clipLayer = rt.CreateLayer(null);
            var lp = new LayerParameters
            {
                ContentBounds = outerRect,
                GeometricMask = clipGeom,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1f
            };
            rt.PushLayer(lp, clipLayer);
            DrawCore(d2dFactory, dwriteFactory, rt, resources, model, hover, coverBmp, scale);
            rt.PopLayer();

            Color4 borderCol = model.IsLight
                ? new Color4(0.78f, 0.80f, 0.84f, 1f)
                : new Color4(0.24f, 0.24f, 0.29f, 1f);
            using ID2D1SolidColorBrush borderBrush = rt.CreateSolidColorBrush(borderCol);
            Rect strokeRect = HairlineRect(outerRect, scale, out float hairlineDip);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = strokeRect, RadiusX = 8f - hairlineDip * 0.5f, RadiusY = 8f - hairlineDip * 0.5f }, borderBrush, hairlineDip);
        }
        else
        {
            DrawCore(d2dFactory, dwriteFactory, rt, resources, model, hover, coverBmp, scale);
        }
        rt.EndDraw().CheckError();

        int stride = pxW * 4;
        byte[] rawPbgra = new byte[stride * pxH];
        wicBitmap.CopyPixels((uint)stride, rawPbgra);

        using var gdiBmp = new System.Drawing.Bitmap(pxW, pxH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        BitmapData locked = gdiBmp.LockBits(
            new System.Drawing.Rectangle(0, 0, pxW, pxH),
            ImageLockMode.WriteOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try
        {
            for (int y = 0; y < pxH; y++)
            {
                Marshal.Copy(rawPbgra, y * stride, IntPtr.Add(locked.Scan0, y * locked.Stride), stride);
            }
        }
        finally
        {
            gdiBmp.UnlockBits(locked);
        }

        using var outMs = new MemoryStream();
        gdiBmp.Save(outMs, ImageFormat.Png);
        return outMs.ToArray();
    }

    internal static void DrawWithCachedResources(
        ID2D1Factory d2dFactory,
        IDWriteFactory dwriteFactory,
        ID2D1RenderTarget rt,
        TrayFlyoutResources resources,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        ID2D1Bitmap? coverBitmap,
        float dpiScale)
    {
        DrawCore(d2dFactory, dwriteFactory, rt, resources, model, hover, coverBitmap, Math.Max(1f, dpiScale));
    }

    public static void Draw(
        ID2D1Factory d2dFactory,
        IDWriteFactory dwriteFactory,
        ID2D1RenderTarget rt,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        ID2D1Bitmap? coverBitmap)
    {
        rt.GetDpi(out float dpiX, out _);
        float effectiveDpi = dpiX > 0f ? dpiX : 96f;
        using var tempResources = new TrayFlyoutResources(d2dFactory, dwriteFactory, rt, effectiveDpi);
        DrawCore(d2dFactory, dwriteFactory, rt, tempResources, model, hover, coverBitmap, effectiveDpi / 96f);
    }

    private static void DrawCore(
        ID2D1Factory d2dFactory,
        IDWriteFactory dwriteFactory,
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        ID2D1Bitmap? coverBitmap,
        float scale)
    {
        TrayFlyoutPalette p = TrayFlyoutPalette.For(model.IsLight);
        rt.AntialiasMode = AntialiasMode.PerPrimitive;
        rt.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        rt.Clear(p.SurfaceBg);

        DrawHeaderRow(rt, res, model, hover, p, scale);
        DrawNowPlayingCard(d2dFactory, rt, res, model, hover, p, coverBitmap, scale);
        DrawDockRow(d2dFactory, rt, res, model, hover, p, scale);
        DrawOpacitySliderRow(rt, res, model, hover, p, scale);
        DrawQuickChipsRow(d2dFactory, dwriteFactory, rt, res, model, hover, p, scale);
        DrawOffsetStepperRow(rt, res, model, hover, p, scale);
        DrawFooterRow(d2dFactory, dwriteFactory, rt, res, hover, p, scale);
    }

    private static void DrawHeaderRow(
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        // 1. 20 DIP Sill Icon #1 Emblem (1:1 device-pixel-snapped from SillVectorIconFactory!)
        Rect emb = SnapRect(TrayFlyoutLayout.EmblemRect, scale);
        ID2D1Bitmap? embBmp = model.IsIslandVisible ? res.ActiveEmblemBitmap : res.DimmedEmblemBitmap;
        if (embBmp is not null)
        {
            rt.DrawBitmap(embBmp, emb, 1.0f, Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, null);
        }

        // 2. Stacked "Sill" title + full hotkey hint (80 DIP column -> zero truncation for Alt+Shift+D!)
        bool swHover = hover.Hovered == TrayFlyoutHitTarget.VisibilityToggle;
        bool swPress = hover.Pressed == TrayFlyoutHitTarget.VisibilityToggle;

        DrawFormattedText(rt, res.BrandTitleFormat, "Sill", TrayFlyoutLayout.BrandTitleRect, p.PrimaryText, TextAlignment.Leading);
        DrawFormattedText(
            rt,
            res.SmallRegularFormat,
            model.ToggleHotkeyHint,
            TrayFlyoutLayout.HotkeyCaptionRect,
            swHover ? p.SecondaryText : p.TertiaryText,
            TextAlignment.Leading);

        // 3. Visibility Switch (34x18)
        Rect sw = SnapRect(TrayFlyoutLayout.VisibilitySwitchRect, scale);
        float swR = sw.Height * 0.5f;
        if (model.IsIslandVisible)
        {
            Color4 fill = swPress ? p.AccentPressed : (swHover ? p.AccentHover : p.Accent);
            using ID2D1SolidColorBrush b = rt.CreateSolidColorBrush(fill);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = sw, RadiusX = swR, RadiusY = swR }, b);

            using ID2D1SolidColorBrush thumb = rt.CreateSolidColorBrush(p.OnAccentText);
            float r = swHover ? 6.4f : 5.8f;
            rt.FillEllipse(new Ellipse(new Vector2(sw.Right - 9f, sw.Top + swR), r, r), thumb);
        }
        else
        {
            using ID2D1SolidColorBrush track = rt.CreateSolidColorBrush(p.TrackBg);
            using ID2D1SolidColorBrush border = rt.CreateSolidColorBrush(swHover ? p.SecondaryText : p.ToggleOffBorder);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = sw, RadiusX = swR, RadiusY = swR }, track);
            Rect swStroke = HairlineRect(sw, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = swStroke, RadiusX = swR - hw * 0.5f, RadiusY = swR - hw * 0.5f }, border, hw);

            using ID2D1SolidColorBrush thumb = rt.CreateSolidColorBrush(p.ToggleOffThumb);
            float r = swHover ? 6.0f : 5.4f;
            rt.FillEllipse(new Ellipse(new Vector2(sw.Left + 9f, sw.Top + swR), r, r), thumb);
        }

        // 4. [跟随系统 | 浅色 | 深色] segmented control (168 DIP wide, Regular weight to avoid YaHei bold width jump)
        int activeThemeIdx = model.Theme switch
        {
            ThemeMode.Light => 1,
            ThemeMode.Dark => 2,
            _ => 0
        };
        int hoveredThemeIdx = hover.Hovered switch
        {
            TrayFlyoutHitTarget.ThemeSystem => 0,
            TrayFlyoutHitTarget.ThemeLight => 1,
            TrayFlyoutHitTarget.ThemeDark => 2,
            _ => -1
        };
        DrawSegmentedControl(
            rt,
            res.SmallRegularFormat,
            TrayFlyoutLayout.ThemeTrackRect,
            ThemeLabels,
            activeThemeIdx,
            hoveredThemeIdx,
            cornerRadius: 6f,
            p,
            scale);
    }

    private static void DrawNowPlayingCard(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        ID2D1Bitmap? coverBitmap,
        float scale)
    {
        Rect card = SnapRect(TrayFlyoutLayout.NowPlayingCardRect, scale);
        bool textHover = hover.Hovered == TrayFlyoutHitTarget.NowPlayingSearch;

        using (ID2D1SolidColorBrush cardFill = rt.CreateSolidColorBrush(textHover ? p.CardHoverBg : p.CardBg))
        using (ID2D1SolidColorBrush cardBorder = rt.CreateSolidColorBrush(p.CardBorder))
        {
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = card, RadiusX = 8f, RadiusY = 8f }, cardFill);
            Rect cardStroke = HairlineRect(card, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = cardStroke, RadiusX = 8f - hw * 0.5f, RadiusY = 8f - hw * 0.5f }, cardBorder, hw);
        }

        // 44x44 rounded cover art (r = 6)
        Rect cov = SnapRect(TrayFlyoutLayout.CoverThumbRect, scale);
        var covRound = new RoundedRectangle { Rect = cov, RadiusX = 6f, RadiusY = 6f };
        if (coverBitmap is not null)
        {
            using ID2D1RoundedRectangleGeometry covClip = d2dFactory.CreateRoundedRectangleGeometry(covRound);
            using ID2D1Layer layer = rt.CreateLayer(null);
            var lp = new LayerParameters
            {
                ContentBounds = cov,
                GeometricMask = covClip,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1f
            };
            rt.PushLayer(lp, layer);
            rt.DrawBitmap(coverBitmap, cov, 1.0f, Vortice.Direct2D1.BitmapInterpolationMode.Linear, null);
            rt.PopLayer();
        }
        else
        {
            using ID2D1SolidColorBrush phBg = rt.CreateSolidColorBrush(p.CoverPlaceholderBg);
            rt.FillRoundedRectangle(covRound, phBg);

            Vector2 center = new(cov.Left + cov.Width * 0.5f, cov.Top + cov.Height * 0.5f);
            using ID2D1SolidColorBrush discRing = rt.CreateSolidColorBrush(p.TertiaryText);
            using ID2D1SolidColorBrush discCore = rt.CreateSolidColorBrush(p.Accent);
            rt.DrawEllipse(new Ellipse(center, 12.5f, 12.5f), discRing, 1.4f);
            rt.DrawEllipse(new Ellipse(center, 7.5f, 7.5f), discRing, 1.0f);
            rt.FillEllipse(new Ellipse(center, 3.0f, 3.0f), discCore);
        }

        using (ID2D1SolidColorBrush covBorder = rt.CreateSolidColorBrush(p.CoverBorder))
        {
            Rect covStroke = HairlineRect(cov, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = covStroke, RadiusX = 6f - hw * 0.5f, RadiusY = 6f - hw * 0.5f }, covBorder, hw);
        }

        // Title (13 DIP SemiBold) & Artist (11.2 DIP Secondary / AccentText on hover)
        DrawFormattedText(rt, res.CardTitleFormat, model.TrackTitle, new Rect(76f, 64f, 136f, 20f), p.PrimaryText, TextAlignment.Leading);

        string subText = textHover && model.HasTrack
            ? $"{model.TrackArtist} · 搜词 ›"
            : model.TrackArtist;
        DrawFormattedText(
            rt,
            res.SmallRegularFormat,
            subText,
            new Rect(76f, 85f, 136f, 18f),
            textHover ? p.AccentText : p.SecondaryText,
            TextAlignment.Leading);

        // 3 Transport Buttons (⏮ / ⏸·▶ / ⏭)
        DrawTransportIconBtn(d2dFactory, rt, res.RoundStroke, TrayFlyoutLayout.TransportPrevRect, TrayFlyoutHitTarget.TransportPrevious, model, hover, p, scale);
        DrawTransportIconBtn(d2dFactory, rt, res.RoundStroke, TrayFlyoutLayout.TransportPlayPauseRect, TrayFlyoutHitTarget.TransportPlayPause, model, hover, p, scale);
        DrawTransportIconBtn(d2dFactory, rt, res.RoundStroke, TrayFlyoutLayout.TransportNextRect, TrayFlyoutHitTarget.TransportNext, model, hover, p, scale);
    }

    private static void DrawTransportIconBtn(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        ID2D1StrokeStyle roundStroke,
        Rect rawRect,
        TrayFlyoutHitTarget target,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        Rect rect = SnapRect(rawRect, scale);
        bool enabled = model.HasActiveSession;
        bool isPrimary = target == TrayFlyoutHitTarget.TransportPlayPause;
        bool isHov = enabled && hover.Hovered == target;
        bool isPrs = enabled && hover.Pressed == target;

        if (isPrs || isHov || isPrimary)
        {
            Color4 bg = isPrs
                ? p.ControlPressedBg
                : (isHov ? p.ControlHoverBg : p.ActivePillBg);
            using ID2D1SolidColorBrush b = rt.CreateSolidColorBrush(bg);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = rect, RadiusX = 6f, RadiusY = 6f }, b);

            if (isPrimary)
            {
                using ID2D1SolidColorBrush bd = rt.CreateSolidColorBrush(p.ActivePillBorder);
                Rect stroke = HairlineRect(rect, scale, out float hw);
                rt.DrawRoundedRectangle(new RoundedRectangle { Rect = stroke, RadiusX = 6f - hw * 0.5f, RadiusY = 6f - hw * 0.5f }, bd, hw);
            }
        }

        Color4 fg = !enabled
            ? p.DisabledText
            : (isHov || isPrimary ? p.PrimaryText : p.SecondaryText);
        using ID2D1SolidColorBrush iconBrush = rt.CreateSolidColorBrush(fg);

        float cx = rect.Left + rect.Width * 0.5f;
        float cy = rect.Top + rect.Height * 0.5f;

        if (target == TrayFlyoutHitTarget.TransportPrevious)
        {
            // 1.6 DIP clear gap between stop bar and triangle tip so 100% DPI never merges
            rt.DrawLine(new Vector2(cx - 5.4f, cy - 4.8f), new Vector2(cx - 5.4f, cy + 4.8f), iconBrush, 1.6f, roundStroke);
            using ID2D1PathGeometry tri = CreateTriangle(d2dFactory, new Vector2(cx - 3.0f, cy), new Vector2(cx + 5.0f, cy - 4.8f), new Vector2(cx + 5.0f, cy + 4.8f));
            rt.FillGeometry(tri, iconBrush);
        }
        else if (target == TrayFlyoutHitTarget.TransportNext)
        {
            rt.DrawLine(new Vector2(cx + 5.4f, cy - 4.8f), new Vector2(cx + 5.4f, cy + 4.8f), iconBrush, 1.6f, roundStroke);
            using ID2D1PathGeometry tri = CreateTriangle(d2dFactory, new Vector2(cx + 3.0f, cy), new Vector2(cx - 5.0f, cy - 4.8f), new Vector2(cx - 5.0f, cy + 4.8f));
            rt.FillGeometry(tri, iconBrush);
        }
        else
        {
            if (model.IsPlaying)
            {
                rt.FillRoundedRectangle(new RoundedRectangle { Rect = new Rect(cx - 4.6f, cy - 5.2f, 3.0f, 10.4f), RadiusX = 1.2f, RadiusY = 1.2f }, iconBrush);
                rt.FillRoundedRectangle(new RoundedRectangle { Rect = new Rect(cx + 1.6f, cy - 5.2f, 3.0f, 10.4f), RadiusX = 1.2f, RadiusY = 1.2f }, iconBrush);
            }
            else
            {
                // Matched 10.4 DIP optical height to pause glyph
                using ID2D1PathGeometry play = CreateTriangle(d2dFactory, new Vector2(cx + 5.2f, cy), new Vector2(cx - 3.6f, cy - 5.2f), new Vector2(cx - 3.6f, cy + 5.2f));
                rt.FillGeometry(play, iconBrush);
            }
        }
    }

    private static void DrawDockRow(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        Rect track = TrayFlyoutLayout.GetDockTrackRect(model.ShowResetFloatingButton);
        int activeIdx = model.DockMode switch
        {
            IslandDockMode.Top => 1,
            IslandDockMode.Floating => 2,
            _ => 0
        };
        int hoveredIdx = hover.Hovered switch
        {
            TrayFlyoutHitTarget.DockBottom => 0,
            TrayFlyoutHitTarget.DockTop => 1,
            TrayFlyoutHitTarget.DockFloating => 2,
            _ => -1
        };

        DrawSegmentedControl(
            rt,
            res.BodyRegularFormat,
            track,
            DockLabels,
            activeIdx,
            hoveredIdx,
            cornerRadius: 8f,
            p,
            scale);

        if (model.ShowResetFloatingButton)
        {
            Rect btn = SnapRect(TrayFlyoutLayout.ResetFloatingButtonRect, scale);
            bool hov = hover.Hovered == TrayFlyoutHitTarget.ResetFloatingPosition;
            bool prs = hover.Pressed == TrayFlyoutHitTarget.ResetFloatingPosition;

            Color4 bg = prs ? p.ControlPressedBg : (hov ? p.ControlHoverBg : p.ActivePillBg);
            using ID2D1SolidColorBrush fill = rt.CreateSolidColorBrush(bg);
            using ID2D1SolidColorBrush bd = rt.CreateSolidColorBrush(p.ActivePillBorder);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = btn, RadiusX = 6f, RadiusY = 6f }, fill);
            Rect btnStroke = HairlineRect(btn, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = btnStroke, RadiusX = 6f - hw * 0.5f, RadiusY = 6f - hw * 0.5f }, bd, hw);

            float cx = btn.Left + btn.Width * 0.5f;
            float cy = btn.Top + btn.Height * 0.5f;
            using ID2D1SolidColorBrush iconBrush = rt.CreateSolidColorBrush(hov ? p.AccentText : p.PrimaryText);
            DrawCircularRefreshGlyph(d2dFactory, rt, res.RoundStroke, iconBrush, cx, cy, radius: 5.5f, strokeWidth: 1.5f);
        }
    }

    private static void DrawOpacitySliderRow(
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        // Aligned cleanly to x = 12..332
        DrawFormattedText(rt, res.BodyMediumFormat, "玻璃不透明度", new Rect(12f, 162f, 132f, 18f), p.PrimaryText, TextAlignment.Leading);
        DrawFormattedText(rt, res.ReadoutSemiBoldFormat, model.GlassOpacityReadout, new Rect(150f, 162f, 182f, 18f), p.AccentText, TextAlignment.Trailing);

        float cy = TrayFlyoutLayout.SliderTrackCenterYDip;
        float left = TrayFlyoutLayout.SliderTrackLeftDip;
        float right = TrayFlyoutLayout.SliderTrackRightDip;
        float thumbX = TrayFlyoutLayout.PercentToSliderX(model.GlassOpacityPercent);
        bool sliderHov = hover.Hovered == TrayFlyoutHitTarget.OpacitySlider || hover.IsDraggingSlider;

        // Snap stop ticks cleanly below thumb radius (cy + 9.5f) so 35% never peeks under the thumb
        using (ID2D1SolidColorBrush tickBrush = rt.CreateSolidColorBrush(p.TertiaryText))
        {
            foreach (int stop in TrayFlyoutModel.OpacitySnapStops)
            {
                float sx = TrayFlyoutLayout.PercentToSliderX(stop);
                rt.FillEllipse(new Ellipse(new Vector2(sx, cy + 9.5f), 1.15f, 1.15f), tickBrush);
            }
        }

        // Unfilled track
        using (ID2D1SolidColorBrush trackBrush = rt.CreateSolidColorBrush(p.SliderTrack))
        {
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = new Rect(left, cy - 2f, right - left, 4f), RadiusX = 2f, RadiusY = 2f }, trackBrush);
        }

        // Filled accent track
        float fillW = Math.Max(0f, thumbX - left);
        if (fillW > 0.5f)
        {
            using ID2D1SolidColorBrush fillBrush = rt.CreateSolidColorBrush(p.Accent);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = new Rect(left, cy - 2f, fillW, 4f), RadiusX = 2f, RadiusY = 2f }, fillBrush);
        }

        // Dual-ring thumb
        float outerR = TrayFlyoutLayout.SliderThumbRadiusDip;
        float hairlineDip = 1f / scale;
        Color4 outerCol = hover.IsDraggingSlider
            ? p.ControlPressedBg
            : (sliderHov ? p.ControlHoverBg : p.ActivePillBg);
        using (ID2D1SolidColorBrush outerBrush = rt.CreateSolidColorBrush(outerCol))
        using (ID2D1SolidColorBrush bdBrush = rt.CreateSolidColorBrush(p.ActivePillBorder))
        using (ID2D1SolidColorBrush coreBrush = rt.CreateSolidColorBrush(sliderHov ? p.AccentHover : p.Accent))
        {
            rt.FillEllipse(new Ellipse(new Vector2(thumbX, cy), outerR, outerR), outerBrush);
            rt.DrawEllipse(new Ellipse(new Vector2(thumbX, cy), outerR - hairlineDip * 0.5f, outerR - hairlineDip * 0.5f), bdBrush, hairlineDip);
            float innerR = hover.IsDraggingSlider ? 3.2f : (sliderHov ? 4.4f : 3.8f);
            rt.FillEllipse(new Ellipse(new Vector2(thumbX, cy), innerR, innerR), coreBrush);
        }
    }

    private static void DrawQuickChipsRow(
        ID2D1Factory d2dFactory,
        IDWriteFactory dwriteFactory,
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        DrawToggleChip(rt, res, TrayFlyoutLayout.ChipTwoLineRect, "双行翻译", model.TwoLineTranslationActive, TrayFlyoutHitTarget.ChipTwoLineTranslation, hover, p, scale);
        DrawToggleChip(rt, res, TrayFlyoutLayout.ChipBlurRect, "毛玻璃模糊", model.GlassBlurEnabled, TrayFlyoutHitTarget.ChipGlassBlur, hover, p, scale);
        DrawRefreshActionChip(d2dFactory, dwriteFactory, rt, res, TrayFlyoutLayout.ChipRefreshRect, "重新匹配", hover, p, scale);
    }

    private static void DrawToggleChip(
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        Rect rawRect,
        string label,
        bool active,
        TrayFlyoutHitTarget target,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        Rect rect = SnapRect(rawRect, scale);
        bool hov = hover.Hovered == target;
        bool prs = hover.Pressed == target;

        Color4 fill;
        Color4 border;
        Color4 fg;
        if (active)
        {
            fill = p.AccentSubtleFill;
            border = p.AccentSubtleBorder;
            fg = p.AccentText;
        }
        else if (prs)
        {
            fill = p.ControlPressedBg;
            border = p.ActivePillBorder;
            fg = p.PrimaryText;
        }
        else if (hov)
        {
            fill = p.ControlHoverBg;
            border = p.ActivePillBorder;
            fg = p.PrimaryText;
        }
        else
        {
            fill = p.CardBg;
            border = p.CardBorder;
            fg = p.SecondaryText;
        }

        float rad = rect.Height * 0.5f;
        using (ID2D1SolidColorBrush bFill = rt.CreateSolidColorBrush(fill))
        using (ID2D1SolidColorBrush bBorder = rt.CreateSolidColorBrush(border))
        {
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = rect, RadiusX = rad, RadiusY = rad }, bFill);
            Rect stroke = HairlineRect(rect, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = stroke, RadiusX = rad - hw * 0.5f, RadiusY = rad - hw * 0.5f }, bBorder, hw);
        }

        DrawFormattedText(rt, res.BodyRegularFormat, label, rect, fg, TextAlignment.Center);
    }

    private static void DrawRefreshActionChip(
        ID2D1Factory d2dFactory,
        IDWriteFactory dwriteFactory,
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        Rect rawRect,
        string label,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        Rect rect = SnapRect(rawRect, scale);
        bool hov = hover.Hovered == TrayFlyoutHitTarget.ChipRefreshLyrics;
        bool prs = hover.Pressed == TrayFlyoutHitTarget.ChipRefreshLyrics;

        Color4 fill = prs ? p.ControlPressedBg : (hov ? p.ControlHoverBg : p.CardBg);
        Color4 border = hov || prs ? p.ActivePillBorder : p.CardBorder;
        Color4 fg = prs || hov ? p.AccentText : p.PrimaryText;

        float rad = rect.Height * 0.5f;
        using (ID2D1SolidColorBrush bFill = rt.CreateSolidColorBrush(fill))
        using (ID2D1SolidColorBrush bBorder = rt.CreateSolidColorBrush(border))
        {
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = rect, RadiusX = rad, RadiusY = rad }, bFill);
            Rect stroke = HairlineRect(rect, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = stroke, RadiusX = rad - hw * 0.5f, RadiusY = rad - hw * 0.5f }, bBorder, hw);
        }

        float textW = MeasureSingleLineWidth(dwriteFactory, res.BodyRegularFormat, label, rect.Width);
        const float iconBox = 11f;
        const float gap = 5f;
        float groupW = iconBox + gap + textW;
        float startX = rect.Left + (rect.Width - groupW) * 0.5f;
        float cy = rect.Top + rect.Height * 0.5f;

        using (ID2D1SolidColorBrush ic = rt.CreateSolidColorBrush(hov ? p.AccentText : p.SecondaryText))
        {
            DrawCircularRefreshGlyph(d2dFactory, rt, res.RoundStroke, ic, startX + iconBox * 0.5f, cy + 0.2f, radius: 4.4f, strokeWidth: 1.35f);
        }

        DrawFormattedText(
            rt,
            res.BodyRegularFormat,
            label,
            new Rect(startX + iconBox + gap, rect.Top, textW + 6f, rect.Height),
            fg,
            TextAlignment.Leading);
    }

    private static void DrawOffsetStepperRow(
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        TrayFlyoutModel model,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        string label = model.IsGlobalOffset ? "歌词偏移（全局）" : "歌词偏移";
        DrawFormattedText(rt, res.BodyMediumFormat, label, new Rect(12f, 250f, 156f, 32f), p.PrimaryText, TextAlignment.Leading);

        // Stepper buttons flank a recessed readout well so it reads immediately as [−0.1s] value [+0.1s]
        DrawPillActionButton(rt, res.BodyRegularFormat, TrayFlyoutLayout.OffsetMinusRect, "\u22120.1s", TrayFlyoutHitTarget.OffsetMinus100, isReadoutWell: false, highlightAccent: false, hover, p, scale);

        string displayOffset = model.OffsetReadout.Replace('-', '\u2212');
        DrawPillActionButton(rt, res.ReadoutSemiBoldFormat, TrayFlyoutLayout.OffsetResetRect, displayOffset, TrayFlyoutHitTarget.OffsetReset, isReadoutWell: true, highlightAccent: model.OffsetMs != 0, hover, p, scale);

        DrawPillActionButton(rt, res.BodyRegularFormat, TrayFlyoutLayout.OffsetPlusRect, "+0.1s", TrayFlyoutHitTarget.OffsetPlus100, isReadoutWell: false, highlightAccent: false, hover, p, scale);
    }

    private static void DrawFooterRow(
        ID2D1Factory d2dFactory,
        IDWriteFactory dwriteFactory,
        ID2D1RenderTarget rt,
        TrayFlyoutResources res,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        float hairlineDip = 1f / scale;
        float divY = (MathF.Round(TrayFlyoutLayout.FooterDividerYDip * scale) + 0.5f) / scale;
        using (ID2D1SolidColorBrush divBrush = rt.CreateSolidColorBrush(p.Divider))
        {
            rt.DrawLine(new Vector2(12f, divY), new Vector2(332f, divY), divBrush, hairlineDip);
        }

        // Left: 打开设置 (dynamically centered [icon + 6 DIP + text])
        Rect setRect = SnapRect(TrayFlyoutLayout.FooterSettingsRect, scale);
        bool setHov = hover.Hovered == TrayFlyoutHitTarget.FooterOpenSettings;
        bool setPrs = hover.Pressed == TrayFlyoutHitTarget.FooterOpenSettings;
        DrawFooterButtonChrome(rt, setRect, setHov, setPrs, danger: false, p, scale, out Color4 setFg, out Color4 setBg);

        const string setLabel = "打开设置";
        float setTextW = MeasureSingleLineWidth(dwriteFactory, res.BodyMediumFormat, setLabel, setRect.Width);
        const float setIconW = 12f;
        const float setGap = 6.5f;
        float setStartX = setRect.Left + (setRect.Width - (setIconW + setGap + setTextW)) * 0.5f;
        float setCy = setRect.Top + setRect.Height * 0.5f;

        using (ID2D1SolidColorBrush ic = rt.CreateSolidColorBrush(setFg))
        using (ID2D1SolidColorBrush knobCenter = rt.CreateSolidColorBrush(setBg))
        {
            float ix = setStartX + setIconW * 0.5f;
            rt.DrawLine(new Vector2(ix - 6f, setCy - 3.5f), new Vector2(ix + 6f, setCy - 3.5f), ic, 1.35f, res.RoundStroke);
            rt.DrawLine(new Vector2(ix - 6f, setCy + 3.5f), new Vector2(ix + 6f, setCy + 3.5f), ic, 1.35f, res.RoundStroke);
            // Hollow slider knobs
            rt.FillEllipse(new Ellipse(new Vector2(ix - 2f, setCy - 3.5f), 2.1f, 2.1f), knobCenter);
            rt.DrawEllipse(new Ellipse(new Vector2(ix - 2f, setCy - 3.5f), 2.1f, 2.1f), ic, 1.3f);
            rt.FillEllipse(new Ellipse(new Vector2(ix + 2.2f, setCy + 3.5f), 2.1f, 2.1f), knobCenter);
            rt.DrawEllipse(new Ellipse(new Vector2(ix + 2.2f, setCy + 3.5f), 2.1f, 2.1f), ic, 1.3f);
        }
        DrawFormattedText(rt, res.BodyMediumFormat, setLabel, new Rect(setStartX + setIconW + setGap, setRect.Top, setTextW + 6f, setRect.Height), setFg, TextAlignment.Leading);

        // Right: 退出 (dynamically centered [icon + 6 DIP + text])
        Rect quitRect = SnapRect(TrayFlyoutLayout.FooterQuitRect, scale);
        bool quitHov = hover.Hovered == TrayFlyoutHitTarget.FooterQuit;
        bool quitPrs = hover.Pressed == TrayFlyoutHitTarget.FooterQuit;
        DrawFooterButtonChrome(rt, quitRect, quitHov, quitPrs, danger: true, p, scale, out Color4 quitFg, out _);

        const string quitLabel = "退出";
        float quitTextW = MeasureSingleLineWidth(dwriteFactory, res.BodyMediumFormat, quitLabel, quitRect.Width);
        const float quitIconW = 11f;
        const float quitGap = 6.5f;
        float quitStartX = quitRect.Left + (quitRect.Width - (quitIconW + quitGap + quitTextW)) * 0.5f;
        float quitCy = quitRect.Top + quitRect.Height * 0.5f;

        using (ID2D1SolidColorBrush qc = rt.CreateSolidColorBrush(quitFg))
        {
            float qx = quitStartX + quitIconW * 0.5f;
            float qy = quitCy + 0.5f;
            using ID2D1PathGeometry arc = d2dFactory.CreatePathGeometry();
            using (ID2D1GeometrySink sink = arc.Open())
            {
                float r = 4.9f;
                sink.BeginFigure(new Vector2(qx + 3.1f, qy - 3.7f), FigureBegin.Hollow);
                sink.AddArc(new ArcSegment
                {
                    Point = new Vector2(qx - 3.1f, qy - 3.7f),
                    Size = new Vortice.Mathematics.Size(r, r),
                    RotationAngle = 0f,
                    SweepDirection = Vortice.Direct2D1.SweepDirection.Clockwise,
                    ArcSize = ArcSize.Large
                });
                sink.EndFigure(FigureEnd.Open);
                sink.Close();
            }
            rt.DrawGeometry(arc, qc, 1.4f, res.RoundStroke);
            rt.DrawLine(new Vector2(qx, qy - 5.8f), new Vector2(qx, qy - 0.8f), qc, 1.4f, res.RoundStroke);
        }
        DrawFormattedText(rt, res.BodyMediumFormat, quitLabel, new Rect(quitStartX + quitIconW + quitGap, quitRect.Top, quitTextW + 6f, quitRect.Height), quitFg, TextAlignment.Leading);
    }

    private static void DrawFooterButtonChrome(
        ID2D1RenderTarget rt,
        Rect rect,
        bool hov,
        bool prs,
        bool danger,
        TrayFlyoutPalette p,
        float scale,
        out Color4 fgOut,
        out Color4 bgOut)
    {
        if (danger && (hov || prs))
        {
            bgOut = p.DangerHoverBg;
            using ID2D1SolidColorBrush b = rt.CreateSolidColorBrush(bgOut);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = rect, RadiusX = 6f, RadiusY = 6f }, b);
            fgOut = p.Danger;
            return;
        }

        if (prs || hov)
        {
            bgOut = prs ? p.ControlPressedBg : p.ControlHoverBg;
            using ID2D1SolidColorBrush b = rt.CreateSolidColorBrush(bgOut);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = rect, RadiusX = 6f, RadiusY = 6f }, b);
            fgOut = p.PrimaryText;
            return;
        }

        bgOut = p.CardBg;
        using (ID2D1SolidColorBrush idle = rt.CreateSolidColorBrush(p.CardBg))
        using (ID2D1SolidColorBrush bd = rt.CreateSolidColorBrush(p.CardBorder))
        {
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = rect, RadiusX = 6f, RadiusY = 6f }, idle);
            Rect stroke = HairlineRect(rect, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = stroke, RadiusX = 6f - hw * 0.5f, RadiusY = 6f - hw * 0.5f }, bd, hw);
        }
        fgOut = danger ? p.SecondaryText : p.PrimaryText;
    }

    private static void DrawPillActionButton(
        ID2D1RenderTarget rt,
        IDWriteTextFormat format,
        Rect rawRect,
        string text,
        TrayFlyoutHitTarget target,
        bool isReadoutWell,
        bool highlightAccent,
        TrayFlyoutHoverState hover,
        TrayFlyoutPalette p,
        float scale)
    {
        Rect rect = SnapRect(rawRect, scale);
        bool hov = hover.Hovered == target;
        bool prs = hover.Pressed == target;

        Color4 bg = prs
            ? p.ControlPressedBg
            : (hov ? p.ControlHoverBg : (isReadoutWell ? p.TrackBg : p.CardBg));
        Color4 bd = highlightAccent
            ? p.AccentSubtleBorder
            : (isReadoutWell ? p.TrackBorder : p.CardBorder);
        Color4 fg = highlightAccent
            ? p.AccentText
            : (hov || !isReadoutWell ? p.PrimaryText : p.SecondaryText);

        using (ID2D1SolidColorBrush bFill = rt.CreateSolidColorBrush(bg))
        using (ID2D1SolidColorBrush bBorder = rt.CreateSolidColorBrush(bd))
        {
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = rect, RadiusX = 6f, RadiusY = 6f }, bFill);
            Rect stroke = HairlineRect(rect, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = stroke, RadiusX = 6f - hw * 0.5f, RadiusY = 6f - hw * 0.5f }, bBorder, hw);
        }

        DrawFormattedText(rt, format, text, rect, fg, TextAlignment.Center);
    }

    private static void DrawSegmentedControl(
        ID2D1RenderTarget rt,
        IDWriteTextFormat labelFormat,
        Rect rawTrackRect,
        ReadOnlySpan<string> labels,
        int selectedIndex,
        int hoveredIndex,
        float cornerRadius,
        TrayFlyoutPalette p,
        float scale)
    {
        Rect trackRect = SnapRect(rawTrackRect, scale);
        using (ID2D1SolidColorBrush trackFill = rt.CreateSolidColorBrush(p.TrackBg))
        using (ID2D1SolidColorBrush trackBorder = rt.CreateSolidColorBrush(p.TrackBorder))
        {
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = trackRect, RadiusX = cornerRadius, RadiusY = cornerRadius }, trackFill);
            Rect stroke = HairlineRect(trackRect, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = stroke, RadiusX = cornerRadius - hw * 0.5f, RadiusY = cornerRadius - hw * 0.5f }, trackBorder, hw);
        }

        int count = labels.Length;
        float innerR = Math.Max(4f, cornerRadius - 2f);
        if (hoveredIndex >= 0 && hoveredIndex != selectedIndex)
        {
            Rect hovRect = SnapRect(TrayFlyoutLayout.GetSegmentThumbRect(trackRect, count, hoveredIndex), scale);
            using ID2D1SolidColorBrush hovBrush = rt.CreateSolidColorBrush(p.ControlHoverBg);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = hovRect, RadiusX = innerR, RadiusY = innerR }, hovBrush);
        }

        if (selectedIndex >= 0 && selectedIndex < count)
        {
            Rect activeRect = SnapRect(TrayFlyoutLayout.GetSegmentThumbRect(trackRect, count, selectedIndex), scale);
            using ID2D1SolidColorBrush activeFill = rt.CreateSolidColorBrush(p.ActivePillBg);
            using ID2D1SolidColorBrush activeBorder = rt.CreateSolidColorBrush(p.ActivePillBorder);
            rt.FillRoundedRectangle(new RoundedRectangle { Rect = activeRect, RadiusX = innerR, RadiusY = innerR }, activeFill);
            Rect stroke = HairlineRect(activeRect, scale, out float hw);
            rt.DrawRoundedRectangle(new RoundedRectangle { Rect = stroke, RadiusX = innerR - hw * 0.5f, RadiusY = innerR - hw * 0.5f }, activeBorder, hw);
        }

        // Keep uniform Regular weight on segment labels so Microsoft YaHei UI never shifts character width when selected
        for (int i = 0; i < count; i++)
        {
            Rect segRect = TrayFlyoutLayout.GetSegmentThumbRect(trackRect, count, i, pad: 2f);
            bool active = i == selectedIndex;
            Color4 fg = active || i == hoveredIndex ? p.PrimaryText : p.SecondaryText;
            DrawFormattedText(rt, labelFormat, labels[i], segRect, fg, TextAlignment.Center);
        }
    }

    private static void DrawCircularRefreshGlyph(
        ID2D1Factory d2dFactory,
        ID2D1RenderTarget rt,
        ID2D1StrokeStyle roundStroke,
        ID2D1SolidColorBrush brush,
        float cx,
        float cy,
        float radius,
        float strokeWidth)
    {
        using ID2D1PathGeometry arc = d2dFactory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = arc.Open())
        {
            Vector2 start = new(cx - radius * 0.707f, cy - radius * 0.707f);
            Vector2 end = new(cx - radius, cy + 0.5f);
            sink.BeginFigure(start, FigureBegin.Hollow);
            sink.AddArc(new ArcSegment
            {
                Point = end,
                Size = new Vortice.Mathematics.Size(radius, radius),
                RotationAngle = 0f,
                SweepDirection = Vortice.Direct2D1.SweepDirection.Clockwise,
                ArcSize = ArcSize.Large
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }
        rt.DrawGeometry(arc, brush, strokeWidth, roundStroke);
        float ax = cx - radius * 0.72f;
        float ay = cy - radius * 0.65f;
        float arm = radius * 0.56f;
        rt.DrawLine(new Vector2(ax, ay - arm), new Vector2(ax, ay), brush, strokeWidth, roundStroke);
        rt.DrawLine(new Vector2(ax, ay), new Vector2(ax + arm, ay), brush, strokeWidth, roundStroke);
    }

    private static ID2D1PathGeometry CreateTriangle(ID2D1Factory factory, Vector2 p0, Vector2 p1, Vector2 p2)
    {
        ID2D1PathGeometry geom = factory.CreatePathGeometry();
        using ID2D1GeometrySink sink = geom.Open();
        sink.BeginFigure(p0, FigureBegin.Filled);
        sink.AddLine(p1);
        sink.AddLine(p2);
        sink.EndFigure(FigureEnd.Closed);
        sink.Close();
        return geom;
    }

    private static float MeasureSingleLineWidth(IDWriteFactory dwrite, IDWriteTextFormat format, string text, float maxWidthDip)
    {
        TextAlignment prev = format.TextAlignment;
        format.TextAlignment = TextAlignment.Leading;
        try
        {
            using IDWriteTextLayout layout = dwrite.CreateTextLayout(text, format, Math.Max(16f, maxWidthDip), 40f);
            return layout.Metrics.WidthIncludingTrailingWhitespace;
        }
        finally
        {
            format.TextAlignment = prev;
        }
    }

    private static void DrawFormattedText(
        ID2D1RenderTarget rt,
        IDWriteTextFormat format,
        string text,
        Rect bounds,
        Color4 color,
        TextAlignment align)
    {
        if (string.IsNullOrEmpty(text) || bounds.Width <= 2f || bounds.Height <= 2f)
        {
            return;
        }

        format.TextAlignment = align;
        using ID2D1SolidColorBrush brush = rt.CreateSolidColorBrush(color);
        rt.DrawText(text, format, bounds, brush, DrawTextOptions.Clip);
    }

    private static Rect SnapRect(Rect r, float scale)
    {
        float left = MathF.Round(r.Left * scale) / scale;
        float top = MathF.Round(r.Top * scale) / scale;
        float right = MathF.Round(r.Right * scale) / scale;
        float bottom = MathF.Round(r.Bottom * scale) / scale;
        return new Rect(left, top, Math.Max(0f, right - left), Math.Max(0f, bottom - top));
    }

    private static Rect HairlineRect(Rect snappedOuter, float scale, out float hairlineDip)
    {
        hairlineDip = 1f / scale;
        float half = hairlineDip * 0.5f;
        return new Rect(
            snappedOuter.Left + half,
            snappedOuter.Top + half,
            Math.Max(0f, snappedOuter.Width - hairlineDip),
            Math.Max(0f, snappedOuter.Height - hairlineDip));
    }
}
