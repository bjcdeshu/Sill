#nullable enable
using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sill.App.Branding;

namespace Sill.App.UI;

/// <summary>
/// Device-pixel-snapped Sill brand emblem backed directly by <see cref="SillVectorIconFactory"/>
/// and <see cref="SillIconGeometry"/> (Product Icon #1: squircle dark slate-indigo base + subtle light outer rim
/// + flush-bottom luminous cyan Liquid Glass sill tab + open 3-edge white specular arch + 3 strictly symmetric
/// whole-pixel soundbars). Guarantees 1:1 visual and optical identity across Tray Icon, Flyout, and Studio.
/// </summary>
public sealed class SillEmblemVisual : FrameworkElement
{
    private static readonly ConcurrentDictionary<int, BitmapSource> FrozenFramesByDevicePx = new();

    public SillEmblemVisual(double sizeDip = 22.0)
    {
        Width = sizeDip;
        Height = sizeDip;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double sizeDip = Math.Min(ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);
        if (sizeDip <= 2)
        {
            return;
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double scale = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        int targetPx = Math.Clamp((int)Math.Round(sizeDip * scale), 16, 128);
        double alignedDip = targetPx / scale;

        BitmapSource frame = FrozenFramesByDevicePx.GetOrAdd(targetPx, RenderFrozenBitmapSource);
        dc.DrawImage(frame, new Rect(0, 0, alignedDip, alignedDip));
    }

    private static BitmapSource RenderFrozenBitmapSource(int pixelSize)
    {
        using Bitmap bmp = SillVectorIconFactory.RenderVectorBitmap(pixelSize, dimmed: false);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        ms.Position = 0;

        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }
}
