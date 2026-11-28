#nullable enable
using System;
using System.Windows;
using System.Windows.Media;
using Sill.Contracts;

using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;

namespace Sill.App.UI;

/// <summary>
/// Immutable color token table for Sill Settings Studio's Dark (#16161A) and Light (#F3F4F7) themes.
/// </summary>
public sealed record StudioPaletteColors(
    WpfColor WindowBackground,
    WpfColor RailSurface,
    WpfColor CardSurface,
    WpfColor PopupSurface,
    WpfColor WindowBorder,
    int DwmBorderColorRef,
    WpfColor RailDivider,
    WpfColor CardBorder,
    WpfColor CardTopHighlight,
    WpfColor PillTrack,
    WpfColor PillActive,
    WpfColor ControlFillHover,
    WpfColor ControlFillPressed,
    WpfColor PillActiveBorder,
    WpfColor PopupBorder,
    WpfColor RowDivider,
    WpfColor RowHover,
    WpfColor NavSelected,
    WpfColor PrimaryText,
    WpfColor SecondaryText,
    WpfColor TertiaryText,
    WpfColor DisabledText,
    WpfColor OnAccentText,
    WpfColor Accent,
    WpfColor AccentHover,
    WpfColor AccentPressed,
    WpfColor AccentSubtleFill,
    WpfColor AccentSubtleBorder,
    WpfColor Success,
    WpfColor SuccessSubtleFill,
    WpfColor Warning,
    WpfColor WarningSubtleFill,
    WpfColor Danger,
    WpfColor DangerSubtleFill,
    WpfColor CaptionCloseHover,
    WpfColor SliderTrack,
    WpfColor ToggleOffBorder,
    WpfColor ToggleOffThumb,
    WpfColor ScrollThumb,
    WpfColor ScrollThumbHover,
    WpfColor ScrollThumbDrag,
    WpfColor StageBezel,
    WpfColor StageBezelBorder)
{
    public static StudioPaletteColors Dark { get; } = new(
        WindowBackground: WpfColor.FromRgb(0x16, 0x16, 0x1A),
        RailSurface: WpfColor.FromRgb(0x1E, 0x1E, 0x24),
        CardSurface: WpfColor.FromRgb(0x23, 0x23, 0x2A),
        PopupSurface: WpfColor.FromRgb(0x28, 0x28, 0x31),
        WindowBorder: WpfColor.FromRgb(0x2B, 0x2B, 0x34),
        DwmBorderColorRef: 0x00342B2B,
        RailDivider: WpfColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF),
        CardBorder: WpfColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF),
        CardTopHighlight: WpfColor.FromArgb(0x0D, 0xFF, 0xFF, 0xFF),
        PillTrack: WpfColor.FromRgb(0x18, 0x18, 0x1D),
        PillActive: WpfColor.FromRgb(0x32, 0x32, 0x3B),
        ControlFillHover: WpfColor.FromRgb(0x3B, 0x3B, 0x46),
        ControlFillPressed: WpfColor.FromRgb(0x2B, 0x2B, 0x34),
        PillActiveBorder: WpfColor.FromArgb(0x1F, 0xFF, 0xFF, 0xFF),
        PopupBorder: WpfColor.FromArgb(0x24, 0xFF, 0xFF, 0xFF),
        RowDivider: WpfColor.FromArgb(0x12, 0xFF, 0xFF, 0xFF),
        RowHover: WpfColor.FromArgb(0x0D, 0xFF, 0xFF, 0xFF),
        NavSelected: WpfColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF),
        PrimaryText: WpfColor.FromRgb(0xF2, 0xF2, 0xF5),
        SecondaryText: WpfColor.FromRgb(0xA3, 0xA3, 0xAE),
        TertiaryText: WpfColor.FromRgb(0x76, 0x76, 0x82),
        DisabledText: WpfColor.FromRgb(0x58, 0x58, 0x64),
        OnAccentText: WpfColor.FromRgb(0x0A, 0x14, 0x1A),
        Accent: WpfColor.FromRgb(0x7D, 0xD3, 0xFC),
        AccentHover: WpfColor.FromRgb(0xA5, 0xE1, 0xFD),
        AccentPressed: WpfColor.FromRgb(0x5B, 0xC2, 0xF2),
        AccentSubtleFill: WpfColor.FromArgb(0x24, 0x7D, 0xD3, 0xFC),
        AccentSubtleBorder: WpfColor.FromArgb(0x59, 0x7D, 0xD3, 0xFC),
        Success: WpfColor.FromRgb(0x34, 0xD3, 0x99),
        SuccessSubtleFill: WpfColor.FromArgb(0x24, 0x34, 0xD3, 0x99),
        Warning: WpfColor.FromRgb(0xFB, 0xBF, 0x24),
        WarningSubtleFill: WpfColor.FromArgb(0x24, 0xFB, 0xBF, 0x24),
        Danger: WpfColor.FromRgb(0xF8, 0x71, 0x71),
        DangerSubtleFill: WpfColor.FromArgb(0x24, 0xF8, 0x71, 0x71),
        CaptionCloseHover: WpfColor.FromRgb(0xC4, 0x2B, 0x1C),
        SliderTrack: WpfColor.FromRgb(0x36, 0x36, 0x40),
        ToggleOffBorder: WpfColor.FromRgb(0x6E, 0x6E, 0x7A),
        ToggleOffThumb: WpfColor.FromRgb(0xA8, 0xA8, 0xB3),
        ScrollThumb: WpfColor.FromArgb(0x38, 0xFF, 0xFF, 0xFF),
        ScrollThumbHover: WpfColor.FromArgb(0x61, 0xFF, 0xFF, 0xFF),
        ScrollThumbDrag: WpfColor.FromArgb(0x85, 0xFF, 0xFF, 0xFF),
        StageBezel: WpfColor.FromRgb(0x0B, 0x0B, 0x0E),
        StageBezelBorder: WpfColor.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));

    public static StudioPaletteColors Light { get; } = new(
        WindowBackground: WpfColor.FromRgb(0xF3, 0xF4, 0xF7),
        RailSurface: WpfColor.FromRgb(0xEB, 0xED, 0xF1),
        CardSurface: WpfColor.FromRgb(0xFF, 0xFF, 0xFF),
        PopupSurface: WpfColor.FromRgb(0xFF, 0xFF, 0xFF),
        WindowBorder: WpfColor.FromRgb(0xD5, 0xD8, 0xDF),
        DwmBorderColorRef: 0x00DFD8D5,
        RailDivider: WpfColor.FromArgb(0x14, 0x0A, 0x0C, 0x12),
        CardBorder: WpfColor.FromArgb(0x1A, 0x0A, 0x0C, 0x12),
        CardTopHighlight: WpfColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF),
        PillTrack: WpfColor.FromRgb(0xE4, 0xE6, 0xEB),
        PillActive: WpfColor.FromRgb(0xFF, 0xFF, 0xFF),
        ControlFillHover: WpfColor.FromRgb(0xE9, 0xEB, 0xF0),
        ControlFillPressed: WpfColor.FromRgb(0xDD, 0xE0, 0xE6),
        PillActiveBorder: WpfColor.FromArgb(0x1F, 0x0A, 0x0C, 0x12),
        PopupBorder: WpfColor.FromArgb(0x24, 0x0A, 0x0C, 0x12),
        RowDivider: WpfColor.FromArgb(0x12, 0x0A, 0x0C, 0x12),
        RowHover: WpfColor.FromArgb(0x0A, 0x0A, 0x0C, 0x12),
        NavSelected: WpfColor.FromArgb(0x14, 0x0A, 0x0C, 0x12),
        PrimaryText: WpfColor.FromRgb(0x14, 0x16, 0x1C),
        SecondaryText: WpfColor.FromRgb(0x4E, 0x53, 0x61),
        TertiaryText: WpfColor.FromRgb(0x76, 0x7B, 0x88),
        DisabledText: WpfColor.FromRgb(0xA9, 0xAD, 0xB8),
        OnAccentText: WpfColor.FromRgb(0xFF, 0xFF, 0xFF),
        Accent: WpfColor.FromRgb(0x0B, 0x7F, 0xC7),
        AccentHover: WpfColor.FromRgb(0x0A, 0x70, 0xB0),
        AccentPressed: WpfColor.FromRgb(0x09, 0x61, 0x99),
        AccentSubtleFill: WpfColor.FromArgb(0x1F, 0x0B, 0x7F, 0xC7),
        AccentSubtleBorder: WpfColor.FromArgb(0x59, 0x0B, 0x7F, 0xC7),
        Success: WpfColor.FromRgb(0x0E, 0x9F, 0x6E),
        SuccessSubtleFill: WpfColor.FromArgb(0x1C, 0x0E, 0x9F, 0x6E),
        Warning: WpfColor.FromRgb(0xB7, 0x79, 0x1F),
        WarningSubtleFill: WpfColor.FromArgb(0x1C, 0xB7, 0x79, 0x1F),
        Danger: WpfColor.FromRgb(0xD9, 0x30, 0x25),
        DangerSubtleFill: WpfColor.FromArgb(0x19, 0xD9, 0x30, 0x25),
        CaptionCloseHover: WpfColor.FromRgb(0xC4, 0x2B, 0x1C),
        SliderTrack: WpfColor.FromRgb(0xD3, 0xD6, 0xDD),
        ToggleOffBorder: WpfColor.FromRgb(0x8A, 0x8F, 0x9C),
        ToggleOffThumb: WpfColor.FromRgb(0x5F, 0x64, 0x72),
        ScrollThumb: WpfColor.FromArgb(0x38, 0x0A, 0x0C, 0x12),
        ScrollThumbHover: WpfColor.FromArgb(0x61, 0x0A, 0x0C, 0x12),
        ScrollThumbDrag: WpfColor.FromArgb(0x85, 0x0A, 0x0C, 0x12),
        StageBezel: WpfColor.FromRgb(0x22, 0x25, 0x2E),
        StageBezelBorder: WpfColor.FromArgb(0x24, 0x0A, 0x0C, 0x12));

    public static StudioPaletteColors For(bool isLight) => isLight ? Light : Dark;
}

