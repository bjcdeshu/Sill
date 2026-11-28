#nullable enable
using System;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Sill.Overlay.Geometry;

/// <summary>
/// Builds Direct2D1 path geometries for Sill's silhouettes across Bottom, Top, and Floating dock modes:
/// 1) FlushBottomTab (Bottom): R_top = 15/17 DIP, R_bottom = 0, open 3-edge 0.5px-inset 1px hairline (border-bottom: 0).
/// 2) FlushTopTab (Top): R_top = 0, R_bottom = 15/17 DIP, open 3-edge 0.5px-inset 1px hairline (border-top: 0).
/// 3) MicroGapPill / Floating Pill: full capsule / 16 DIP expanded rounded rect, closed 0.5px-inset 1px perimeter rim.
/// </summary>
public static class Direct2DGeometryBuilder
{
    public static ID2D1PathGeometry CreateFillGeometry(ID2D1Factory factory, in IslandBoxPx box)
    {
        ArgumentNullException.ThrowIfNull(factory);

        ID2D1PathGeometry path = factory.CreatePathGeometry();
        using ID2D1GeometrySink sink = path.Open();

        float l = box.Left;
        float t = box.Top;
        float r = box.Right;
        float b = box.Bottom;
        float w = Math.Max(1f, r - l);
        float h = Math.Max(1f, b - t);

        float rt = Math.Clamp(box.TopRadiusPx, 0f, Math.Min(w * 0.5f, h));
        float rb = Math.Clamp(box.BottomRadiusPx, 0f, Math.Min(w * 0.5f, Math.Max(0f, h - rt)));

        if (rb <= 0.01f && rt > 0.01f)
        {
            // FlushBottomTab: sharp 90-degree bottom corners flush at b, rounded top corners rt
            sink.BeginFigure(new Vector2(l, b), FigureBegin.Filled);
            sink.AddLine(new Vector2(l, t + rt));
            sink.AddArc(new ArcSegment
            {
                Point = new Vector2(l + rt, t),
                Size = new Size(rt, rt),
                RotationAngle = 0f,
                SweepDirection = SweepDirection.Clockwise,
                ArcSize = ArcSize.Small
            });
            sink.AddLine(new Vector2(r - rt, t));
            sink.AddArc(new ArcSegment
            {
                Point = new Vector2(r, t + rt),
                Size = new Size(rt, rt),
                RotationAngle = 0f,
                SweepDirection = SweepDirection.Clockwise,
                ArcSize = ArcSize.Small
            });
            sink.AddLine(new Vector2(r, b));
            sink.EndFigure(FigureEnd.Closed);
        }
        else if (rt <= 0.01f && rb > 0.01f)
        {
            // FlushTopTab: sharp 90-degree top corners flush at t, rounded bottom corners rb
            sink.BeginFigure(new Vector2(l, t), FigureBegin.Filled);
            sink.AddLine(new Vector2(r, t));
            sink.AddLine(new Vector2(r, b - rb));
            sink.AddArc(new ArcSegment
            {
                Point = new Vector2(r - rb, b),
                Size = new Size(rb, rb),
                RotationAngle = 0f,
                SweepDirection = SweepDirection.Clockwise,
                ArcSize = ArcSize.Small
            });
            sink.AddLine(new Vector2(l + rb, b));
            sink.AddArc(new ArcSegment
            {
                Point = new Vector2(l, b - rb),
                Size = new Size(rb, rb),
                RotationAngle = 0f,
                SweepDirection = SweepDirection.Clockwise,
                ArcSize = ArcSize.Small
            });
            sink.EndFigure(FigureEnd.Closed);
        }
        else
        {
            // MicroGapPill / Floating Pill: full 4-corner capsule / rounded rect
            float rad = Math.Min(Math.Max(rt, rb), Math.Min(w * 0.5f, h * 0.5f));
            AppendClosedRoundedRect(sink, l, t, r, b, rad);
        }

        sink.Close();
        return path;
    }

