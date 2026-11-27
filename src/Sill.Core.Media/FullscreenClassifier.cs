#nullable enable
using System;
using Sill.Contracts;

namespace Sill.Core.Media;

public enum ShellNotificationState
{
    Unknown = 0,
    NotPresent = 1,
    Busy = 2,
    RunningD3dFullScreen = 3,
    PresentationMode = 4,
    AcceptsNotifications = 5,
    QuietTime = 6,
    App = 7
}

public readonly record struct ForegroundWindowObservation(
    nint Hwnd,
    uint ProcessId,
    string ClassName,
    string ProcessName,
    bool IsVisible,
    bool IsMinimized,
    bool IsCloaked,
    bool HasNonRudeProperty,
    uint WindowStyle,
    uint WindowExStyle,
    RectPx WindowBoundsPx,
    RectPx ClientBoundsPx,
    string? MonitorId);

/// <summary>
/// Pure StartAllBack &amp; Windows Shell-safe fullscreen detector.
/// Explicitly excludes shell desktop/taskbar HWNDs (Progman, WorkerW, Shell_TrayWnd, ABE_TOP auto-hide bars)
/// and captioned maximized desktop apps (VS Code / Antigravity / Chrome on auto-hide taskbar monitors where rcWork == rcMonitor)
/// while detecting exclusive D3D fullscreen (Valorant) and borderless fullscreen games/videos (F11 / PotPlayer / UE5).
/// </summary>
public static class FullscreenClassifier
{
    public const uint WsCaption = 0x00C00000;
    public const uint WsThickFrame = 0x00040000;
    public const uint WsMaximize = 0x01000000;
    public const uint WsChild = 0x40000000;
    public const int EdgeTolerancePx = 2;

    private static readonly string[] ExcludedShellClasses =
    [
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "XamlExplorerHostIslandWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "NotifyIconOverflowWindow",
        "Shell_InputSwitchTopLevelWindow",
        "TaskListThumbnailWnd",
        "MSTaskSwWClass",
        "ReBarWindow32",
        "TrayNotifyWnd",
        "DV2ControlHost",
        "BaseBar",
        "#32768",
        "MultitaskingViewFrame",
        "ForegroundStaging"
    ];

    private static readonly string[] ExcludedShellProcesses =
    [
        "StartMenuExperienceHost",
        "SearchHost",
        "ShellExperienceHost",
        "LockApp",
        "StartAllBackCfg",
        "TextInputHost"
    ];