/// <summary>
/// Per-STA live-mutable Brush and Pen palette for Sill Settings Studio.
/// Per-STA instances keep Brushes and Pens unfrozen so <see cref="ApplyTheme"/> mutates colors in place
/// across the entire open WPF visual tree in sub-millisecond time without rebuilding pages.
/// Accessing <see cref="Current"/> from a non-initialized thread returns a safe frozen fallback snapshot.
/// </summary>
public sealed class StudioPalette
{
    [ThreadStatic]
    private static StudioPalette? t_current;

    public static StudioPalette FrozenDarkFallback { get; } = new(StudioPaletteColors.Dark, isLight: false, freeze: true);
    public static StudioPalette FrozenLightFallback { get; } = new(StudioPaletteColors.Light, isLight: true, freeze: true);

    public static StudioPalette Current => t_current ?? FrozenDarkFallback;
    public static bool HasCurrentThreadPalette => t_current is not null;

    public static StudioPalette CreateForCurrentThread(bool isLight)
    {
        var palette = new StudioPalette(StudioPaletteColors.For(isLight), isLight, freeze: false);
        t_current = palette;
        return palette;
    }

    public static StudioPalette EnsureForCurrentThread(bool isLight)
    {
        if (t_current is { IsFrozen: false } existing && existing.OwnerThreadId == Environment.CurrentManagedThreadId)
        {
            existing.ApplyTheme(isLight);
            return existing;
        }
        return CreateForCurrentThread(isLight);
    }

