#nullable enable
using System;
using System.Runtime.InteropServices;
using Sill.App.Platform;
using Sill.Contracts;

namespace Sill.App.Tray;

public enum TrayAnchorEdge
{
    Bottom = 0,
    Top = 1,
    Right = 2,
    Left = 3
}

/// <summary>
/// Smart PerMonitorV2 screen-edge placement math for the 344×340 DIP Tray Flyout,
/// supporting top StartAllBack auto-hide taskbars (Y = 0), bottom Windows 11 taskbars,
/// vertical side taskbars, and multi-DPI clamping.
/// </summary>
public static class TrayFlyoutPlacement
{
    public const double FlyoutWidthDip = 344.0;
    public const double FlyoutHeightDip = 340.0;
    public const double ScreenMarginDip = 10.0;
    public const double AnchorGapDip = 8.0;
    public const int MaxIconToCursorDistancePx = 24;

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out StaMessageWindow.POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(StaMessageWindow.POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public static RectPx ResolveAnchorRect(RectPx? notifyIconRect, (int X, int Y) cursorPx)
    {
        if (notifyIconRect is { Width: > 0, Height: > 0 } r)
        {
            int dx = Math.Max(0, Math.Max(r.Left - cursorPx.X, cursorPx.X - r.Right));
            int dy = Math.Max(0, Math.Max(r.Top - cursorPx.Y, cursorPx.Y - r.Bottom));
            if (dx <= MaxIconToCursorDistancePx && dy <= MaxIconToCursorDistancePx)
            {
                return r;
            }
        }

        return new RectPx(cursorPx.X, cursorPx.Y, cursorPx.X + 1, cursorPx.Y + 1);
    }

    public static TrayAnchorEdge DetectNearestEdge(RectPx anchor, RectPx monitorBounds, RectPx workBounds, double dpiScale)
    {
        int cx = anchor.Left + anchor.Width / 2;
        int cy = anchor.Top + anchor.Height / 2;

        int dBottom = Math.Abs(monitorBounds.Bottom - cy);
        int dTop = Math.Abs(cy - monitorBounds.Top);
        int dRight = Math.Abs(monitorBounds.Right - cx);
        int dLeft = Math.Abs(cx - monitorBounds.Left);

        int topGap = Math.Max(0, workBounds.Top - monitorBounds.Top);
        int bottomGap = Math.Max(0, monitorBounds.Bottom - workBounds.Bottom);
        int leftGap = Math.Max(0, workBounds.Left - monitorBounds.Left);
        int rightGap = Math.Max(0, monitorBounds.Right - workBounds.Right);
        int maxWorkGap = Math.Max(Math.Max(topGap, bottomGap), Math.Max(leftGap, rightGap));

        int taskbarBandPx = (int)Math.Round(68.0 * Math.Max(1.0, dpiScale));

        // If work-area explicitly reveals a docked non-auto-hide taskbar and the anchor sits in that edge band, honor it
        if (maxWorkGap > 4)
        {
            if (topGap == maxWorkGap && dTop <= topGap + taskbarBandPx) return TrayAnchorEdge.Top;
            if (bottomGap == maxWorkGap && dBottom <= bottomGap + taskbarBandPx) return TrayAnchorEdge.Bottom;
            if (leftGap == maxWorkGap && dLeft <= leftGap + taskbarBandPx) return TrayAnchorEdge.Left;
            if (rightGap == maxWorkGap && dRight <= rightGap + taskbarBandPx) return TrayAnchorEdge.Right;
        }

        // Handle auto-hide horizontal taskbars (e.g. StartAllBack at top Y = 0 even when tray icon is near right corner X = 2548!)
        if (dTop <= taskbarBandPx && dTop <= dBottom)
        {
            return TrayAnchorEdge.Top;
        }
        if (dBottom <= taskbarBandPx)
        {
            return TrayAnchorEdge.Bottom;
        }

        int minDist = Math.Min(Math.Min(dBottom, dTop), Math.Min(dRight, dLeft));
        if (dTop == minDist) return TrayAnchorEdge.Top;
        if (dBottom == minDist) return TrayAnchorEdge.Bottom;
        if (dRight == minDist) return TrayAnchorEdge.Right;
        return TrayAnchorEdge.Left;
    }

    public static uint ComputeEffectiveDpi(RectPx workBounds, uint rawDpi)
    {
        uint dpi = rawDpi > 0 ? rawDpi : 96u;
        double s = dpi / 96.0;
        double totalWidthDip = FlyoutWidthDip + 2.0 * ScreenMarginDip;
        double totalHeightDip = FlyoutHeightDip + 2.0 * ScreenMarginDip;
        int availW = Math.Max(100, workBounds.Width);
        int availH = Math.Max(100, workBounds.Height);
        int rawMarginPx = (int)Math.Round(ScreenMarginDip * s);
        if ((int)Math.Ceiling(FlyoutWidthDip * s) + 2 * rawMarginPx <= availW &&
            (int)Math.Ceiling(FlyoutHeightDip * s) + 2 * rawMarginPx <= availH)
        {
            return dpi;
        }

        double fitScale = Math.Min(availW / totalWidthDip, availH / totalHeightDip);
        uint clampedDpi = (uint)Math.Floor(fitScale * 96.0);
        while (clampedDpi > 96u)
        {
            double cs = clampedDpi / 96.0;
            int cm = (int)Math.Round(ScreenMarginDip * cs);
            if ((int)Math.Ceiling(FlyoutWidthDip * cs) + 2 * cm <= availW &&
                (int)Math.Ceiling(FlyoutHeightDip * cs) + 2 * cm <= availH)
            {
                break;
            }
            clampedDpi--;
        }

        return Math.Clamp(clampedDpi, 96u, dpi);
    }

    public static RectPx ComputeBounds(
        RectPx? notifyIconRect,
        (int X, int Y) cursorPx,
        RectPx monitorBounds,
        RectPx workBounds,
        uint dpi,
        out TrayAnchorEdge chosenEdge)
    {
        uint effectiveDpi = ComputeEffectiveDpi(workBounds, dpi);
        double s = effectiveDpi / 96.0;
        int w = (int)Math.Ceiling(FlyoutWidthDip * s);
        int h = (int)Math.Ceiling(FlyoutHeightDip * s);
        int margin = (int)Math.Round(ScreenMarginDip * s);
        int gap = (int)Math.Round(AnchorGapDip * s);

        RectPx anchor = ResolveAnchorRect(notifyIconRect, cursorPx);
        int centerX = anchor.Left + anchor.Width / 2;
        int centerY = anchor.Top + anchor.Height / 2;

        chosenEdge = DetectNearestEdge(anchor, monitorBounds, workBounds, s);

        int x;
        int y;
        switch (chosenEdge)
        {
            case TrayAnchorEdge.Top:
                x = centerX - w / 2;
                y = Math.Max(anchor.Bottom + gap, workBounds.Top + margin);
                break;

            case TrayAnchorEdge.Left:
                x = Math.Max(anchor.Right + gap, workBounds.Left + margin);
                y = centerY - h / 2;
                break;

            case TrayAnchorEdge.Right:
                x = Math.Min(anchor.Left - gap - w, workBounds.Right - margin - w);
                y = centerY - h / 2;
                break;

            default: // Bottom taskbar -> opens cleanly above tray icon
                x = centerX - w / 2;
                y = Math.Min(anchor.Top - gap - h, workBounds.Bottom - margin - h);
                break;
        }

        int minX = workBounds.Left + margin;
        int maxX = Math.Max(minX, workBounds.Right - margin - w);
        int minY = workBounds.Top + margin;
        int maxY = Math.Max(minY, workBounds.Bottom - margin - h);

        int clampedX = Math.Clamp(x, minX, maxX);
        int clampedY = Math.Clamp(y, minY, maxY);
        return new RectPx(clampedX, clampedY, clampedX + w, clampedY + h);
    }

    public static RectPx ComputeLiveBounds(IntPtr notifyHwnd, uint trayIconId, out uint dpiOut)
    {
        if (!GetCursorPos(out StaMessageWindow.POINT cursor))
        {
            cursor = new StaMessageWindow.POINT { X = 1280, Y = 40 };
        }

        RectPx? iconRect = null;
        if (notifyHwnd != IntPtr.Zero)
        {
            var id = new NOTIFYICONIDENTIFIER
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
                hWnd = notifyHwnd,
                uID = trayIconId,
                guidItem = Guid.Empty
            };
            if (Shell_NotifyIconGetRect(ref id, out RECT rawRect) == 0)
            {
                iconRect = new RectPx(rawRect.Left, rawRect.Top, rawRect.Right, rawRect.Bottom);
            }
        }

        RectPx resolvedAnchor = ResolveAnchorRect(iconRect, (cursor.X, cursor.Y));
        var centerPt = new StaMessageWindow.POINT
        {
            X = resolvedAnchor.Left + resolvedAnchor.Width / 2,
            Y = resolvedAnchor.Top + resolvedAnchor.Height / 2
        };

        IntPtr hMon = MonitorFromPoint(centerPt, MONITOR_DEFAULTTONEAREST);
        RectPx monBounds = new(0, 0, 2560, 1440);
        RectPx workBounds = monBounds;
        uint dpi = 96;

        if (hMon != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                monBounds = new RectPx(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
                workBounds = new RectPx(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
            }

            if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
            {
                dpi = dx;
            }
        }

        uint effectiveDpi = ComputeEffectiveDpi(workBounds, dpi);
        dpiOut = effectiveDpi;
        return ComputeBounds(iconRect, (cursor.X, cursor.Y), monBounds, workBounds, effectiveDpi, out _);
    }
}
