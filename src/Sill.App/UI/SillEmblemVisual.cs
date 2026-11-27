#nullable enable
using System;
using System.Windows;
using System.Windows.Media;

using WpfColor = System.Windows.Media.Color;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace Sill.App.UI;

/// <summary>
/// Resolution-independent vector Sill brand emblem (matching SillVectorIconFactory's signature
/// smoky dark monitor frame + flush-bottom Liquid Glass tab + 3-bar symmetric waveform).
/// </summary>
public sealed class SillEmblemVisual : FrameworkElement
{
    private static readonly LinearGradientBrush FrameBgBrush = CreateFrozenLinear(
        WpfColor.FromArgb(245, 28, 30, 38),
        WpfColor.FromArgb(252, 14, 15, 20));

    private static readonly SolidColorBrush FrameRimBrush = CreateFrozenSolid(WpfColor.FromArgb(72, 255, 255, 255));

    private static readonly RadialGradientBrush GlowBrush = CreateFrozenGlow();

    private static readonly LinearGradientBrush TabFillBrush = CreateFrozenLinear(
        WpfColor.FromArgb(215, 76, 132, 178),
        WpfColor.FromArgb(232, 34, 58, 86));

    private static readonly LinearGradientBrush OpenRimBrush = CreateFrozenLinear(
        WpfColor.FromArgb(230, 232, 248, 255),
        WpfColor.FromArgb(18, 232, 248, 255));

    private static readonly SolidColorBrush BarBrush = CreateFrozenSolid(WpfColor.FromArgb(245, 244, 248, 255));
    private static readonly SolidColorBrush UpperPillBrush = CreateFrozenSolid(WpfColor.FromArgb(115, 226, 232, 240));

    public SillEmblemVisual(double sizeDip = 22.0)
    {
        Width = sizeDip;
        Height = sizeDip;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);
        if (size <= 2)
        {
            return;
        }

        double s = size / 32.0;
        double pad = 1.5 * s;
        double frameSize = size - 2.0 * pad;
        double outerRadius = 7.5 * s;

        Rect frameRect = new(pad, pad, frameSize, frameSize);
        var frameGeom = new RectangleGeometry(frameRect, outerRadius, outerRadius);
        frameGeom.Freeze();

        var rimPen = new WpfPen(FrameRimBrush, Math.Max(1.0, 1.0 * s));
        dc.DrawGeometry(FrameBgBrush, rimPen, frameGeom);

        dc.PushClip(frameGeom);
        try
        {
            // Ambient cyan glow above bottom sill
            dc.DrawEllipse(GlowBrush, null, new WpfPoint(16.0 * s, 23.0 * s), 11.0 * s, 9.0 * s);

            // Signature Flush-Bottom Liquid Glass Tab
            double tabLeft = 5.5 * s;
            double tabWidth = size - 2.0 * tabLeft;
            double tabHeight = 10.5 * s;
            double tabTop = pad + frameSize - tabHeight;
            double tabTopRadius = 4.5 * s;

            StreamGeometry tabFillGeom = StudioRender.CreateTopOrBottomTabGeometry(
                new Rect(tabLeft, tabTop, tabWidth, tabHeight + 2.0 * s),
                topRadius: tabTopRadius,
                bottomRadius: 0.0);
            dc.DrawGeometry(TabFillBrush, null, tabFillGeom);

            // Open 3-edge arch rim
            var openArch = new StreamGeometry();
            using (StreamGeometryContext ctx = openArch.Open())
            {
                ctx.BeginFigure(new WpfPoint(tabLeft, tabTop + tabHeight), isFilled: false, isClosed: false);
                ctx.LineTo(new WpfPoint(tabLeft, tabTop + tabTopRadius), isStroked: true, isSmoothJoin: false);
                ctx.ArcTo(new WpfPoint(tabLeft + tabTopRadius, tabTop), new WpfSize(tabTopRadius, tabTopRadius), 0, false, SweepDirection.Clockwise, true, false);
                ctx.LineTo(new WpfPoint(tabLeft + tabWidth - tabTopRadius, tabTop), isStroked: true, isSmoothJoin: false);
                ctx.ArcTo(new WpfPoint(tabLeft + tabWidth, tabTop + tabTopRadius), new WpfSize(tabTopRadius, tabTopRadius), 0, false, SweepDirection.Clockwise, true, false);
                ctx.LineTo(new WpfPoint(tabLeft + tabWidth, tabTop + tabHeight), isStroked: true, isSmoothJoin: false);
            }
            openArch.Freeze();
            var archPen = new WpfPen(OpenRimBrush, Math.Max(1.0, 1.15 * s));
            dc.DrawGeometry(null, archPen, openArch);

            // 3 symmetric waveform bars
            double centerX = size * 0.5;
            double barCenterY = tabTop + tabHeight * 0.52;
            double barW = Math.Max(1.3, 1.8 * s);
            double barGap = 3.4 * s;
            ReadOnlySpan<double> barHeights = stackalloc double[] { 3.0 * s, 5.2 * s, 3.6 * s };

            for (int i = 0; i < barHeights.Length; i++)
            {
                double bx = centerX + (i - 1) * barGap - barW * 0.5;
                double bh = barHeights[i];
                double by = barCenterY - bh * 0.5;
                dc.DrawRoundedRectangle(BarBrush, null, new Rect(bx, by, barW, bh), barW * 0.5, barW * 0.5);
            }

            // Calm upper lyric line
            dc.DrawRoundedRectangle(UpperPillBrush, null, new Rect(9.5 * s, 10.0 * s, 13.0 * s, 2.1 * s), 1.05 * s, 1.05 * s);
        }
        finally
        {
            dc.Pop();
        }
    }

    private static SolidColorBrush CreateFrozenSolid(WpfColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush CreateFrozenLinear(WpfColor top, WpfColor bottom)
    {
        var b = new LinearGradientBrush(top, bottom, new WpfPoint(0, 0), new WpfPoint(0, 1));
        b.Freeze();
        return b;
    }

    private static RadialGradientBrush CreateFrozenGlow()
    {
        var b = new RadialGradientBrush
        {
            Center = new WpfPoint(0.5, 0.5),
            GradientOrigin = new WpfPoint(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(60, 125, 211, 252), 0.0));
        b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 125, 211, 252), 1.0));
        b.Freeze();
        return b;
    }
}