    public int OwnerThreadId { get; }
    public bool IsFrozen { get; }
    public bool IsLight { get; private set; }
    public StudioPaletteColors Colors { get; private set; }

    public SolidColorBrush WindowBackgroundBrush { get; }
    public SolidColorBrush RailSurfaceBrush { get; }
    public SolidColorBrush RailDividerBrush { get; }
    public SolidColorBrush CardSurfaceBrush { get; }
    public SolidColorBrush CardBorderBrush { get; }
    public SolidColorBrush CardTopHighlightBrush { get; }

    public SolidColorBrush PillTrackBrush { get; }
    public SolidColorBrush PillActiveBrush { get; }
    public SolidColorBrush ControlFillHoverBrush { get; }
    public SolidColorBrush ControlFillPressedBrush { get; }
    public SolidColorBrush PillActiveBorderBrush { get; }
    public SolidColorBrush RowDividerBrush { get; }
    public SolidColorBrush RowHoverBrush { get; }
    public SolidColorBrush NavSelectedBrush { get; }
    public SolidColorBrush PopupSurfaceBrush { get; }
    public SolidColorBrush PopupBorderBrush { get; }
    public SolidColorBrush WindowBorderBrush { get; }

    public SolidColorBrush PrimaryTextBrush { get; }
    public SolidColorBrush SecondaryTextBrush { get; }
    public SolidColorBrush TertiaryTextBrush { get; }
    public SolidColorBrush DisabledTextBrush { get; }
    public SolidColorBrush OnAccentTextBrush { get; }

