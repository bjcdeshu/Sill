#nullable enable
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

using WpfBrush = System.Windows.Media.Brush;

namespace Sill.App.UI;

/// <summary>
/// Resolution-independent vector icon geometries for Sill Settings Studio.
/// Every Geometry is parsed once and frozen for multi-STA-thread safety.
/// </summary>
public static class StudioIcons
{
    // 20x20 Left-Rail Navigation Icons
    public static readonly Geometry NavAppearance = ParseFrozen(
        "M4.75,3.75 H15.25 A2,2 0 0 1 17.25,5.75 V11.75 A2,2 0 0 1 15.25,13.75 H4.75 A2,2 0 0 1 2.75,11.75 V5.75 A2,2 0 0 1 4.75,3.75 Z M7,13.75 V12.25 A1.5,1.5 0 0 1 8.5,10.75 H11.5 A1.5,1.5 0 0 1 13,12.25 V13.75 M10,13.75 V16.75 M6.75,16.75 H13.25");

    public static readonly Geometry NavLyrics = ParseFrozen(
        "M7.75,14.75 A2,1.75 0 1 1 3.75,14.75 A2,1.75 0 1 1 7.75,14.75 Z M15.75,13 A2,1.75 0 1 1 11.75,13 A2,1.75 0 1 1 15.75,13 Z M7.75,14.75 V5.25 L15.75,3.5 V13 M7.75,8 L15.75,6.25");

    public static readonly Geometry NavPlayers = ParseFrozen(
        "M3.25,4.5 H16.75 L11.75,10.75 V15.25 L8.25,16.75 V10.75 Z");

    public static readonly Geometry NavHotkeys = ParseFrozen(
        "M4.75,5.25 H15.25 A2,2 0 0 1 17.25,7.25 V12.75 A2,2 0 0 1 15.25,14.75 H4.75 A2,2 0 0 1 2.75,12.75 V7.25 A2,2 0 0 1 4.75,5.25 Z M6,8.5 H6.02 M8.67,8.5 H8.69 M11.33,8.5 H11.35 M14,8.5 H14.02 M7,11.5 H13");

    public static readonly Geometry NavSearch = ParseFrozen(
        "M13.75,8.75 A5,5 0 1 1 3.75,8.75 A5,5 0 1 1 13.75,8.75 Z M12.3,12.3 L16.75,16.75");

    public static readonly Geometry NavAbout = ParseFrozen(
        "M17.25,10 A7.25,7.25 0 1 1 2.75,10 A7.25,7.25 0 1 1 17.25,10 Z M10,9.25 V13.75 M10,6.4 H10.02");

    // 10x10 Window Caption Glyphs
    public static readonly Geometry WindowMinimize = ParseFrozen("M0.5,5.5 H9.5");
    public static readonly Geometry WindowMaximize = ParseFrozen("M1,1 H9 V9 H1 Z");
    public static readonly Geometry WindowRestore = ParseFrozen("M1,3 H7 V9 H1 Z M3,3 V1 H9 V7 H7");
    public static readonly Geometry WindowClose = ParseFrozen("M0.5,0.5 L9.5,9.5 M9.5,0.5 L0.5,9.5");

    // 16x16 Utility Glyphs
    public static readonly Geometry ChevronDown = ParseFrozen("M4,6.25 L8,10.25 L12,6.25");
    public static readonly Geometry Check = ParseFrozen("M3.5,8.5 L6.75,11.75 L12.75,4.75");
    public static readonly Geometry Delete = ParseFrozen("M4.25,4.25 L11.75,11.75 M11.75,4.25 L4.25,11.75");
    public static readonly Geometry Plus = ParseFrozen("M8,3.25 V12.75 M3.25,8 H12.75");
    public static readonly Geometry LockClosed = ParseFrozen(
        "M4.25,7.25 H11.75 A1,1 0 0 1 12.75,8.25 V12.75 A1,1 0 0 1 11.75,13.75 H4.25 A1,1 0 0 1 3.25,12.75 V8.25 A1,1 0 0 1 4.25,7.25 Z M5.5,7.25 V5 A2.5,2.5 0 0 1 10.5,5 V7.25");
    public static readonly Geometry LockOpen = ParseFrozen(
        "M4.25,7.25 H11.75 A1,1 0 0 1 12.75,8.25 V12.75 A1,1 0 0 1 11.75,13.75 H4.25 A1,1 0 0 1 3.25,12.75 V8.25 A1,1 0 0 1 4.25,7.25 Z M5.5,7.25 V5 A2.5,2.5 0 0 1 10.25,3.9");
    public static readonly Geometry ExternalLink = ParseFrozen(
        "M9.25,3.25 H12.75 V6.75 M12.75,3.25 L7.5,8.5 M11,9.5 V11.75 A1,1 0 0 1 10,12.75 H4.25 A1,1 0 0 1 3.25,11.75 V6 A1,1 0 0 1 4.25,5 H6.5");
    public static readonly Geometry Folder = ParseFrozen(
        "M2.75,5 A1,1 0 0 1 3.75,4 H6.5 L8,5.5 H12.25 A1,1 0 0 1 13.25,6.5 V11.5 A1,1 0 0 1 12.25,12.5 H3.75 A1,1 0 0 1 2.75,11.5 Z");
    public static readonly Geometry Reset = ParseFrozen(
        "M4.2,5.1 A4.75,4.75 0 1 1 3.25,8 M4.2,2.25 V5.1 H7.05");
    public static readonly Geometry Copy = ParseFrozen(
        "M5.5,5.5 H11.5 A1,1 0 0 1 12.5,6.5 V12.5 A1,1 0 0 1 11.5,13.5 H5.5 A1,1 0 0 1 4.5,12.5 V6.5 A1,1 0 0 1 5.5,5.5 Z M3.5,10.5 V4.5 A1,1 0 0 1 4.5,3.5 H10.5");

    public static Path CreateIconPath(Geometry geometry, WpfBrush stroke, double boxSize = 16.0, double strokeThickness = 1.5, bool roundCaps = true)
    {
        var path = new Path
        {
            Data = geometry,
            Stroke = stroke,
            StrokeThickness = strokeThickness,
            Fill = null,
            Width = boxSize,
            Height = boxSize,
            Stretch = Stretch.None,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };

        if (roundCaps)
        {
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
            path.StrokeLineJoin = PenLineJoin.Round;
        }
        return path;
    }

    private static Geometry ParseFrozen(string pathMarkup)
    {
        Geometry g = Geometry.Parse(pathMarkup);
        g.Freeze();
        return g;
    }
}
