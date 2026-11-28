#nullable enable
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.WIC;

namespace Sill.App.Branding;

public sealed class SafeIconHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public SafeIconHandle() : base(ownsHandle: true)
    {
    }

    public SafeIconHandle(IntPtr existingHandle, bool ownsHandle = true) : base(ownsHandle)
    {
        SetHandle(existingHandle);
    }

    protected override bool ReleaseHandle() => DestroyIcon(handle);
}

/// <summary>
/// Renders crisp DPI-scaled vector icons for Sill Product Icon Candidate #1 using Direct2D1 + WIC
/// premultiplied software rasterization (analytical radial glow, zero GDI+ edge fringing, and
/// exact integer pixel-hinted soundbar columns at small/intermediate tray sizes).
/// </summary>
public static class SillVectorIconFactory
{
    public static SafeIconHandle CreateTrayIcon(int pixelSize = 32, bool dimmed = false)
    {
        int size = Math.Clamp(pixelSize, 16, 256);
        using Bitmap bitmap = RenderVectorBitmap(size, dimmed);
        IntPtr rawHicon = bitmap.GetHicon();
        if (rawHicon == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create Win32 HICON for Sill vector icon.");
        }
        return new SafeIconHandle(rawHicon, ownsHandle: true);
    }

    public static Bitmap RenderVectorBitmap(int size, bool dimmed = false)
    {
        int clampedSize = Math.Clamp(size, 12, 512);
        SillIconLayout l = SillIconGeometry.Resolve(clampedSize);
        SillIconPalette pal = SillIconPalette.ForState(dimmed);

        using ID2D1Factory1 d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
        using var wicFactory = new IWICImagingFactory();
        using IWICBitmap wicBitmap = wicFactory.CreateBitmap(
            (uint)clampedSize,
            (uint)clampedSize,
            Vortice.WIC.PixelFormat.Format32bppPBGRA,
            BitmapCreateCacheOption.CacheOnLoad);

        var rtProps = new RenderTargetProperties(
            RenderTargetType.Software,
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f,
            RenderTargetUsage.None,
            FeatureLevel.Default);

        using ID2D1RenderTarget rt = d2dFactory.CreateWicBitmapRenderTarget(wicBitmap, rtProps);
        rt.BeginDraw();
        rt.AntialiasMode = AntialiasMode.PerPrimitive;
        rt.Clear(new Color4(0f, 0f, 0f, 0f));

        float cx = clampedSize * 0.5f;
        var baseRound = new RoundedRectangle
        {
            Rect = new Rect(l.BaseLeft, l.BaseTop, l.BaseWidth, l.BaseHeight),
            RadiusX = l.BaseRadius,
            RadiusY = l.BaseRadius
        };

        // 1. Squircle dark slate-indigo base
        using (ID2D1GradientStopCollection baseStops = rt.CreateGradientStopCollection(new[]
        {
            new GradientStop { Position = 0f, Color = ToColor4(pal.BaseTopArgb) },
            new GradientStop { Position = 1f, Color = ToColor4(pal.BaseBottomArgb) }
        }))
        using (ID2D1LinearGradientBrush baseBrush = rt.CreateLinearGradientBrush(
            new LinearGradientBrushProperties
            {
                StartPoint = new Vector2(cx, l.BaseTop),
                EndPoint = new Vector2(cx, l.BaseBottom)
            },
            baseStops))
        {
            rt.FillRoundedRectangle(baseRound, baseBrush);
        }

        // Clip interior to squircle base so both the outer rim and the flush-bottom Sill tab anchor cleanly
        using ID2D1RoundedRectangleGeometry clipGeom = d2dFactory.CreateRoundedRectangleGeometry(baseRound);
        using ID2D1Layer clipLayer = rt.CreateLayer(null);
        var layerParams = new LayerParameters
        {
            ContentBounds = baseRound.Rect,
            GeometricMask = clipGeom,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1f
        };
        rt.PushLayer(layerParams, clipLayer);
        try
        {
            // 2. Subtle light outer rim drawn BEFORE the flush-bottom sill tab so the cyan sill reaches
            //    the bottom edge cleanly with zero grey rim line cutting across the bottom tab!
            float rimHalf = l.OuterRimWidth * 0.5f;
            var rimRound = new RoundedRectangle
            {
                Rect = new Rect(
                    l.BaseLeft + rimHalf,
                    l.BaseTop + rimHalf,
                    Math.Max(2f, l.BaseWidth - l.OuterRimWidth),
                    Math.Max(2f, l.BaseHeight - l.OuterRimWidth)),
                RadiusX = Math.Max(0.8f, l.BaseRadius - rimHalf),
                RadiusY = Math.Max(0.8f, l.BaseRadius - rimHalf)
            };

            using (ID2D1GradientStopCollection rimStops = rt.CreateGradientStopCollection(new[]
            {
                new GradientStop { Position = 0f, Color = ToColor4(pal.OuterRimTopArgb) },
                new GradientStop { Position = 1f, Color = ToColor4(pal.OuterRimBottomArgb) }
            }))
            using (ID2D1LinearGradientBrush rimBrush = rt.CreateLinearGradientBrush(
                new LinearGradientBrushProperties
                {
                    StartPoint = new Vector2(cx, l.BaseTop),
                    EndPoint = new Vector2(cx, l.BaseBottom)
                },
                rimStops))
            {
                rt.DrawRoundedRectangle(rimRound, rimBrush, l.OuterRimWidth);
            }

            // 3. Analytical symmetric cyan ambient glow above the bottom sill tab (>= 28px only so 16-24px stay crisp)
            if (!dimmed && pal.GlowCenterArgb != 0u && clampedSize >= 28)
            {
                float s = clampedSize / 32f;
                Vector2 glowCenter = new(cx, l.TabTop + 2.5f * s);
                float rx = l.BaseWidth * 0.42f;
                float ry = l.TabHeight * 0.68f;
                using ID2D1GradientStopCollection glowStops = rt.CreateGradientStopCollection(new[]
                {
                    new GradientStop { Position = 0f, Color = ToColor4(pal.GlowCenterArgb) },
                    new GradientStop { Position = 1f, Color = new Color4(125f / 255f, 211f / 255f, 252f / 255f, 0f) }
                });
                using ID2D1RadialGradientBrush glowBrush = rt.CreateRadialGradientBrush(
                    new RadialGradientBrushProperties
                    {
                        Center = glowCenter,
                        GradientOriginOffset = Vector2.Zero,
                        RadiusX = rx,
                        RadiusY = ry
                    },
                    glowStops);
                rt.FillEllipse(new Ellipse(glowCenter, rx, ry), glowBrush);
            }

            // 4. Flush-bottom luminous cyan Liquid Glass sill tab
            float bleed = Math.Max(2f, clampedSize * 0.10f);
            using (ID2D1PathGeometry tabGeom = CreateTopRoundedTabGeometry(
                d2dFactory,
                l.TabLeft,
                l.TabTop,
                l.TabWidth,
                l.TabHeight + bleed,
                l.TabTopRadius,
                closed: true))
            using (ID2D1GradientStopCollection tabStops = rt.CreateGradientStopCollection(new[]
            {
                new GradientStop { Position = 0f, Color = ToColor4(pal.SillTabTopArgb) },
                new GradientStop { Position = 1f, Color = ToColor4(pal.SillTabBottomArgb) }
            }))
            using (ID2D1LinearGradientBrush tabBrush = rt.CreateLinearGradientBrush(
                new LinearGradientBrushProperties
                {
                    StartPoint = new Vector2(cx, l.TabTop),
                    EndPoint = new Vector2(cx, l.BaseBottom)
                },
                tabStops))
            {
                rt.FillGeometry(tabGeom, tabBrush);
            }

            // 5. Open 3-edge white specular arch along top & sides (at 16px, fade side strokes early so top rim stays clean)
            float archHalf = l.ArchStrokeWidth * 0.5f;
            uint topArchArgb = clampedSize <= 16 && !dimmed ? 0xBDFFFFFFu : pal.OpenArchTopArgb;
            uint botArchArgb = clampedSize <= 16 ? (pal.OpenArchBottomArgb & 0x00FFFFFFu) : pal.OpenArchBottomArgb;
            float fadeStopPos = clampedSize <= 16 ? 0.38f : 1.0f;

            using (ID2D1PathGeometry archGeom = CreateTopRoundedTabGeometry(
                d2dFactory,
                l.TabLeft + archHalf,
                l.TabTop + archHalf,
                Math.Max(2f, l.TabWidth - l.ArchStrokeWidth),
                l.TabHeight + bleed,
                Math.Max(0.8f, l.TabTopRadius - archHalf),
                closed: false))
            using (ID2D1GradientStopCollection archStops = rt.CreateGradientStopCollection(new[]
            {
                new GradientStop { Position = 0f, Color = ToColor4(topArchArgb) },
                new GradientStop { Position = fadeStopPos, Color = ToColor4(botArchArgb) }
            }))
            using (ID2D1LinearGradientBrush archBrush = rt.CreateLinearGradientBrush(
                new LinearGradientBrushProperties
                {
                    StartPoint = new Vector2(cx, l.TabTop),
                    EndPoint = new Vector2(cx, l.BaseBottom)
                },
                archStops))
            {
                rt.DrawGeometry(archGeom, archBrush, l.ArchStrokeWidth);
            }

            // 6. 3 strictly symmetric [short, tall, short] deep-navy soundbars (fully opaque on small/intermediate sizes)
            uint barArgb = (!dimmed && clampedSize < 64) ? (pal.BarArgb | 0xFF000000u) : pal.BarArgb;
            using (ID2D1SolidColorBrush barBrush = rt.CreateSolidColorBrush(ToColor4(barArgb)))
            {
                ReadOnlySpan<SillIconBarSpec> bars = stackalloc SillIconBarSpec[]
                {
                    l.LeftBar,
                    l.CenterBar,
                    l.RightBar
                };

                if (l.PixelHintedBars)
                {
                    AntialiasMode prevAa = rt.AntialiasMode;
                    rt.AntialiasMode = AntialiasMode.Aliased;
                    try
                    {
                        for (int i = 0; i < bars.Length; i++)
                        {
                            SillIconBarSpec b = bars[i];
                            float bx = MathF.Round(b.X);
                            float by = MathF.Round(b.Y);
                            float bw = MathF.Max(1f, MathF.Round(b.Width));
                            float bh = MathF.Max(1f, MathF.Round(b.Height));
                            rt.FillRectangle(new Rect(bx, by, bw, bh), barBrush);
                        }
                    }
                    finally
                    {
                        rt.AntialiasMode = prevAa;
                    }
                }
                else
                {
                    for (int i = 0; i < bars.Length; i++)
                    {
                        SillIconBarSpec b = bars[i];
                        rt.FillRoundedRectangle(
                            new RoundedRectangle
                            {
                                Rect = new Rect(b.X, b.Y, b.Width, b.Height),
                                RadiusX = b.CornerRadius,
                                RadiusY = b.CornerRadius
                            },
                            barBrush);
                    }
                }
            }
        }
        finally
        {
            rt.PopLayer();
        }

        rt.EndDraw().CheckError();

        // Convert premultiplied PBGRA from WIC into straight Format32bppArgb for Win32 .ico DIBs & GetHicon()
        int stride = clampedSize * 4;
        byte[] pbgra = new byte[stride * clampedSize];
        wicBitmap.CopyPixels((uint)stride, pbgra);

        // Enforce exact 0-LSB bilateral symmetry in premultiplied space (eliminates D2D clockwise Bezier 1/32px bias)
        int halfW = clampedSize / 2;
        for (int y = 0; y < clampedSize; y++)
        {
            int rowOff = y * stride;
            for (int x = 0; x < halfW; x++)
            {
                int li = rowOff + x * 4;
                int ri = rowOff + (clampedSize - 1 - x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    byte avg = (byte)((pbgra[li + c] + pbgra[ri + c] + 1) >> 1);
                    pbgra[li + c] = avg;
                    pbgra[ri + c] = avg;
                }
            }
        }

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
                pbgra[i] = (byte)Math.Min(255, (pbgra[i] * 255 + (a >> 1)) / a);
                pbgra[i + 1] = (byte)Math.Min(255, (pbgra[i + 1] * 255 + (a >> 1)) / a);
                pbgra[i + 2] = (byte)Math.Min(255, (pbgra[i + 2] * 255 + (a >> 1)) / a);
            }
        }

        var outBmp = new Bitmap(clampedSize, clampedSize, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        outBmp.SetResolution(96f, 96f);
        BitmapData locked = outBmp.LockBits(
            new System.Drawing.Rectangle(0, 0, clampedSize, clampedSize),
            ImageLockMode.WriteOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < clampedSize; y++)
            {
                Marshal.Copy(pbgra, y * stride, IntPtr.Add(locked.Scan0, y * locked.Stride), stride);
            }
        }
        finally
        {
            outBmp.UnlockBits(locked);
        }

        return outBmp;
    }

    private static ID2D1PathGeometry CreateTopRoundedTabGeometry(
        ID2D1Factory factory,
        float x,
        float y,
        float w,
        float h,
        float topRadius,
        bool closed)
    {
        float rad = Math.Clamp(topRadius, 0.5f, Math.Min(w * 0.5f, h));
        ID2D1PathGeometry geom = factory.CreatePathGeometry();
        using ID2D1GeometrySink sink = geom.Open();
        sink.BeginFigure(new Vector2(x, y + h), closed ? FigureBegin.Filled : FigureBegin.Hollow);
        sink.AddLine(new Vector2(x, y + rad));
        sink.AddArc(new ArcSegment
        {
            Point = new Vector2(x + rad, y),
            Size = new Vortice.Mathematics.Size(rad, rad),
            RotationAngle = 0f,
            SweepDirection = SweepDirection.Clockwise,
            ArcSize = ArcSize.Small
        });
        sink.AddLine(new Vector2(x + w - rad, y));
        sink.AddArc(new ArcSegment
        {
            Point = new Vector2(x + w, y + rad),
            Size = new Vortice.Mathematics.Size(rad, rad),
            RotationAngle = 0f,
            SweepDirection = SweepDirection.Clockwise,
            ArcSize = ArcSize.Small
        });
        sink.AddLine(new Vector2(x + w, y + h));
        sink.EndFigure(closed ? FigureEnd.Closed : FigureEnd.Open);
        sink.Close();
        return geom;
    }

    private static Color4 ToColor4(uint argb) => new(
        ((argb >> 16) & 0xFF) / 255f,
        ((argb >> 8) & 0xFF) / 255f,
        (argb & 0xFF) / 255f,
        ((argb >> 24) & 0xFF) / 255f);
}