    public SolidColorBrush AccentCyanBrush { get; }
    public SolidColorBrush AccentHoverBrush { get; }
    public SolidColorBrush AccentPressedBrush { get; }
    public SolidColorBrush AccentSubtleFillBrush { get; }
    public SolidColorBrush AccentSubtleBorderBrush { get; }

    public SolidColorBrush SuccessBrush { get; }
    public SolidColorBrush SuccessSubtleFillBrush { get; }
    public SolidColorBrush WarningBrush { get; }
    public SolidColorBrush WarningSubtleFillBrush { get; }
    public SolidColorBrush DangerBrush { get; }
    public SolidColorBrush DangerSubtleFillBrush { get; }
    public SolidColorBrush CaptionCloseHoverBrush { get; }

    public SolidColorBrush SliderTrackBrush { get; }
    public SolidColorBrush ToggleOffBorderBrush { get; }
    public SolidColorBrush ToggleOffThumbBrush { get; }
    public SolidColorBrush ScrollThumbBrush { get; }
    public SolidColorBrush ScrollThumbHoverBrush { get; }
    public SolidColorBrush ScrollThumbDragBrush { get; }

    public SolidColorBrush StageBezelBrush { get; }
    public SolidColorBrush StageBezelBorderBrush { get; }

    // IMPORTANT: Never call Freeze() on per-STA Pens! Freezing a WPF Pen freezes its underlying Brush.
    public WpfPen FocusRingPen { get; }
    public WpfPen CardBorderPen { get; }
    public WpfPen PillActiveBorderPen { get; }
    public WpfPen RowDividerPen { get; }
    public WpfPen CardTopHighlightPen { get; }
    public WpfPen ToggleOffBorderPen { get; }
    public WpfPen SecondaryTextPen { get; }

