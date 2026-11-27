#nullable enable
using System;
using Sill.Contracts;

namespace Sill.App.UI.Stage;

public enum StageTaskbarEdge
{
    None = 0,
    Bottom = 1,
    Top = 2,
    Left = 3,
    Right = 4
}

/// <summary>
/// Pure, unit-tested coordinate and presentation math for the Live Mini-Stage Preview
/// and effective Tri-Mode island presentation rules.
/// </summary>
public static class MiniStageMath
{
    public const double ScreenWidthDip = 320.0;
    public const double ScreenHeightDip = 180.0;
    public const double SafeMarginDip = 3.0;
    public const double LeftEdgeAnchorThreshold = 0.24;
    public const double RightEdgeAnchorThreshold = 0.76;
    public const double BottomEdgeAnchorThreshold = 0.62;

    public static double Clamp01(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return 0.5;
        }
        return Math.Clamp(value, 0.0, 1.0);
    }

    public static double Round3(double value) =>
        Math.Round(value, 3, MidpointRounding.AwayFromZero);

    public static (double X, double Y) ToStage(double? normalizedX, double? normalizedY, double islandW, double islandH)
    {
        double nx = Clamp01(normalizedX ?? AppearanceSettings.DefaultFloatingNormalizedX);
        double ny = Clamp01(normalizedY ?? AppearanceSettings.DefaultFloatingNormalizedY);

        double anchorX = nx * ScreenWidthDip;
        double desiredX = nx < LeftEdgeAnchorThreshold
            ? anchorX
            : (nx > RightEdgeAnchorThreshold ? anchorX - islandW : anchorX - islandW * 0.5);

        double anchorY = ny * ScreenHeightDip;
        double desiredY = ny > BottomEdgeAnchorThreshold
            ? anchorY - islandH
            : anchorY;

        double maxLeft = Math.Max(SafeMarginDip, ScreenWidthDip - islandW - SafeMarginDip);
        double maxTop = Math.Max(SafeMarginDip, ScreenHeightDip - islandH - SafeMarginDip);

        return (Math.Clamp(desiredX, SafeMarginDip, maxLeft), Math.Clamp(desiredY, SafeMarginDip, maxTop));
    }

    public static (double NormalizedX, double NormalizedY) ToNormalized(double stageX, double stageY, double islandW, double islandH)
    {
        double maxLeft = Math.Max(SafeMarginDip, ScreenWidthDip - islandW - SafeMarginDip);
        double maxTop = Math.Max(SafeMarginDip, ScreenHeightDip - islandH - SafeMarginDip);

        double left = Math.Clamp(stageX, SafeMarginDip, maxLeft);
        double right = left + islandW;
        double top = Math.Clamp(stageY, SafeMarginDip, maxTop);
        double bottom = top + islandH;

        double leftLimit = LeftEdgeAnchorThreshold * ScreenWidthDip;
        double rightLimit = RightEdgeAnchorThreshold * ScreenWidthDip;

        double rawNx;
        if (left < leftLimit && right <= rightLimit)
        {
            rawNx = Math.Clamp(left / ScreenWidthDip, 0.0, LeftEdgeAnchorThreshold - 0.001);
        }
        else if (right > rightLimit && left >= leftLimit)
        {
            rawNx = Math.Clamp(right / ScreenWidthDip, RightEdgeAnchorThreshold + 0.001, 1.0);
        }
        else
        {
            rawNx = Math.Clamp(((left + right) * 0.5) / ScreenWidthDip, LeftEdgeAnchorThreshold, RightEdgeAnchorThreshold);
        }

        double bottomLimit = BottomEdgeAnchorThreshold * ScreenHeightDip;
        double rawNy = bottom > bottomLimit
            ? Math.Clamp(bottom / ScreenHeightDip, BottomEdgeAnchorThreshold + 0.001, 1.0)
            : Math.Clamp(top / ScreenHeightDip, 0.0, BottomEdgeAnchorThreshold);

        return (Round3(rawNx), Round3(rawNy));
    }

    public static GlassShape ResolveEffectiveShape(AppearanceSettings appearance) =>
        appearance.DockMode == IslandDockMode.Floating
            ? GlassShape.MicroGapPill // Floating always renders full R=H/2 capsule
            : appearance.Shape;

    public static VanishStyle ResolveEffectiveVanish(AppearanceSettings appearance) =>
        appearance.DockMode == IslandDockMode.Floating
            ? VanishStyle.OpticalDissolve
            : appearance.Vanish;

    public static bool IsHoverEvadeActive(AppearanceSettings appearance, BehaviorSettings behavior) =>
        behavior.HoverHide && !(appearance.DockMode == IslandDockMode.Floating && !appearance.FloatingLocked);

    public static string DescribeHorizontalGrowthAnchor(double? normalizedX)
    {
        double nx = Clamp01(normalizedX ?? AppearanceSettings.DefaultFloatingNormalizedX);
        if (nx < LeftEdgeAnchorThreshold) return "左锚向右延展";
        if (nx > RightEdgeAnchorThreshold) return "右锚向左延展";
        return "居中对称延展";
    }

    public static (StageTaskbarEdge Edge, double ThicknessStageDip) DetectTaskbarCue(MonitorDescriptor? monitor)
    {
        if (monitor is null || monitor.MonitorBoundsPx.Width <= 0 || monitor.MonitorBoundsPx.Height <= 0)
        {
            return (StageTaskbarEdge.Bottom, 7.0);
        }

        RectPx m = monitor.MonitorBoundsPx;
        RectPx w = monitor.WorkBoundsPx;

        int bottomGap = Math.Max(0, m.Bottom - w.Bottom);
        int topGap = Math.Max(0, w.Top - m.Top);
        int leftGap = Math.Max(0, w.Left - m.Left);
        int rightGap = Math.Max(0, m.Right - w.Right);

        int maxGap = Math.Max(Math.Max(bottomGap, topGap), Math.Max(leftGap, rightGap));
        if (maxGap <= 2)
        {
            return (StageTaskbarEdge.None, 0.0);
        }

        if (bottomGap == maxGap)
        {
            return (StageTaskbarEdge.Bottom, Math.Clamp(Math.Round(ScreenHeightDip * bottomGap / m.Height), 4.0, 11.0));
        }
        if (topGap == maxGap)
        {
            return (StageTaskbarEdge.Top, Math.Clamp(Math.Round(ScreenHeightDip * topGap / m.Height), 4.0, 11.0));
        }
        if (leftGap == maxGap)
        {
            return (StageTaskbarEdge.Left, Math.Clamp(Math.Round(ScreenWidthDip * leftGap / m.Width), 6.0, 14.0));
        }
        return (StageTaskbarEdge.Right, Math.Clamp(Math.Round(ScreenWidthDip * rightGap / m.Width), 6.0, 14.0));
    }
}
