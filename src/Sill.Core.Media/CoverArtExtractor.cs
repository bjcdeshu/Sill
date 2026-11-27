#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Sill.Contracts;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Sill.Core.Media;

public static class CoverArtExtractor
{
    private const int MaxArtworkBytes = 8 * 1024 * 1024;
    private const uint SampleSize = 32;

    // Default warm-pearl neutral fallback matching 240Hz RWBG WOLED peak white cap (<= sRGB 242)
    public const uint DefaultNeutralAccentArgb = 0xFFE6E2DD;

    public static async Task<ArtworkPayload?> TryReadArtworkAsync(
        IRandomAccessStreamReference? thumbnailReference,
        CancellationToken cancel)
    {
        if (thumbnailReference is null)
        {
            return null;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2500));

            using IRandomAccessStreamWithContentType stream =
                await thumbnailReference.OpenReadAsync().AsTask(timeoutCts.Token).ConfigureAwait(false);

            ulong rawSize = stream.Size;
            if (rawSize == 0 || rawSize > MaxArtworkBytes)
            {
                return null;
            }

            string? reportedMime = stream.ContentType;

            byte[] bytes;
            using (Stream managedStream = stream.AsStreamForRead())
            using (var ms = new MemoryStream((int)Math.Min(rawSize, 256 * 1024)))
            {
                await managedStream.CopyToAsync(ms, 16 * 1024, timeoutCts.Token).ConfigureAwait(false);
                bytes = ms.ToArray();
            }