    private StudioPalette(StudioPaletteColors c, bool isLight, bool freeze)
    {
        OwnerThreadId = Environment.CurrentManagedThreadId;
        IsFrozen = freeze;
        IsLight = isLight;
        Colors = c;

        WindowBackgroundBrush = MakeBrush(c.WindowBackground, freeze);
        RailSurfaceBrush = MakeBrush(c.RailSurface, freeze);
        RailDividerBrush = MakeBrush(c.RailDivider, freeze);
        CardSurfaceBrush = MakeBrush(c.CardSurface, freeze);
        CardBorderBrush = MakeBrush(c.CardBorder, freeze);
        CardTopHighlightBrush = MakeBrush(c.CardTopHighlight, freeze);

        PillTrackBrush = MakeBrush(c.PillTrack, freeze);
        PillActiveBrush = MakeBrush(c.PillActive, freeze);
        ControlFillHoverBrush = MakeBrush(c.ControlFillHover, freeze);
        ControlFillPressedBrush = MakeBrush(c.ControlFillPressed, freeze);
        PillActiveBorderBrush = MakeBrush(c.PillActiveBorder, freeze);
        RowDividerBrush = MakeBrush(c.RowDivider, freeze);
        RowHoverBrush = MakeBrush(c.RowHover, freeze);
        NavSelectedBrush = MakeBrush(c.NavSelected, freeze);
        PopupSurfaceBrush = MakeBrush(c.PopupSurface, freeze);
        PopupBorderBrush = MakeBrush(c.PopupBorder, freeze);
        WindowBorderBrush = MakeBrush(c.WindowBorder, freeze);

        PrimaryTextBrush = MakeBrush(c.PrimaryText, freeze);
        SecondaryTextBrush = MakeBrush(c.SecondaryText, freeze);
        TertiaryTextBrush = MakeBrush(c.TertiaryText, freeze);
        DisabledTextBrush = MakeBrush(c.DisabledText, freeze);
        OnAccentTextBrush = MakeBrush(c.OnAccentText, freeze);

        AccentCyanBrush = MakeBrush(c.Accent, freeze);
        AccentHoverBrush = MakeBrush(c.AccentHover, freeze);
        AccentPressedBrush = MakeBrush(c.AccentPressed, freeze);
        AccentSubtleFillBrush = MakeBrush(c.AccentSubtleFill, freeze);
        AccentSubtleBorderBrush = MakeBrush(c.AccentSubtleBorder, freeze);

        SuccessBrush = MakeBrush(c.Success, freeze);
        SuccessSubtleFillBrush = MakeBrush(c.SuccessSubtleFill, freeze);
        WarningBrush = MakeBrush(c.Warning, freeze);
        WarningSubtleFillBrush = MakeBrush(c.WarningSubtleFill, freeze);
        DangerBrush = MakeBrush(c.Danger, freeze);
        DangerSubtleFillBrush = MakeBrush(c.DangerSubtleFill, freeze);
        CaptionCloseHoverBrush = MakeBrush(c.CaptionCloseHover, freeze);

        SliderTrackBrush = MakeBrush(c.SliderTrack, freeze);
        ToggleOffBorderBrush = MakeBrush(c.ToggleOffBorder, freeze);
        ToggleOffThumbBrush = MakeBrush(c.ToggleOffThumb, freeze);
        ScrollThumbBrush = MakeBrush(c.ScrollThumb, freeze);
        ScrollThumbHoverBrush = MakeBrush(c.ScrollThumbHover, freeze);
        ScrollThumbDragBrush = MakeBrush(c.ScrollThumbDrag, freeze);

        StageBezelBrush = MakeBrush(c.StageBezel, freeze);
        StageBezelBorderBrush = MakeBrush(c.StageBezelBorder, freeze);

        FocusRingPen = MakePen(AccentCyanBrush, 1.5, freeze);
        CardBorderPen = MakePen(CardBorderBrush, 1.0, freeze);
        PillActiveBorderPen = MakePen(PillActiveBorderBrush, 1.0, freeze);
        RowDividerPen = MakePen(RowDividerBrush, 1.0, freeze);
        CardTopHighlightPen = MakePen(CardTopHighlightBrush, 1.0, freeze);
        ToggleOffBorderPen = MakePen(ToggleOffBorderBrush, 1.0, freeze);
        SecondaryTextPen = MakePen(SecondaryTextBrush, 1.0, freeze);
    }

