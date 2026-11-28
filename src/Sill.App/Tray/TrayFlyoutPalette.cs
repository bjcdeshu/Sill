#nullable enable
using Vortice.Mathematics;

namespace Sill.App.Tray;

/// <summary>
/// Direct2D1 sRGB color palette for the Dark and Light Tray Flyout surfaces.
/// Includes a dedicated WCAG AA-compliant <see cref="AccentText"/> token (#0969A6 in Light mode, >= 5.5:1 contrast).
/// </summary>
public sealed record TrayFlyoutPalette(
    bool IsLight,
    int DwmBorderColorRef,
    Color4 SurfaceBg,
    Color4 CardBg,
    Color4 CardHoverBg,
    Color4 CardBorder,
    Color4 CardTopHighlight,
    Color4 TrackBg,
    Color4 TrackBorder,
    Color4 ActivePillBg,
    Color4 ActivePillBorder,
    Color4 ControlHoverBg,
    Color4 ControlPressedBg,
    Color4 PrimaryText,
    Color4 SecondaryText,
    Color4 TertiaryText,
    Color4 DisabledText,
    Color4 OnAccentText,
    Color4 Accent,
    Color4 AccentText,
    Color4 AccentHover,
    Color4 AccentPressed,
    Color4 AccentSubtleFill,
    Color4 AccentSubtleBorder,
    Color4 SliderTrack,
    Color4 ToggleOffBorder,
    Color4 ToggleOffThumb,
    Color4 Divider,
    Color4 Danger,
    Color4 DangerHoverBg,
    Color4 CoverPlaceholderBg,
    Color4 CoverBorder)
{
    public static TrayFlyoutPalette Dark { get; } = new(
        IsLight: false,
        DwmBorderColorRef: 0x00453A3A,
        SurfaceBg: Rgba(0x1A, 0x1A, 0x20),
        CardBg: Rgba(0x23, 0x23, 0x2B),
        CardHoverBg: Rgba(0x2A, 0x2A, 0x34),
        CardBorder: Rgba(0xFF, 0xFF, 0xFF, 0x14),
        CardTopHighlight: Rgba(0xFF, 0xFF, 0xFF, 0x0E),
        TrackBg: Rgba(0x14, 0x14, 0x18),
        TrackBorder: Rgba(0xFF, 0xFF, 0xFF, 0x12),
        ActivePillBg: Rgba(0x32, 0x32, 0x3C),
        ActivePillBorder: Rgba(0xFF, 0xFF, 0xFF, 0x22),
        ControlHoverBg: Rgba(0x38, 0x38, 0x44),
        ControlPressedBg: Rgba(0x2B, 0x2B, 0x35),
        PrimaryText: Rgba(0xF2, 0xF2, 0xF5),
        SecondaryText: Rgba(0xA3, 0xA3, 0xAE),
        TertiaryText: Rgba(0x7E, 0x7E, 0x8C),
        DisabledText: Rgba(0x58, 0x58, 0x64),
        OnAccentText: Rgba(0x0A, 0x14, 0x1A),
        Accent: Rgba(0x7D, 0xD3, 0xFC),
        AccentText: Rgba(0x7D, 0xD3, 0xFC),
        AccentHover: Rgba(0xA5, 0xE1, 0xFD),
        AccentPressed: Rgba(0x5B, 0xC2, 0xF2),
        AccentSubtleFill: Rgba(0x7D, 0xD3, 0xFC, 0x26),
        AccentSubtleBorder: Rgba(0x7D, 0xD3, 0xFC, 0x5C),
        SliderTrack: Rgba(0x36, 0x36, 0x40),
        ToggleOffBorder: Rgba(0x6E, 0x6E, 0x7A),
        ToggleOffThumb: Rgba(0xA8, 0xA8, 0xB3),
        Divider: Rgba(0xFF, 0xFF, 0xFF, 0x14),
        Danger: Rgba(0xF8, 0x71, 0x71),
        DangerHoverBg: Rgba(0xF8, 0x71, 0x71, 0x24),
        CoverPlaceholderBg: Rgba(0x2D, 0x30, 0x3C),
        CoverBorder: Rgba(0xFF, 0xFF, 0xFF, 0x22));

    public static TrayFlyoutPalette Light { get; } = new(
        IsLight: true,
        DwmBorderColorRef: 0x00D6CDC9,
        SurfaceBg: Rgba(0xF4, 0xF5, 0xF8),
        CardBg: Rgba(0xFF, 0xFF, 0xFF),
        CardHoverBg: Rgba(0xEB, 0xEE, 0xF4),
        CardBorder: Rgba(0x0A, 0x0C, 0x12, 0x1A),
        CardTopHighlight: Rgba(0xFF, 0xFF, 0xFF, 0x00),
        TrackBg: Rgba(0xE4, 0xE6, 0xEC),
        TrackBorder: Rgba(0x0A, 0x0C, 0x12, 0x14),
        ActivePillBg: Rgba(0xFF, 0xFF, 0xFF),
        ActivePillBorder: Rgba(0x0A, 0x0C, 0x12, 0x20),
        ControlHoverBg: Rgba(0xE8, 0xEB, 0xF1),
        ControlPressedBg: Rgba(0xDC, 0xDF, 0xE7),
        PrimaryText: Rgba(0x14, 0x16, 0x1C),
        SecondaryText: Rgba(0x4E, 0x53, 0x61),
        TertiaryText: Rgba(0x62, 0x67, 0x76),
        DisabledText: Rgba(0xA4, 0xA8, 0xB4),
        OnAccentText: Rgba(0xFF, 0xFF, 0xFF),
        Accent: Rgba(0x0B, 0x7F, 0xC7),
        AccentText: Rgba(0x09, 0x69, 0xA6),
        AccentHover: Rgba(0x0A, 0x70, 0xB0),
        AccentPressed: Rgba(0x09, 0x61, 0x99),
        AccentSubtleFill: Rgba(0x0B, 0x7F, 0xC7, 0x1A),
        AccentSubtleBorder: Rgba(0x09, 0x69, 0xA6, 0x5E),
        SliderTrack: Rgba(0xCE, 0xD3, 0xDC),
        ToggleOffBorder: Rgba(0x84, 0x89, 0x96),
        ToggleOffThumb: Rgba(0x5B, 0x60, 0x6E),
        Divider: Rgba(0x0A, 0x0C, 0x12, 0x16),
        Danger: Rgba(0xC9, 0x2A, 0x2A),
        DangerHoverBg: Rgba(0xD9, 0x30, 0x25, 0x18),
        CoverPlaceholderBg: Rgba(0xE4, 0xE8, 0xF0),
        CoverBorder: Rgba(0x0A, 0x0C, 0x12, 0x1A));

    public static TrayFlyoutPalette For(bool isLight) => isLight ? Light : Dark;

    private static Color4 Rgba(byte r, byte g, byte b, byte a = 255) =>
        new(r / 255f, g / 255f, b / 255f, a / 255f);
}