            if (bytes.Length == 0 || bytes.Length > MaxArtworkBytes)
            {
                return null;
            }

            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes))[..32];
            string mimeType = ResolveMimeType(reportedMime, bytes);
            uint? accent = await TryExtractSuggestedAccentAsync(bytes, timeoutCts.Token).ConfigureAwait(false);

            return new ArtworkPayload(
                IdentityHash: hash,
                MimeType: mimeType,
                EncodedBytes: bytes,
                SuggestedAccentArgb: accent);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException or ObjectDisposedException or UnauthorizedAccessException or OperationCanceledException)
        {
            return null;
        }
    }

    public static async Task<uint?> TryExtractSuggestedAccentAsync(byte[] encodedBytes, CancellationToken cancel = default)
    {
        if (encodedBytes is null || encodedBytes.Length < 16)
        {
            return null;
        }

        try
        {
            using var memStream = new InMemoryRandomAccessStream();
            await memStream.WriteAsync(encodedBytes.AsBuffer()).AsTask(cancel).ConfigureAwait(false);
            memStream.Seek(0);

            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(memStream).AsTask(cancel).ConfigureAwait(false);
            var transform = new BitmapTransform
            {
                ScaledWidth = SampleSize,
                ScaledHeight = SampleSize,
                InterpolationMode = BitmapInterpolationMode.Linear
            };

            PixelDataProvider pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Rgba8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(cancel).ConfigureAwait(false);

            byte[] rgba = pixelData.DetachPixelData();
            return ExtractSuggestedAccentFromRgba(rgba, (int)SampleSize, (int)SampleSize);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts a dominant warm/pastel WOLED-safe accent color (0xFFRRGGBB, max channel &lt;= 242)
    /// from raw 8-bit RGBA pixels.
    /// </summary>
    public static uint ExtractSuggestedAccentFromRgba(ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgbaPixels.Length < 4)
        {
            return DefaultNeutralAccentArgb;
        }

        const int HueBuckets = 24;
        Span<double> bucketWeights = stackalloc double[HueBuckets];
        Span<double> bucketR = stackalloc double[HueBuckets];
        Span<double> bucketG = stackalloc double[HueBuckets];
        Span<double> bucketB = stackalloc double[HueBuckets];

        double neutralWeight = 0;
        double neutralR = 0;
        double neutralG = 0;
        double neutralB = 0;

        int pixelCount = Math.Min(width * height, rgbaPixels.Length / 4);
        for (int i = 0; i < pixelCount; i++)
        {
            int idx = i * 4;
            byte rByte = rgbaPixels[idx];
            byte gByte = rgbaPixels[idx + 1];
            byte bByte = rgbaPixels[idx + 2];
            byte aByte = rgbaPixels[idx + 3];

            if (aByte < 128)
            {
                continue;
            }

            double r = rByte / 255.0;
            double g = gByte / 255.0;
            double b = bByte / 255.0;

            RgbToHsl(r, g, b, out double hDeg, out double s, out double l);

            // Reject letterbox blacks and clipped specular highlights
            if (l < 0.08 || l > 0.95)
            {
                continue;
            }

            if (s < 0.08)
            {
                double nw = 1.0 - Math.Abs(l - 0.55);
                neutralWeight += nw;
                neutralR += r * nw;
                neutralG += g * nw;
                neutralB += b * nw;
                continue;
            }

            int bucket = (int)Math.Floor(hDeg / (360.0 / HueBuckets)) % HueBuckets;
            if (bucket < 0)
            {
                bucket += HueBuckets;
            }

            // Favor rich mid-luminance colorful regions + gentle warm-pastel bias (amber/coral/rose/gold 0..65° & 315..360°)
            double midLightnessFactor = 1.0 - Math.Min(0.75, Math.Abs(l - 0.52) * 1.35);
            double satFactor = 0.35 + Math.Sqrt(s) * 0.85;
            double warmBias = (hDeg <= 65.0 || hDeg >= 315.0) ? 1.18 : 1.0;
            double weight = satFactor * midLightnessFactor * warmBias;

            bucketWeights[bucket] += weight;
            bucketR[bucket] += r * weight;
            bucketG[bucket] += g * weight;
            bucketB[bucket] += b * weight;
        }

        int bestBucket = -1;
        double bestScore = 0.0;
        for (int b = 0; b < HueBuckets; b++)
        {
            int prev = (b - 1 + HueBuckets) % HueBuckets;
            int next = (b + 1) % HueBuckets;
            // Smooth across immediate neighboring hue bins so split boundary hues still win cleanly
            double neighborhoodScore = bucketWeights[b] + 0.35 * (bucketWeights[prev] + bucketWeights[next]);
            if (bucketWeights[b] > 0.0 && neighborhoodScore > bestScore)
            {
                bestScore = neighborhoodScore;
                bestBucket = b;
            }
        }

        if (bestBucket < 0)
        {
            if (neutralWeight <= 0.0)
            {
                return DefaultNeutralAccentArgb;
            }

            // Monochrome / B&W cover art: produce a soft warm-tinted pearl gray
            double avgL = ((neutralR + neutralG + neutralB) / (3.0 * neutralWeight));
            double targetGray = Math.Clamp(0.76 + (avgL - 0.5) * 0.12, 0.70, 0.88);
            byte gr = ClampWoledByte(targetGray * 255.0 + 4.0);
            byte gg = ClampWoledByte(targetGray * 255.0 + 1.0);
            byte gb = ClampWoledByte(targetGray * 255.0 - 3.0);
            return 0xFF000000u | ((uint)gr << 16) | ((uint)gg << 8) | gb;
        }

        int pBucket = (bestBucket - 1 + HueBuckets) % HueBuckets;
        int nBucket = (bestBucket + 1) % HueBuckets;
        double totalW = bucketWeights[bestBucket] + 0.25 * (bucketWeights[pBucket] + bucketWeights[nBucket]);
        double meanR = (bucketR[bestBucket] + 0.25 * (bucketR[pBucket] + bucketR[nBucket])) / totalW;
        double meanG = (bucketG[bestBucket] + 0.25 * (bucketG[pBucket] + bucketG[nBucket])) / totalW;
        double meanB = (bucketB[bestBucket] + 0.25 * (bucketB[pBucket] + bucketB[nBucket])) / totalW;

        RgbToHsl(meanR, meanG, meanB, out double winH, out double winS, out double winL);

        // Remap into refined pastel-warm WOLED envelope:
        // - Saturation in [0.40, 0.68] (vivid enough to feel musical, pastel enough to avoid neon glare)
        // - Lightness in [0.68, 0.78] (high readability over dark rgba(22,22,26,0.54) Liquid Glass)
        double pastelS = Math.Clamp(0.40 + winS * 0.34, 0.40, 0.68);
        double pastelL = Math.Clamp(0.68 + (winL - 0.5) * 0.18, 0.68, 0.78);

        HslToRgb(winH, pastelS, pastelL, out double outR, out double outG, out double outB);
        byte rOut = ClampWoledByte(outR * 255.0);
        byte gOut = ClampWoledByte(outG * 255.0);
        byte bOut = ClampWoledByte(outB * 255.0);

        return 0xFF000000u | ((uint)rOut << 16) | ((uint)gOut << 8) | bOut;
    }

    public static string ResolveMimeType(string? reportedMimeType, ReadOnlySpan<byte> bytes)
    {
        if (!string.IsNullOrWhiteSpace(reportedMimeType) &&
            reportedMimeType.Contains('/', StringComparison.Ordinal))
        {
            return reportedMimeType.Trim();
        }

        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return "image/png";
        }

        if (bytes.Length >= 3 &&
            bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return "image/webp";
        }

        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            return "image/bmp";
        }

        return "application/octet-stream";
    }

    private static byte ClampWoledByte(double channel255)
    {
        // Cap peak channel at sRGB 242 (0xF2) per RWBG WOLED subpixel hardening spec
        int rounded = (int)Math.Round(channel255);
        return (byte)Math.Clamp(rounded, 0, 242);
    }

    private static void RgbToHsl(double r, double g, double b, out double hDeg, out double s, out double l)
    {
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        l = (max + min) * 0.5;

        double d = max - min;
        if (d < 1e-6)
        {
            hDeg = 0.0;
            s = 0.0;
            return;
        }

        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

        double h;
        if (max == r)
        {
            h = ((g - b) / d) + (g < b ? 6.0 : 0.0);
        }
        else if (max == g)
        {
            h = ((b - r) / d) + 2.0;
        }
        else
        {
            h = ((r - g) / d) + 4.0;
        }

        hDeg = h * 60.0;
    }

    private static void HslToRgb(double hDeg, double s, double l, out double r, out double g, out double b)
    {
        if (s <= 1e-6)
        {
            r = g = b = l;
            return;
        }

        double q = l < 0.5 ? l * (1.0 + s) : l + s - l * s;
        double p = 2.0 * l - q;
        double hk = ((hDeg % 360.0) + 360.0) % 360.0 / 360.0;

        r = HueToRgb(p, q, hk + (1.0 / 3.0));
        g = HueToRgb(p, q, hk);
        b = HueToRgb(p, q, hk - (1.0 / 3.0));
    }

    private static double HueToRgb(double p, double q, double t)
    {
        if (t < 0.0) t += 1.0;
        if (t > 1.0) t -= 1.0;
        if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
        if (t < 1.0 / 2.0) return q;
        if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
        return p;
    }
}