    public void ApplyTheme(bool isLight)
    {
        if (IsFrozen)
        {
            throw new InvalidOperationException("Cannot mutate a frozen fallback StudioPalette.");
        }

        StudioPaletteColors c = StudioPaletteColors.For(isLight);
        IsLight = isLight;
        Colors = c;

        WindowBackgroundBrush.Color = c.WindowBackground;
        RailSurfaceBrush.Color = c.RailSurface;
        RailDividerBrush.Color = c.RailDivider;
        CardSurfaceBrush.Color = c.CardSurface;
        CardBorderBrush.Color = c.CardBorder;
        CardTopHighlightBrush.Color = c.CardTopHighlight;

        PillTrackBrush.Color = c.PillTrack;
        PillActiveBrush.Color = c.PillActive;
        ControlFillHoverBrush.Color = c.ControlFillHover;
        ControlFillPressedBrush.Color = c.ControlFillPressed;
        PillActiveBorderBrush.Color = c.PillActiveBorder;
        RowDividerBrush.Color = c.RowDivider;
        RowHoverBrush.Color = c.RowHover;
        NavSelectedBrush.Color = c.NavSelected;
        PopupSurfaceBrush.Color = c.PopupSurface;
        PopupBorderBrush.Color = c.PopupBorder;
        WindowBorderBrush.Color = c.WindowBorder;

        PrimaryTextBrush.Color = c.PrimaryText;
        SecondaryTextBrush.Color = c.SecondaryText;
        TertiaryTextBrush.Color = c.TertiaryText;
        DisabledTextBrush.Color = c.DisabledText;
        OnAccentTextBrush.Color = c.OnAccentText;

        AccentCyanBrush.Color = c.Accent;
        AccentHoverBrush.Color = c.AccentHover;
        AccentPressedBrush.Color = c.AccentPressed;
        AccentSubtleFillBrush.Color = c.AccentSubtleFill;
        AccentSubtleBorderBrush.Color = c.AccentSubtleBorder;

        SuccessBrush.Color = c.Success;
        SuccessSubtleFillBrush.Color = c.SuccessSubtleFill;
        WarningBrush.Color = c.Warning;
        WarningSubtleFillBrush.Color = c.WarningSubtleFill;
        DangerBrush.Color = c.Danger;
        DangerSubtleFillBrush.Color = c.DangerSubtleFill;
        CaptionCloseHoverBrush.Color = c.CaptionCloseHover;

        SliderTrackBrush.Color = c.SliderTrack;
        ToggleOffBorderBrush.Color = c.ToggleOffBorder;
        ToggleOffThumbBrush.Color = c.ToggleOffThumb;
        ScrollThumbBrush.Color = c.ScrollThumb;
        ScrollThumbHoverBrush.Color = c.ScrollThumbHover;
        ScrollThumbDragBrush.Color = c.ScrollThumbDrag;

        StageBezelBrush.Color = c.StageBezel;
        StageBezelBorderBrush.Color = c.StageBezelBorder;
    }

    private static SolidColorBrush MakeBrush(WpfColor color, bool freeze)
    {
        var brush = new SolidColorBrush(color);
        if (freeze)
        {
            brush.Freeze();
        }
        return brush;
    }

    private static WpfPen MakePen(System.Windows.Media.Brush brush, double thickness, bool freeze)
    {
        var pen = new WpfPen(brush, thickness);
        if (freeze)
        {
            pen.Freeze();
        }
        return pen;
    }
}

/// <summary>
/// Design tokens and per-STA live-theme accessors for Sill Settings Studio.
/// </summary>
public static class WinShunStudioTokens
{
    public static readonly WpfFontFamily UiFont = new("Segoe UI Variable Text, Microsoft YaHei UI");
    public static readonly SolidColorBrush CaptionCloseHoverForegroundBrush = FreezeStaticBrush(WpfColor.FromRgb(0xFF, 0xFF, 0xFF));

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

