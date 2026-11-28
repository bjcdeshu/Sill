#nullable enable
using System;
using System.IO;
using Sill.Contracts;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Vortice.WIC;

namespace Sill.Overlay.Rendering;

/// <summary>
/// Decodes cover art via WIC (Vortice.WIC) with RWBG WOLED 85% luminance protection and extracts
/// a warm/pastel dominant accent color for the 5-bar symmetric audio spectrum.
/// </summary>
public static unsafe class CoverArtPaletteExtractor
{
    public const uint DefaultNeutralSpectrumArgb = 0xD9E4E6EC;      // Dark glass soft warm-white alpha 0.85
    public const uint DefaultLightNeutralSpectrumArgb = 0xCC2A2E38; // Light glass crisp deep slate alpha 0.80 (luma ~46 <= 110)

    public sealed record DecodedArtworkResult(
        byte[] PremultipliedBgraPixels,
        int Width,
        int Height,
        uint SpectrumAccentArgb,
        uint RawChromaAccentArgb = 0u);

    public static DecodedArtworkResult? TryDecodeThumbnailAndPalette(
        IWICImagingFactory wicFactory,
        ArtworkPayload? artwork,
        int targetSizePx = 64)
    {
        if (wicFactory is null || artwork?.EncodedBytes is not { Length: > 8 })
        {
            return null;
        }

        int size = Math.Clamp(targetSizePx, 16, 128);

        try
        {
            using var ms = new MemoryStream(artwork.EncodedBytes, writable: false);
            using IWICStream wicStream = wicFactory.CreateStream(ms);
            using IWICBitmapDecoder decoder = wicFactory.CreateDecoderFromStream(wicStream, DecodeOptions.CacheOnDemand);
            using IWICBitmapFrameDecode frame = decoder.GetFrame(0);
            using IWICBitmapScaler scaler = wicFactory.CreateBitmapScaler();
            scaler.Initialize(frame, (uint)size, (uint)size, Vortice.WIC.BitmapInterpolationMode.Fant);

            using IWICFormatConverter converter = wicFactory.CreateFormatConverter();
            converter.Initialize(
                scaler,
                PixelFormat.Format32bppPBGRA,
                BitmapDitherType.None,
                null,
                0.0,
                BitmapPaletteType.MedianCut);

            int stride = size * 4;
            byte[] pixels = new byte[stride * size];
            converter.CopyPixels((uint)stride, pixels);

            // Apply RWBG WOLED 88% luminance cap on bright pixels while sampling colorful pixels for accent
            double sumR = 0, sumG = 0, sumB = 0, sumW = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte b = pixels[i];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];
                byte a = pixels[i + 3];

                if (a > 32)
                {
                    // Sample straight color for accent palette before dimming
                    double invA = 255.0 / a;
                    double sr = Math.Min(255.0, r * invA);
                    double sg = Math.Min(255.0, g * invA);
                    double sb = Math.Min(255.0, b * invA);

                    double maxC = Math.Max(sr, Math.Max(sg, sb));
                    double minC = Math.Min(sr, Math.Min(sg, sb));
                    double chroma = (maxC - minC) / 255.0;
                    double luma = (0.2126 * sr + 0.7152 * sg + 0.0722 * sb) / 255.0;

                    // Prefer vibrant mid-tone colors over pure black/white borders
                    if (luma > 0.10 && luma < 0.94)
                    {
                        double weight = 0.25 + chroma * 2.4;
                        sumR += sr * weight;
                        sumG += sg * weight;
                        sumB += sb * weight;
                        sumW += weight;
                    }
                }

                // Cap WOLED thumbnail peak luminance (~88% scale)
                pixels[i] = (byte)((b * 224) >> 8);
                pixels[i + 1] = (byte)((g * 224) >> 8);
                pixels[i + 2] = (byte)((r * 224) >> 8);
            }