    /// <summary>
    /// Creates a concentric 1.0px hairline stroke path at <paramref name="insetPx"/> physical pixels from the silhouette edge
    /// (default +0.5px outer specular rim; +1.5px Dark inner refraction line; -0.5px Light exterior contact hairline).
    /// - FlushBottomTab uses FigureEnd.Open (Left + Top + Right ONLY; zero bottom stroke at rcMonitor.bottom).
    /// - FlushTopTab uses FigureEnd.Open (Right + Bottom + Left ONLY; zero top stroke at rcMonitor.top).
    /// - MicroGapPill &amp; Floating Pill use FigureEnd.Closed around the entire capsule perimeter.
    /// </summary>
    public static ID2D1PathGeometry CreateHairlineStrokeGeometry(ID2D1Factory factory, in IslandBoxPx box, float insetPx = 0.5f)
    {
        ArgumentNullException.ThrowIfNull(factory);

        ID2D1PathGeometry path = factory.CreatePathGeometry();
        using ID2D1GeometrySink sink = path.Open();

        float l = box.Left + insetPx;
        float r = box.Right - insetPx;
        if (r <= l + 0.5f)
        {
            float mid = (box.Left + box.Right) * 0.5f;
            l = mid - 0.5f;
            r = mid + 0.5f;
        }

        if (box.HasOpenBottomRim)
        {
            // FlushBottomTab: open contour terminating cleanly on box.Bottom (border-bottom: 0)
            float t = box.Top + insetPx;
            float b = box.Bottom;
            float w = Math.Max(1f, r - l);
            float h = Math.Max(1f, b - t);
            float rt = Math.Clamp(box.TopRadiusPx - insetPx, 0f, Math.Min(w * 0.5f, h));

            sink.BeginFigure(new Vector2(l, b), FigureBegin.Hollow);
            sink.AddLine(new Vector2(l, t + rt));
            if (rt > 0.01f)
            {
                sink.AddArc(new ArcSegment
                {
                    Point = new Vector2(l + rt, t),
                    Size = new Size(rt, rt),
                    RotationAngle = 0f,
                    SweepDirection = SweepDirection.Clockwise,
                    ArcSize = ArcSize.Small
                });
            }
            sink.AddLine(new Vector2(r - rt, t));
            if (rt > 0.01f)
            {
                sink.AddArc(new ArcSegment
                {
                    Point = new Vector2(r, t + rt),
                    Size = new Size(rt, rt),
                    RotationAngle = 0f,
                    SweepDirection = SweepDirection.Clockwise,
                    ArcSize = ArcSize.Small
                });
            }
            sink.AddLine(new Vector2(r, b));
            sink.EndFigure(FigureEnd.Open);
        }
        else if (box.HasOpenTopRim)
        {
            // FlushTopTab: open contour starting at (r, box.Top) -> Bottom -> (l, box.Top) (border-top: 0)
            float t = box.Top;
            float b = box.Bottom - insetPx;
            float w = Math.Max(1f, r - l);
            float h = Math.Max(1f, b - t);
            float rb = Math.Clamp(box.BottomRadiusPx - insetPx, 0f, Math.Min(w * 0.5f, h));

            sink.BeginFigure(new Vector2(r, t), FigureBegin.Hollow);
            sink.AddLine(new Vector2(r, b - rb));
            if (rb > 0.01f)
            {
                sink.AddArc(new ArcSegment
                {
                    Point = new Vector2(r - rb, b),
                    Size = new Size(rb, rb),
                    RotationAngle = 0f,
                    SweepDirection = SweepDirection.Clockwise,
                    ArcSize = ArcSize.Small
                });
            }
            sink.AddLine(new Vector2(l + rb, b));
            if (rb > 0.01f)
            {
                sink.AddArc(new ArcSegment
                {
                    Point = new Vector2(l, b - rb),
                    Size = new Size(rb, rb),
                    RotationAngle = 0f,
                    SweepDirection = SweepDirection.Clockwise,
                    ArcSize = ArcSize.Small
                });
            }
            sink.AddLine(new Vector2(l, t));
            sink.EndFigure(FigureEnd.Open);
        }
        else
        {
            // MicroGapPill / Floating Pill: full concentric closed perimeter
            float t = box.Top + insetPx;
            float b = box.Bottom - insetPx;
            float w = Math.Max(1f, r - l);
            float h = Math.Max(1f, b - t);
            float rawRad = Math.Max(box.TopRadiusPx, box.BottomRadiusPx);
            float rad = Math.Clamp(rawRad - insetPx, 0f, Math.Min(w * 0.5f, h * 0.5f));
            AppendHollowRoundedRect(sink, l, t, r, b, rad);
        }

        sink.Close();
        return path;
    }