    // Live color accessors
    public static WpfColor WindowBackgroundColor => StudioPalette.Current.Colors.WindowBackground;
    public static WpfColor RailSurfaceColor => StudioPalette.Current.Colors.RailSurface;
    public static WpfColor RailDividerColor => StudioPalette.Current.Colors.RailDivider;
    public static WpfColor CardSurfaceColor => StudioPalette.Current.Colors.CardSurface;
    public static WpfColor CardBorderColor => StudioPalette.Current.Colors.CardBorder;
    public static WpfColor CardTopHighlightColor => StudioPalette.Current.Colors.CardTopHighlight;
    public static WpfColor PillTrackColor => StudioPalette.Current.Colors.PillTrack;
    public static WpfColor PillActiveColor => StudioPalette.Current.Colors.PillActive;
    public static WpfColor ControlFillHoverColor => StudioPalette.Current.Colors.ControlFillHover;
    public static WpfColor ControlFillPressedColor => StudioPalette.Current.Colors.ControlFillPressed;
    public static WpfColor PillActiveBorderColor => StudioPalette.Current.Colors.PillActiveBorder;
    public static WpfColor RowDividerColor => StudioPalette.Current.Colors.RowDivider;
    public static WpfColor RowHoverColor => StudioPalette.Current.Colors.RowHover;
    public static WpfColor NavSelectedColor => StudioPalette.Current.Colors.NavSelected;
    public static WpfColor PopupSurfaceColor => StudioPalette.Current.Colors.PopupSurface;
    public static WpfColor PopupBorderColor => StudioPalette.Current.Colors.PopupBorder;
    public static WpfColor WindowBorderColor => StudioPalette.Current.Colors.WindowBorder;
    public static WpfColor PrimaryTextColor => StudioPalette.Current.Colors.PrimaryText;
    public static WpfColor SecondaryTextColor => StudioPalette.Current.Colors.SecondaryText;
    public static WpfColor TertiaryTextColor => StudioPalette.Current.Colors.TertiaryText;
    public static WpfColor DisabledTextColor => StudioPalette.Current.Colors.DisabledText;
    public static WpfColor OnAccentTextColor => StudioPalette.Current.Colors.OnAccentText;
    public static WpfColor AccentCyanColor => StudioPalette.Current.Colors.Accent;
    public static WpfColor AccentHoverColor => StudioPalette.Current.Colors.AccentHover;
    public static WpfColor AccentPressedColor => StudioPalette.Current.Colors.AccentPressed;
    public static WpfColor AccentSubtleFillColor => StudioPalette.Current.Colors.AccentSubtleFill;
    public static WpfColor AccentSubtleBorderColor => StudioPalette.Current.Colors.AccentSubtleBorder;
    public static WpfColor SuccessColor => StudioPalette.Current.Colors.Success;
    public static WpfColor WarningColor => StudioPalette.Current.Colors.Warning;
    public static WpfColor DangerColor => StudioPalette.Current.Colors.Danger;

    // Per-STA live Brush & Pen accessors
    public static SolidColorBrush WindowBackgroundBrush => StudioPalette.Current.WindowBackgroundBrush;
    public static SolidColorBrush RailSurfaceBrush => StudioPalette.Current.RailSurfaceBrush;
    public static SolidColorBrush RailDividerBrush => StudioPalette.Current.RailDividerBrush;
    public static SolidColorBrush CardSurfaceBrush => StudioPalette.Current.CardSurfaceBrush;
    public static SolidColorBrush CardBorderBrush => StudioPalette.Current.CardBorderBrush;
    public static SolidColorBrush CardTopHighlightBrush => StudioPalette.Current.CardTopHighlightBrush;

    public static SolidColorBrush PillTrackBrush => StudioPalette.Current.PillTrackBrush;
    public static SolidColorBrush PillActiveBrush => StudioPalette.Current.PillActiveBrush;
    public static SolidColorBrush ControlFillHoverBrush => StudioPalette.Current.ControlFillHoverBrush;
    public static SolidColorBrush ControlFillPressedBrush => StudioPalette.Current.ControlFillPressedBrush;
    public static SolidColorBrush PillActiveBorderBrush => StudioPalette.Current.PillActiveBorderBrush;
    public static SolidColorBrush RowDividerBrush => StudioPalette.Current.RowDividerBrush;
    public static SolidColorBrush RowHoverBrush => StudioPalette.Current.RowHoverBrush;
    public static SolidColorBrush NavSelectedBrush => StudioPalette.Current.NavSelectedBrush;
    public static SolidColorBrush PopupSurfaceBrush => StudioPalette.Current.PopupSurfaceBrush;
    public static SolidColorBrush PopupBorderBrush => StudioPalette.Current.PopupBorderBrush;
    public static SolidColorBrush WindowBorderBrush => StudioPalette.Current.WindowBorderBrush;

