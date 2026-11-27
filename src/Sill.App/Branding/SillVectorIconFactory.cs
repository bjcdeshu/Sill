#nullable enable
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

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
/// Renders crisp DPI-scaled programmatic vector icons featuring Sill's signature
/// bottom-anchored Liquid Glass tab motif with zero GDI handle leaks.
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
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.Clear(Color.Transparent);

        float s = size / 32f;
        float pad = 1.5f * s;
        float frameSize = size - 2f * pad;
        float outerRadius = 7.5f * s;

        // 1. Outer smoky dark glass monitor frame
        using (GraphicsPath outerPath = CreateRoundedRect(pad, pad, frameSize, frameSize, outerRadius))
        {
            using var bgBrush = new LinearGradientBrush(
                new PointF(0, pad),
                new PointF(0, pad + frameSize),
                dimmed ? Color.FromArgb(220, 30, 31, 36) : Color.FromArgb(245, 28, 30, 38),
                dimmed ? Color.FromArgb(230, 18, 19, 22) : Color.FromArgb(252, 14, 15, 20));
            g.FillPath(bgBrush, outerPath);

            using var rimPen = new Pen(
                dimmed ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(72, 255, 255, 255),
                Math.Max(1f, 1.0f * s));
            g.DrawPath(rimPen, outerPath);

            // Clip interior to monitor frame so the bottom Sill tab anchors flush at the bezel!
            g.SetClip(outerPath, CombineMode.Intersect);

            // Subtle ambient glow above the bottom sill
            if (!dimmed)
            {
                using var glowPath = new GraphicsPath();
                RectangleF glowRect = new(5f * s, 14f * s, 22f * s, 18f * s);
                glowPath.AddEllipse(glowRect);
                using var glowBrush = new PathGradientBrush(glowPath)
                {
                    CenterColor = Color.FromArgb(56, 125, 211, 252),
                    SurroundColors = new[] { Color.FromArgb(0, 125, 211, 252) }
                };
                g.FillPath(glowBrush, glowPath);
            }

            // 2. Signature Flush-Bottom Liquid Glass Tab (Candidate A motif!)
            float tabLeft = 5.5f * s;
            float tabWidth = size - 2f * tabLeft;
            float tabHeight = 10.5f * s;
            float tabTop = pad + frameSize - tabHeight;
            float tabTopRadius = 4.5f * s;

            using GraphicsPath tabFillPath = CreateTopRoundedTab(tabLeft, tabTop, tabWidth, tabHeight + 2f * s, tabTopRadius);
            using var tabBrush = new LinearGradientBrush(
                new PointF(0, tabTop),
                new PointF(0, tabTop + tabHeight),
                dimmed ? Color.FromArgb(140, 68, 72, 82) : Color.FromArgb(215, 76, 132, 178),
                dimmed ? Color.FromArgb(165, 36, 38, 44) : Color.FromArgb(230, 34, 58, 86));
            g.FillPath(tabBrush, tabFillPath);

            // Open 3-edge specular hairline along top arch & sides (no bottom border!)
            using GraphicsPath openRimPath = CreateOpenTopArchPath(tabLeft, tabTop, tabWidth, tabHeight, tabTopRadius);
            using var openRimBrush = new LinearGradientBrush(
                new PointF(0, tabTop),
                new PointF(0, tabTop + tabHeight),
                dimmed ? Color.FromArgb(95, 220, 225, 235) : Color.FromArgb(230, 232, 248, 255),
                Color.FromArgb(18, 232, 248, 255));
            using var openRimPen = new Pen(openRimBrush, Math.Max(1f, 1.15f * s));
            g.DrawPath(openRimPen, openRimPath);

            // Crisp symmetric lyric/waveform bars inside the glass tab + subtle horizon line above
            Color barColor = dimmed
                ? Color.FromArgb(135, 200, 204, 212)
                : Color.FromArgb(245, 244, 248, 255);
            using var barBrush = new SolidBrush(barColor);

            float centerX = size * 0.5f;
            float barCenterY = tabTop + tabHeight * 0.52f;
            float barW = Math.Max(1.4f, 1.8f * s);
            float barGap = 3.4f * s;
            float[] barHeights = { 3.0f * s, 5.2f * s, 3.6f * s };

            for (int i = 0; i < barHeights.Length; i++)
            {
                float bx = centerX + (i - 1) * barGap - barW * 0.5f;
                float bh = barHeights[i];
                float by = barCenterY - bh * 0.5f;
                using GraphicsPath barPath = CreateRoundedRect(bx, by, barW, bh, barW * 0.5f);
                g.FillPath(barBrush, barPath);
            }

            // Subtle minimal lyric cadence line floating calmly in upper dark space
            using var upperLineBrush = new SolidBrush(
                dimmed ? Color.FromArgb(60, 180, 184, 194) : Color.FromArgb(115, 226, 232, 240));
            using GraphicsPath upperPill = CreateRoundedRect(9.5f * s, 10.0f * s, 13.0f * s, 2.1f * s, 1.05f * s);
            g.FillPath(upperLineBrush, upperPill);

            g.ResetClip();
        }

        return bmp;
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d = Math.Min(Math.Min(w, h), r * 2f);
        if (d <= 0.01f)
        {
            path.AddRectangle(new RectangleF(x, y, w, h));
            return path;
        }

        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static GraphicsPath CreateTopRoundedTab(float x, float y, float w, float h, float topRadius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(Math.Min(w, h), topRadius * 2f);
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddLine(x + w, y + d * 0.5f, x + w, y + h);
        path.AddLine(x + w, y + h, x, y + h);
        path.CloseFigure();
        return path;
    }

    private static GraphicsPath CreateOpenTopArchPath(float x, float y, float w, float h, float topRadius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(Math.Min(w, h), topRadius * 2f);
        path.AddLine(x, y + h, x, y + d * 0.5f);
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddLine(x + w, y + d * 0.5f, x + w, y + h);
        return path;
    }
}
