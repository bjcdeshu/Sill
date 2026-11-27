#nullable enable
using System;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Sill.Overlay.Geometry;

/// <summary>
/// Builds Direct2D1 path geometries for Sill's two silhouettes:
/// 1) FlushBottomTab (A): R_top = 15/17 DIP, R_bottom = 0, open 3-edge 0.5px-inset 1px hairline (border-bottom: 0).
/// 2) MicroGapPill (B): full capsule / 16 DIP expanded rounded rect, closed 0.5px-inset 1px perimeter rim.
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

        if (rb <= 0.01f)
        {
            // FlushBottomTab: sharp 90-degree bottom corners flush at b, rounded top corners rt
            sink.BeginFigure(new Vector2(l, b), FigureBegin.Filled);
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
            sink.EndFigure(FigureEnd.Closed);
        }
        else
        {
            // MicroGapPill: full 4-corner capsule / rounded rect
            float rad = Math.Min(rt, Math.Min(w * 0.5f, h * 0.5f));
            AppendClosedRoundedRect(sink, l, t, r, b, rad);
        }

        sink.Close();
        return path;
    }

    /// <summary>
    /// Creates the 0.5-physical-px inset 1.0px specular hairline path.
    /// FlushBottomTab uses FigureEnd.Open (Left + Top + Right ONLY; zero bottom stroke at Y = 1440).
    /// MicroGapPill uses FigureEnd.Closed around the entire capsule perimeter.
    /// </summary>
    public static ID2D1PathGeometry CreateHairlineStrokeGeometry(ID2D1Factory factory, in IslandBoxPx box)
    {
        ArgumentNullException.ThrowIfNull(factory);

        ID2D1PathGeometry path = factory.CreatePathGeometry();
        using ID2D1GeometrySink sink = path.Open();

        float l = box.Left + 0.5f;
        float t = box.Top + 0.5f;
        float r = box.Right - 0.5f;

        if (box.HasOpenBottomRim)
        {
            // FlushBottomTab: open contour terminating cleanly on box.Bottom (no bottom inset, no bottom border)
            float b = box.Bottom;
            float w = Math.Max(1f, r - l);
            float h = Math.Max(1f, b - t);
            float rt = Math.Clamp(box.TopRadiusPx - 0.5f, 0f, Math.Min(w * 0.5f, h));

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
        else
        {
            // MicroGapPill: full 0.5px-inset closed perimeter
            float b = box.Bottom - 0.5f;
            float w = Math.Max(1f, r - l);
            float h = Math.Max(1f, b - t);
            float rad = Math.Clamp(box.TopRadiusPx - 0.5f, 0f, Math.Min(w * 0.5f, h * 0.5f));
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
