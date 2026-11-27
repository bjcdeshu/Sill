#nullable enable
using System;
using System.Windows;
using System.Windows.Media;

using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;

namespace Sill.App.UI;

/// <summary>
/// WinShun v0.2.0 dark neutral design tokens for Sill Settings Studio.
/// Every Brush and Pen is strictly frozen so reopening LazyStudioHost on a fresh STA thread
/// never encounters cross-thread Freezable affinity exceptions.
/// </summary>
public static class WinShunStudioTokens
{
    public static readonly WpfFontFamily UiFont = new("Segoe UI Variable Text, Microsoft YaHei UI");

    // Core surface ladder (#16161A base -> #1E1E24 rail -> #23232A grouped cards)
    public static readonly WpfColor WindowBackgroundColor = WpfColor.FromRgb(0x16, 0x16, 0x1A);
    public static readonly WpfColor RailSurfaceColor = WpfColor.FromRgb(0x1E, 0x1E, 0x24);
    public static readonly WpfColor RailDividerColor = WpfColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor CardSurfaceColor = WpfColor.FromRgb(0x23, 0x23, 0x2A);
    public static readonly WpfColor CardBorderColor = WpfColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF); // 1px rgba(255,255,255,0.08)
    public static readonly WpfColor CardTopHighlightColor = WpfColor.FromArgb(0x0D, 0xFF, 0xFF, 0xFF);

    // Interactive control tracks, fills & hairlines
    public static readonly WpfColor PillTrackColor = WpfColor.FromRgb(0x18, 0x18, 0x1D);
    public static readonly WpfColor PillActiveColor = WpfColor.FromRgb(0x32, 0x32, 0x3B);
    public static readonly WpfColor ControlFillHoverColor = WpfColor.FromRgb(0x3B, 0x3B, 0x46);
    public static readonly WpfColor ControlFillPressedColor = WpfColor.FromRgb(0x2B, 0x2B, 0x34);
    public static readonly WpfColor PillActiveBorderColor = WpfColor.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor RowDividerColor = WpfColor.FromArgb(0x12, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor RowHoverColor = WpfColor.FromArgb(0x0D, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor NavSelectedColor = WpfColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor PopupSurfaceColor = WpfColor.FromRgb(0x28, 0x28, 0x31);
    public static readonly WpfColor PopupBorderColor = WpfColor.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor WindowBorderColor = WpfColor.FromRgb(0x2B, 0x2B, 0x34);

    // Typography hierarchy (matching WOLED peak clamp #F2F2F5)
    public static readonly WpfColor PrimaryTextColor = WpfColor.FromRgb(0xF2, 0xF2, 0xF5);
    public static readonly WpfColor SecondaryTextColor = WpfColor.FromRgb(0xA3, 0xA3, 0xAE);
    public static readonly WpfColor TertiaryTextColor = WpfColor.FromRgb(0x76, 0x76, 0x82);
    public static readonly WpfColor DisabledTextColor = WpfColor.FromRgb(0x58, 0x58, 0x64);
    public static readonly WpfColor OnAccentTextColor = WpfColor.FromRgb(0x0A, 0x14, 0x1A);

    // Semantic & accent palette
    public static readonly WpfColor AccentCyanColor = WpfColor.FromRgb(0x7D, 0xD3, 0xFC);
    public static readonly WpfColor AccentHoverColor = WpfColor.FromRgb(0xA5, 0xE1, 0xFD);
    public static readonly WpfColor AccentPressedColor = WpfColor.FromRgb(0x5B, 0xC2, 0xF2);
    public static readonly WpfColor AccentSubtleFillColor = WpfColor.FromArgb(0x24, 0x7D, 0xD3, 0xFC);
    public static readonly WpfColor AccentSubtleBorderColor = WpfColor.FromArgb(0x59, 0x7D, 0xD3, 0xFC);

    public static readonly WpfColor SuccessColor = WpfColor.FromRgb(0x34, 0xD3, 0x99);
    public static readonly WpfColor SuccessSubtleFillColor = WpfColor.FromArgb(0x24, 0x34, 0xD3, 0x99);
    public static readonly WpfColor WarningColor = WpfColor.FromRgb(0xFB, 0xBF, 0x24);
    public static readonly WpfColor WarningSubtleFillColor = WpfColor.FromArgb(0x24, 0xFB, 0xBF, 0x24);
    public static readonly WpfColor DangerColor = WpfColor.FromRgb(0xF8, 0x71, 0x71);
    public static readonly WpfColor DangerSubtleFillColor = WpfColor.FromArgb(0x24, 0xF8, 0x71, 0x71);
    public static readonly WpfColor CaptionCloseHoverColor = WpfColor.FromRgb(0xC4, 0x2B, 0x1C);

    // Control specifics
    public static readonly WpfColor SliderTrackColor = WpfColor.FromRgb(0x36, 0x36, 0x40);
    public static readonly WpfColor ToggleOffBorderColor = WpfColor.FromRgb(0x6E, 0x6E, 0x7A);
    public static readonly WpfColor ToggleOffThumbColor = WpfColor.FromRgb(0xA8, 0xA8, 0xB3);
    public static readonly WpfColor ScrollThumbColor = WpfColor.FromArgb(0x38, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor ScrollThumbHoverColor = WpfColor.FromArgb(0x61, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor ScrollThumbDragColor = WpfColor.FromArgb(0x85, 0xFF, 0xFF, 0xFF);

    // Live Mini-Stage tokens
    public static readonly WpfColor StageBezelColor = WpfColor.FromRgb(0x0B, 0x0B, 0x0E);
    public static readonly WpfColor StageBezelBorderColor = WpfColor.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
    public static readonly WpfColor StageTaskbarColor = WpfColor.FromArgb(0xD6, 0x0E, 0x0E, 0x13);
    public static readonly WpfColor StageFrostColor = WpfColor.FromArgb(0x22, 0xD8, 0xE8, 0xFF);

    // Spatial metrics (DIP)
    public static readonly double WindowDefaultWidthDip = 960.0;
    public static readonly double WindowDefaultHeightDip = 680.0;
    public static readonly double WindowMinWidthDip = 820.0;
    public static readonly double WindowMinHeightDip = 560.0;
    public static readonly double CaptionHeightDip = 44.0;
    public static readonly double RailWidthDip = 204.0;
    public static readonly double ContentMaxWidthDip = 760.0;
    public static readonly double CardCornerRadiusDip = 10.0;
    public static readonly double ControlCornerRadiusDip = 6.0;
    public static readonly double SegmentTrackRadiusDip = 8.0;
    public static readonly double RowMinHeightDip = 44.0;

    // Frozen Brushes
    public static readonly SolidColorBrush WindowBackgroundBrush = FreezeBrush(WindowBackgroundColor);
    public static readonly SolidColorBrush RailSurfaceBrush = FreezeBrush(RailSurfaceColor);
    public static readonly SolidColorBrush RailDividerBrush = FreezeBrush(RailDividerColor);
    public static readonly SolidColorBrush CardSurfaceBrush = FreezeBrush(CardSurfaceColor);
    public static readonly SolidColorBrush CardBorderBrush = FreezeBrush(CardBorderColor);
    public static readonly SolidColorBrush CardTopHighlightBrush = FreezeBrush(CardTopHighlightColor);

    public static readonly SolidColorBrush PillTrackBrush = FreezeBrush(PillTrackColor);
    public static readonly SolidColorBrush PillActiveBrush = FreezeBrush(PillActiveColor);
    public static readonly SolidColorBrush ControlFillHoverBrush = FreezeBrush(ControlFillHoverColor);
    public static readonly SolidColorBrush ControlFillPressedBrush = FreezeBrush(ControlFillPressedColor);
    public static readonly SolidColorBrush PillActiveBorderBrush = FreezeBrush(PillActiveBorderColor);
    public static readonly SolidColorBrush RowDividerBrush = FreezeBrush(RowDividerColor);
    public static readonly SolidColorBrush RowHoverBrush = FreezeBrush(RowHoverColor);
    public static readonly SolidColorBrush NavSelectedBrush = FreezeBrush(NavSelectedColor);
    public static readonly SolidColorBrush PopupSurfaceBrush = FreezeBrush(PopupSurfaceColor);
    public static readonly SolidColorBrush PopupBorderBrush = FreezeBrush(PopupBorderColor);
    public static readonly SolidColorBrush WindowBorderBrush = FreezeBrush(WindowBorderColor);

    public static readonly SolidColorBrush PrimaryTextBrush = FreezeBrush(PrimaryTextColor);
    public static readonly SolidColorBrush SecondaryTextBrush = FreezeBrush(SecondaryTextColor);
    public static readonly SolidColorBrush TertiaryTextBrush = FreezeBrush(TertiaryTextColor);
    public static readonly SolidColorBrush DisabledTextBrush = FreezeBrush(DisabledTextColor);
    public static readonly SolidColorBrush OnAccentTextBrush = FreezeBrush(OnAccentTextColor);

    public static readonly SolidColorBrush AccentCyanBrush = FreezeBrush(AccentCyanColor);
    public static readonly SolidColorBrush AccentHoverBrush = FreezeBrush(AccentHoverColor);
    public static readonly SolidColorBrush AccentPressedBrush = FreezeBrush(AccentPressedColor);
    public static readonly SolidColorBrush AccentSubtleFillBrush = FreezeBrush(AccentSubtleFillColor);
    public static readonly SolidColorBrush AccentSubtleBorderBrush = FreezeBrush(AccentSubtleBorderColor);

    public static readonly SolidColorBrush SuccessBrush = FreezeBrush(SuccessColor);
    public static readonly SolidColorBrush SuccessSubtleFillBrush = FreezeBrush(SuccessSubtleFillColor);
    public static readonly SolidColorBrush WarningBrush = FreezeBrush(WarningColor);
    public static readonly SolidColorBrush WarningSubtleFillBrush = FreezeBrush(WarningSubtleFillColor);
    public static readonly SolidColorBrush DangerBrush = FreezeBrush(DangerColor);
    public static readonly SolidColorBrush DangerSubtleFillBrush = FreezeBrush(DangerSubtleFillColor);
    public static readonly SolidColorBrush CaptionCloseHoverBrush = FreezeBrush(CaptionCloseHoverColor);

    public static readonly SolidColorBrush SliderTrackBrush = FreezeBrush(SliderTrackColor);
    public static readonly SolidColorBrush ToggleOffBorderBrush = FreezeBrush(ToggleOffBorderColor);
    public static readonly SolidColorBrush ToggleOffThumbBrush = FreezeBrush(ToggleOffThumbColor);
    public static readonly SolidColorBrush ScrollThumbBrush = FreezeBrush(ScrollThumbColor);
    public static readonly SolidColorBrush ScrollThumbHoverBrush = FreezeBrush(ScrollThumbHoverColor);
    public static readonly SolidColorBrush ScrollThumbDragBrush = FreezeBrush(ScrollThumbDragColor);

    public static readonly SolidColorBrush StageBezelBrush = FreezeBrush(StageBezelColor);
    public static readonly SolidColorBrush StageBezelBorderBrush = FreezeBrush(StageBezelBorderColor);
    public static readonly SolidColorBrush StageTaskbarBrush = FreezeBrush(StageTaskbarColor);
    public static readonly SolidColorBrush StageFrostBrush = FreezeBrush(StageFrostColor);

    public static readonly LinearGradientBrush StageWallpaperBrush = CreateFrozenWallpaperBrush();
    public static readonly RadialGradientBrush StageGlowCyanBrush = CreateFrozenRadialGlow(WpfColor.FromArgb(0x2C, 0x7D, 0xD3, 0xFC));
    public static readonly RadialGradientBrush StageGlowVioletBrush = CreateFrozenRadialGlow(WpfColor.FromArgb(0x22, 0xA7, 0x8B, 0xFA));

    public static readonly WpfPen FocusRingPen = FreezePen(AccentCyanBrush, 1.5);
    public static readonly WpfPen CardBorderPen = FreezePen(CardBorderBrush, 1.0);
    public static readonly WpfPen PillActiveBorderPen = FreezePen(PillActiveBorderBrush, 1.0);
    public static readonly WpfPen RowDividerPen = FreezePen(RowDividerBrush, 1.0);

    public static int ArgbToOpacityPercent(uint argb)
    {
        uint alpha = (argb >> 24) & 0xFFu;
        return Math.Clamp((int)Math.Round(alpha * 100.0 / 255.0), 0, 100);
    }

    public static uint WithOpacityPercent(uint currentArgb, int opacityPercent)
    {
        int clamped = Math.Clamp(opacityPercent, 0, 100);
        uint alpha = (uint)Math.Clamp((int)Math.Round(clamped * 255.0 / 100.0), 0, 255);
        uint rgb = currentArgb == 0 ? 0x0016161Au : (currentArgb & 0x00FFFFFFu);
        if (alpha == 0 && rgb == 0)
        {
            rgb = 0x0016161Au;
        }
        return (alpha << 24) | rgb;
    }

    private static SolidColorBrush FreezeBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static WpfPen FreezePen(System.Windows.Media.Brush brush, double thickness)
    {
        var pen = new WpfPen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    private static LinearGradientBrush CreateFrozenWallpaperBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new WpfPoint(0, 0),
            EndPoint = new WpfPoint(1, 1)
        };
        brush.GradientStops.Add(new GradientStop(WpfColor.FromRgb(0x16, 0x1C, 0x2B), 0.0));
        brush.GradientStops.Add(new GradientStop(WpfColor.FromRgb(0x12, 0x14, 0x1D), 0.55));
        brush.GradientStops.Add(new GradientStop(WpfColor.FromRgb(0x1A, 0x15, 0x25), 1.0));
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush CreateFrozenRadialGlow(WpfColor center)
    {
        var brush = new RadialGradientBrush
        {
            Center = new WpfPoint(0.5, 0.5),
            GradientOrigin = new WpfPoint(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop(center, 0.0));
        brush.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, center.R, center.G, center.B), 1.0));
        brush.Freeze();
        return brush;
    }
}