    public static SolidColorBrush PrimaryTextBrush => StudioPalette.Current.PrimaryTextBrush;
    public static SolidColorBrush SecondaryTextBrush => StudioPalette.Current.SecondaryTextBrush;
    public static SolidColorBrush TertiaryTextBrush => StudioPalette.Current.TertiaryTextBrush;
    public static SolidColorBrush DisabledTextBrush => StudioPalette.Current.DisabledTextBrush;
    public static SolidColorBrush OnAccentTextBrush => StudioPalette.Current.OnAccentTextBrush;

    public static SolidColorBrush AccentCyanBrush => StudioPalette.Current.AccentCyanBrush;
    public static SolidColorBrush AccentHoverBrush => StudioPalette.Current.AccentHoverBrush;
    public static SolidColorBrush AccentPressedBrush => StudioPalette.Current.AccentPressedBrush;
    public static SolidColorBrush AccentSubtleFillBrush => StudioPalette.Current.AccentSubtleFillBrush;
    public static SolidColorBrush AccentSubtleBorderBrush => StudioPalette.Current.AccentSubtleBorderBrush;

    public static SolidColorBrush SuccessBrush => StudioPalette.Current.SuccessBrush;
    public static SolidColorBrush SuccessSubtleFillBrush => StudioPalette.Current.SuccessSubtleFillBrush;
    public static SolidColorBrush WarningBrush => StudioPalette.Current.WarningBrush;
    public static SolidColorBrush WarningSubtleFillBrush => StudioPalette.Current.WarningSubtleFillBrush;
    public static SolidColorBrush DangerBrush => StudioPalette.Current.DangerBrush;
    public static SolidColorBrush DangerSubtleFillBrush => StudioPalette.Current.DangerSubtleFillBrush;
    public static SolidColorBrush CaptionCloseHoverBrush => StudioPalette.Current.CaptionCloseHoverBrush;

    public static SolidColorBrush SliderTrackBrush => StudioPalette.Current.SliderTrackBrush;
    public static SolidColorBrush ToggleOffBorderBrush => StudioPalette.Current.ToggleOffBorderBrush;
    public static SolidColorBrush ToggleOffThumbBrush => StudioPalette.Current.ToggleOffThumbBrush;
    public static SolidColorBrush ScrollThumbBrush => StudioPalette.Current.ScrollThumbBrush;
    public static SolidColorBrush ScrollThumbHoverBrush => StudioPalette.Current.ScrollThumbHoverBrush;
    public static SolidColorBrush ScrollThumbDragBrush => StudioPalette.Current.ScrollThumbDragBrush;

    public static SolidColorBrush StageBezelBrush => StudioPalette.Current.StageBezelBrush;
    public static SolidColorBrush StageBezelBorderBrush => StudioPalette.Current.StageBezelBorderBrush;

    public static WpfPen FocusRingPen => StudioPalette.Current.FocusRingPen;
    public static WpfPen CardBorderPen => StudioPalette.Current.CardBorderPen;
    public static WpfPen PillActiveBorderPen => StudioPalette.Current.PillActiveBorderPen;
    public static WpfPen RowDividerPen => StudioPalette.Current.RowDividerPen;
    public static WpfPen CardTopHighlightPen => StudioPalette.Current.CardTopHighlightPen;
    public static WpfPen ToggleOffBorderPen => StudioPalette.Current.ToggleOffBorderPen;
    public static WpfPen SecondaryTextPen => StudioPalette.Current.SecondaryTextPen;

    public static int ArgbToOpacityPercent(uint argb) => SillTheme.GlassOpacityPercent(argb);

    public static uint WithOpacityPercent(uint currentArgb, int opacityPercent) =>
        SillTheme.WithGlassOpacityPercent(currentArgb, opacityPercent);

    private static SolidColorBrush FreezeStaticBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
