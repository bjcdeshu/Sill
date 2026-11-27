#nullable enable
using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

using WpfPoint = System.Windows.Point;

namespace Sill.App.UI;

/// <summary>
/// Shared DPI pixel-snapping, smooth KeySpline animation helpers, and keyboard-only focus tracking
/// for custom OnRender Studio controls.
/// </summary>
public static class StudioRender
{
    public const int DurFastMs = 120;
    public const int DurNormalMs = 180;
    public const int DurStageMs = 260;

    public static bool AnimationsEnabled => SystemParameters.ClientAreaAnimation;

    public static readonly DependencyProperty IsKeyboardFocusModeProperty =
        DependencyProperty.RegisterAttached(
            "IsKeyboardFocusMode",
            typeof(bool),
            typeof(StudioRender),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetIsKeyboardFocusMode(DependencyObject obj) =>
        (bool)obj.GetValue(IsKeyboardFocusModeProperty);

    public static void SetIsKeyboardFocusMode(DependencyObject obj, bool value) =>
        obj.SetValue(IsKeyboardFocusModeProperty, value);

    public static double GetDpiScale(Visual visual)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(visual);
        return dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    }

    public static double Snap(double value, double dpiScale)
    {
        if (dpiScale <= 0)
        {
            return value;
        }
        return Math.Round(value * dpiScale) / dpiScale;
    }

    public static Rect SnapHairlineRect(Rect rect, double dpiScale, double penThickness = 1.0)
    {
        double half = penThickness * 0.5;
        double left = Snap(rect.Left, dpiScale) + half;
        double top = Snap(rect.Top, dpiScale) + half;
        double right = Snap(rect.Right, dpiScale) - half;
        double bottom = Snap(rect.Bottom, dpiScale) - half;
        return new Rect(
            left,
            top,
            Math.Max(0.0, right - left),
            Math.Max(0.0, bottom - top));
    }

    public static void SetDirect(UIElement element, DependencyProperty dp, double value)
    {
        element.BeginAnimation(dp, null);
        element.SetValue(dp, value);
    }

    public static void Animate(
        UIElement element,
        DependencyProperty dp,
        double to,
        int durationMs = DurNormalMs,
        bool evadeOutCurve = false)
    {
        if (!AnimationsEnabled || durationMs <= 0 || !element.IsVisible)
        {
            SetDirect(element, dp, to);
            return;
        }

        double current = (double)element.GetValue(dp);
        if (Math.Abs(current - to) < 0.0005)
        {
            SetDirect(element, dp, to);
            return;
        }

        // Set underlying base value first and run FillBehavior.Stop so subsequent direct sets are never masked
        element.SetValue(dp, to);

        var spline = evadeOutCurve
            ? new KeySpline(0.32, 0.0, 0.24, 1.0)
            : new KeySpline(0.22, 1.0, 0.36, 1.0);

        var keyFrame = new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs)), spline);
        var anim = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(durationMs),
            FillBehavior = FillBehavior.Stop
        };
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(current, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(keyFrame);

        Timeline.SetDesiredFrameRate(anim, 60);
        element.BeginAnimation(dp, anim);
    }

    public static void DrawKeyboardFocusRing(DrawingContext dc, UIElement element, Rect bounds, double cornerRadius)
    {
        if (!element.IsKeyboardFocused || !GetIsKeyboardFocusMode(element))
        {
            return;
        }

        Rect ringRect = new(
            bounds.Left - 2.0,
            bounds.Top - 2.0,
            bounds.Width + 4.0,
            bounds.Height + 4.0);
        dc.DrawRoundedRectangle(null, WinShunStudioTokens.FocusRingPen, ringRect, cornerRadius + 2.0, cornerRadius + 2.0);
    }

    public static StreamGeometry CreateTopOrBottomTabGeometry(Rect rect, double topRadius, double bottomRadius)
    {
        var geom = new StreamGeometry();
        double w = Math.Max(1.0, rect.Width);
        double h = Math.Max(1.0, rect.Height);
        double rt = Math.Clamp(topRadius, 0.0, Math.Min(w * 0.5, h));
        double rb = Math.Clamp(bottomRadius, 0.0, Math.Min(w * 0.5, h - rt));

        double l = rect.Left;
        double t = rect.Top;
        double r = rect.Right;
        double b = rect.Bottom;

        using (StreamGeometryContext ctx = geom.Open())
        {
            ctx.BeginFigure(new WpfPoint(l + rt, t), isFilled: true, isClosed: true);
            ctx.LineTo(new WpfPoint(r - rt, t), isStroked: true, isSmoothJoin: false);
            if (rt > 0.05)
            {
                ctx.ArcTo(new WpfPoint(r, t + rt), new System.Windows.Size(rt, rt), 0, false, SweepDirection.Clockwise, true, false);
            }
            ctx.LineTo(new WpfPoint(r, b - rb), isStroked: true, isSmoothJoin: false);
            if (rb > 0.05)
            {
                ctx.ArcTo(new WpfPoint(r - rb, b), new System.Windows.Size(rb, rb), 0, false, SweepDirection.Clockwise, true, false);
            }
            ctx.LineTo(new WpfPoint(l + rb, b), isStroked: true, isSmoothJoin: false);
            if (rb > 0.05)
            {
                ctx.ArcTo(new WpfPoint(l, b - rb), new System.Windows.Size(rb, rb), 0, false, SweepDirection.Clockwise, true, false);
            }
            ctx.LineTo(new WpfPoint(l, t + rt), isStroked: true, isSmoothJoin: false);
            if (rt > 0.05)
            {
                ctx.ArcTo(new WpfPoint(l + rt, t), new System.Windows.Size(rt, rt), 0, false, SweepDirection.Clockwise, true, false);
            }
        }

        geom.Freeze();
        return geom;
    }
}