    private static void AppendClosedRoundedRect(ID2D1GeometrySink sink, float l, float t, float r, float b, float rad)
    {
        sink.BeginFigure(new Vector2(l + rad, t), FigureBegin.Filled);
        sink.AddLine(new Vector2(r - rad, t));
        if (rad > 0.01f)
        {
            sink.AddArc(new ArcSegment { Point = new Vector2(r, t + rad), Size = new Size(rad, rad), SweepDirection = SweepDirection.Clockwise, ArcSize = ArcSize.Small });
        }
        sink.AddLine(new Vector2(r, b - rad));
        if (rad > 0.01f)
        {
            sink.AddArc(new ArcSegment { Point = new Vector2(r - rad, b), Size = new Size(rad, rad), SweepDirection = SweepDirection.Clockwise, ArcSize = ArcSize.Small });
        }
        sink.AddLine(new Vector2(l + rad, b));
        if (rad > 0.01f)
        {
            sink.AddArc(new ArcSegment { Point = new Vector2(l, b - rad), Size = new Size(rad, rad), SweepDirection = SweepDirection.Clockwise, ArcSize = ArcSize.Small });
        }
        sink.AddLine(new Vector2(l, t + rad));
        if (rad > 0.01f)
        {
            sink.AddArc(new ArcSegment { Point = new Vector2(l + rad, t), Size = new Size(rad, rad), SweepDirection = SweepDirection.Clockwise, ArcSize = ArcSize.Small });
        }
        sink.EndFigure(FigureEnd.Closed);
    }

    private static void AppendHollowRoundedRect(ID2D1GeometrySink sink, float l, float t, float r, float b, float rad)
    {
        sink.BeginFigure(new Vector2(l + rad, t), FigureBegin.Hollow);
        sink.AddLine(new Vector2(r - rad, t));
        if (rad > 0.01f)
        {
            sink.AddArc(new ArcSegment { Point = new Vector2(r, t + rad), Size = new Size(rad, rad), SweepDirection = SweepDirection.Clockwise, ArcSize = ArcSize.Small });
        }
        sink.AddLine(new Vector2(r, b - rad));
        if (rad > 0.01f)
        {
            sink.AddArc(new ArcSegment { Point = new Vector2(r - rad, b), Size = new Size(rad, rad), SweepDirection = SweepDirection.Clockwise, ArcSize = ArcSize.Small });
        }
        sink.AddLine(new Vector2(l + rad, b));
        if (rad > 0.01f)
        {
            sink.AddArc(new ArcSegment { Point = new Vector2(l, b - rad), Size = new Size(rad, rad), SweepDirection = SweepDirection.Clockwise, ArcSize = ArcSize.Small });
        }
        sink.AddLine(new Vector2(l, t + rad));
        if (rad > 0.01f)
        {
            sink.AddArc(new ArcSegment { Point = new Vector2(l + rad, t), Size = new Size(rad, rad), SweepDirection = SweepDirection.Clockwise, ArcSize = ArcSize.Small });
        }
        sink.EndFigure(FigureEnd.Closed);
    }
}