    public static bool IsExcludedShellOrTaskbarWindow(
        in ForegroundWindowObservation window,
        MonitorDescriptor? targetMonitor,
        uint currentProcessId)
    {
        if (window.Hwnd == 0 ||
            window.ProcessId == 0 ||
            window.ProcessId == currentProcessId ||
            window.HasNonRudeProperty ||
            !window.IsVisible ||
            window.IsMinimized ||
            window.IsCloaked ||
            (window.WindowStyle & WsChild) != 0)
        {
            return true;
        }

        string cls = window.ClassName ?? string.Empty;
        foreach (string excludedClass in ExcludedShellClasses)
        {
            if (cls.Equals(excludedClass, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (cls.StartsWith("StartAllBack", StringComparison.OrdinalIgnoreCase) ||
            cls.StartsWith("StartIsBack", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string proc = StripExeSuffix(window.ProcessName);
        foreach (string excludedProc in ExcludedShellProcesses)
        {
            if (proc.Equals(excludedProc, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // CoreWindow owned by explorer/shell hosts
        if (cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) &&
            proc.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // StartAllBack segmented / auto-hidden top taskbar (ABE_TOP) or thin edge dock bar check:
        // Any window docked along the top edge with height <= 180px is an appbar/dock, never a fullscreen app.
        if (targetMonitor is not null)
        {
            RectPx mon = targetMonitor.MonitorBoundsPx;
            if (window.WindowBoundsPx.Top <= mon.Top + 4 &&
                window.WindowBoundsPx.Height > 0 &&
                window.WindowBoundsPx.Height <= 180 &&
                window.WindowBoundsPx.Width >= mon.Width / 4)
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsTargetMonitorFullscreen(
        in ForegroundWindowObservation window,
        MonitorDescriptor? targetMonitor,
        uint currentProcessId,
        ShellNotificationState notificationState)
    {
        if (targetMonitor is null)
        {
            return false;
        }

        if (IsExcludedShellOrTaskbarWindow(in window, targetMonitor, currentProcessId))
        {
            return false;
        }

        if (!IsWindowOnTargetMonitor(in window, targetMonitor))
        {
            return false;
        }

        // Guard against maximized desktop apps — both standard WS_CAPTION windows (VS Code, Explorer) AND
        // caption-less custom-chrome desktop apps (maximized cloudmusic.exe / Electron / Chrome) on auto-hide taskbar monitors!
        if ((window.WindowStyle & WsMaximize) != 0)
        {
            return false;
        }

        // 1. Exclusive D3D Fullscreen on the target monitor (e.g., Valorant exclusive fullscreen)
        if (notificationState == ShellNotificationState.RunningD3dFullScreen)
        {
            return true;
        }

        // 2. Borderless fullscreen game / media player / F11 browser check:
        // Mapped client rect covers rcMonitor within ±2px tolerance without standard maximized caption borders.
        RectPx mon = targetMonitor.MonitorBoundsPx;
        if (mon.Width <= 0 || mon.Height <= 0)
        {
            return false;
        }

        bool clientCoversMonitor =
            window.ClientBoundsPx.Left <= mon.Left + EdgeTolerancePx &&
            window.ClientBoundsPx.Top <= mon.Top + EdgeTolerancePx &&
            window.ClientBoundsPx.Right >= mon.Right - EdgeTolerancePx &&
            window.ClientBoundsPx.Bottom >= mon.Bottom - EdgeTolerancePx;

        if (!clientCoversMonitor)
        {
            return false;
        }

        // If WS_CAPTION is still set (without WS_MAXIMIZE), ensure the outer frame isn't an oversized floating window
        if ((window.WindowStyle & WsCaption) != 0)
        {
            bool frameMatchesMonitor =
                Math.Abs(window.WindowBoundsPx.Left - mon.Left) <= EdgeTolerancePx &&
                Math.Abs(window.WindowBoundsPx.Top - mon.Top) <= EdgeTolerancePx &&
                Math.Abs(window.WindowBoundsPx.Right - mon.Right) <= EdgeTolerancePx &&
                Math.Abs(window.WindowBoundsPx.Bottom - mon.Bottom) <= EdgeTolerancePx;
            return frameMatchesMonitor;
        }

        return true;
    }

    private static bool IsWindowOnTargetMonitor(in ForegroundWindowObservation window, MonitorDescriptor targetMonitor)
    {
        if (!string.IsNullOrWhiteSpace(window.MonitorId) &&
            string.Equals(window.MonitorId, targetMonitor.Id, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        RectPx mon = targetMonitor.MonitorBoundsPx;
        RectPx r = window.ClientBoundsPx.Width > 0 ? window.ClientBoundsPx : window.WindowBoundsPx;
        int overlapLeft = Math.Max(mon.Left, r.Left);
        int overlapTop = Math.Max(mon.Top, r.Top);
        int overlapRight = Math.Min(mon.Right, r.Right);
        int overlapBottom = Math.Min(mon.Bottom, r.Bottom);

        if (overlapRight <= overlapLeft || overlapBottom <= overlapTop)
        {
            return false;
        }

        long overlapArea = (long)(overlapRight - overlapLeft) * (overlapBottom - overlapTop);
        long monitorArea = Math.Max(1L, (long)mon.Width * mon.Height);
        return overlapArea * 2 >= monitorArea;
    }

    private static string StripExeSuffix(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = processName.AsSpan().Trim();
        int slash = span.LastIndexOfAny('\\', '/');
        if (slash >= 0 && slash + 1 < span.Length)
        {
            span = span[(slash + 1)..];
        }

        if (span.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            span = span[..^4];
        }

        return span.ToString();
    }
}