            uint rawChroma = artwork.SuggestedAccentArgb ?? ComputeVibrantChromaAccent(sumR, sumG, sumB, sumW);
            uint pastelDark = artwork.SuggestedAccentArgb ?? ComputePastelSpectrumAccent(sumR, sumG, sumB, sumW);
            return new DecodedArtworkResult(pixels, size, size, ClampSpectrumAccentForWoled(pastelDark), rawChroma);
        }
        catch
        {
            return null;
        }
    }

    public static uint ResolveSpectrumColorArgb(
        AppearanceSettings appearance,
        uint? extractedCoverAccentArgb,
        bool isLight = false)
    {
        if (isLight)
        {
            IslandTextColors lightText = SillTheme.ResolveIslandTextColors(appearance, isLight: true);
            return appearance.SpectrumAccent switch
            {
                AccentMode.NeutralGlass => DefaultLightNeutralSpectrumArgb,
                AccentMode.CustomArgb => ClampSpectrumAccentForLightGlass(lightText.SungArgb),
                _ => extractedCoverAccentArgb.HasValue && extractedCoverAccentArgb.Value != 0u
                    ? ClampSpectrumAccentForLightGlass(extractedCoverAccentArgb.Value)
                    : DefaultLightNeutralSpectrumArgb
            };
        }

        IslandTextColors darkText = SillTheme.ResolveIslandTextColors(appearance, isLight: false);
        return appearance.SpectrumAccent switch
        {
            AccentMode.NeutralGlass => DefaultNeutralSpectrumArgb,
            AccentMode.CustomArgb => ClampSpectrumAccentForWoled(darkText.SungArgb),
            _ => extractedCoverAccentArgb.HasValue && extractedCoverAccentArgb.Value != 0u
                ? ClampSpectrumAccentForWoled(extractedCoverAccentArgb.Value)
                : DefaultNeutralSpectrumArgb
        };
    }

    /// <summary>
    /// Darkens an extracted or custom accent color so Rec.709 luma &lt;= 110 on Light Liquid Glass (#F6F8FC),
    /// preserving rich hue chroma over bright backgrounds.
    /// </summary>
    public static uint ClampSpectrumAccentForLightGlass(uint argb)
    {
        double r = (byte)(argb >> 16);
        double g = (byte)(argb >> 8);
        double b = (byte)argb;

        double luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;

        // Gently boost chroma before darkening so pastel-shifted inputs stay vibrant rather than muddy gray
        r = Math.Clamp(luma + (r - luma) * 1.24, 0.0, 255.0);
        g = Math.Clamp(luma + (g - luma) * 1.24, 0.0, 255.0);
        b = Math.Clamp(luma + (b - luma) * 1.24, 0.0, 255.0);

        luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        if (luma > 110.0)
        {
            double scale = 110.0 / luma;
            r = Math.Floor(r * scale);
            g = Math.Floor(g * scale);
            b = Math.Floor(b * scale);
        }

        byte br = (byte)Math.Clamp((int)r, 0, 255);
        byte bg = (byte)Math.Clamp((int)g, 0, 255);
        byte bb = (byte)Math.Clamp((int)b, 0, 255);
        return (0xD9u << 24) | ((uint)br << 16) | ((uint)bg << 8) | bb;
    }

    public static uint ClampSpectrumAccentForWoled(uint argb)
    {
        byte r = (byte)(argb >> 16);
        byte g = (byte)(argb >> 8);
        byte b = (byte)argb;

        // Lift overly dark colors so spectrum bars stay legible against dark smoky glass,
        // and cap peak sRGB <= 240 for RWBG WOLED safety.
        double luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        if (luma < 145.0)
        {
            double boost = (155.0 - luma) / 255.0;
            r = (byte)Math.Clamp(r + (int)((235 - r) * boost), 0, 240);
            g = (byte)Math.Clamp(g + (int)((235 - g) * boost), 0, 240);
            b = (byte)Math.Clamp(b + (int)((240 - b) * boost), 0, 240);
        }

        r = Math.Min(r, (byte)240);
        g = Math.Min(g, (byte)240);
        b = Math.Min(b, (byte)242);
        return (0xE0u << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    private static uint ComputeVibrantChromaAccent(double sumR, double sumG, double sumB, double sumW)
    {
        if (sumW <= 0.001)
        {
            return DefaultLightNeutralSpectrumArgb;
        }

        int r = (int)Math.Clamp(Math.Round(sumR / sumW), 0.0, 255.0);
        int g = (int)Math.Clamp(Math.Round(sumG / sumW), 0.0, 255.0);
        int b = (int)Math.Clamp(Math.Round(sumB / sumW), 0.0, 255.0);
        return (0xE0u << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    private static uint ComputePastelSpectrumAccent(double sumR, double sumG, double sumB, double sumW)
    {
        if (sumW <= 0.001)
        {
            return DefaultNeutralSpectrumArgb;
        }

        double r = sumR / sumW;
        double g = sumG / sumW;
        double b = sumB / sumW;

        // Blend 32% toward warm ivory (238, 236, 242) for a restrained pastel Dynamic Island palette
        int pr = (int)Math.Clamp(r * 0.68 + 238.0 * 0.32, 110.0, 238.0);
        int pg = (int)Math.Clamp(g * 0.68 + 236.0 * 0.32, 110.0, 238.0);
        int pb = (int)Math.Clamp(b * 0.68 + 242.0 * 0.32, 115.0, 242.0);

        return (0xE0u << 24) | ((uint)pr << 16) | ((uint)pg << 8) | (uint)pb;
    }
}
