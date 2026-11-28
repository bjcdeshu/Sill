#nullable enable
using System;

namespace Sill.App.Branding;

public readonly record struct SillIconBarSpec(
    float X,
    float Y,
    float Width,
    float Height,
    float CornerRadius);

public readonly record struct SillIconLayout(
    int CanvasSize,
    float BaseLeft,
    float BaseTop,
    float BaseWidth,
    float BaseHeight,
    float BaseRadius,
    float OuterRimWidth,
    float TabLeft,
    float TabTop,
    float TabWidth,
    float TabHeight,
    float TabTopRadius,
    float ArchStrokeWidth,
    bool PixelHintedBars,
    SillIconBarSpec LeftBar,
    SillIconBarSpec CenterBar,
    SillIconBarSpec RightBar)
{
    public float BaseRight => BaseLeft + BaseWidth;
    public float BaseBottom => BaseTop + BaseHeight;
}

public readonly record struct SillIconPalette(
    uint BaseTopArgb,
    uint BaseBottomArgb,
    uint OuterRimTopArgb,
    uint OuterRimBottomArgb,
    uint GlowCenterArgb,
    uint SillTabTopArgb,
    uint SillTabBottomArgb,
    uint OpenArchTopArgb,
    uint OpenArchBottomArgb,
    uint BarArgb)
{
    public static SillIconPalette Active { get; } = new(
        BaseTopArgb: 0xFF262A38u,
        BaseBottomArgb: 0xFF0E0F15u,
        OuterRimTopArgb: 0x66FFFFFFu,
        OuterRimBottomArgb: 0x3DFFFFFFu,
        GlowCenterArgb: 0x427DD3FCu,
        SillTabTopArgb: 0xF09DE4FFu,
        SillTabBottomArgb: 0xF53D96E0u,
        OpenArchTopArgb: 0xF5FFFFFFu,
        OpenArchBottomArgb: 0x3CFFFFFFu,
        BarArgb: 0xF00B1626u);

    public static SillIconPalette Dimmed { get; } = new(
        BaseTopArgb: 0xF0222329u,
        BaseBottomArgb: 0xF0121317u,
        OuterRimTopArgb: 0x57FFFFFFu,
        OuterRimBottomArgb: 0x33FFFFFFu,
        GlowCenterArgb: 0x00000000u,
        SillTabTopArgb: 0xD98E96A8u,
        SillTabBottomArgb: 0xE05A6172u,
        OpenArchTopArgb: 0xB3E6EAF2u,
        OpenArchBottomArgb: 0x26E6EAF2u,
        BarArgb: 0xD90E1118u);

    public static SillIconPalette ForState(bool dimmed) => dimmed ? Dimmed : Active;
}

/// <summary>
/// Canonical master grid and small-size pixel-hinted geometry for Sill Product Icon #1:
/// squircle dark slate-indigo base + subtle light outer rim + flush-bottom luminous cyan
/// Liquid Glass sill tab + open 3-edge specular arch + 3 strictly symmetric [short, tall, short] soundbars.
/// Every small &amp; intermediate DPI size (16, 20, 24, 28, 32, 36, 40, 48, 64px) snaps soundbar columns
/// to whole pixels and preserves clean cyan breathing margin between outer bars and the specular arch walls.
/// </summary>
public static class SillIconGeometry
{
    public static readonly int[] StandardIcoSizes = { 16, 20, 24, 32, 48, 64, 128, 256 };

    public static SillIconLayout Resolve(int pixelSize)
    {
        int size = Math.Clamp(pixelSize, 12, 512);
        return size switch
        {
            // 16px (100% DPI tray): Tab 2..14 (w=12), Bars w=2 at x=4, 7, 10 -> 1px cyan beside arch walls, 1px inner gaps
            16 => new SillIconLayout(
                CanvasSize: 16,
                BaseLeft: 0f, BaseTop: 0f, BaseWidth: 16f, BaseHeight: 16f, BaseRadius: 4f,
                OuterRimWidth: 1f,
                TabLeft: 2f, TabTop: 8f, TabWidth: 12f, TabHeight: 8f, TabTopRadius: 2.5f,
                ArchStrokeWidth: 1f,
                PixelHintedBars: true,
                LeftBar: new SillIconBarSpec(4f, 11f, 2f, 3f, 0f),
                CenterBar: new SillIconBarSpec(7f, 10f, 2f, 5f, 0f),
                RightBar: new SillIconBarSpec(10f, 11f, 2f, 3f, 0f)),

            // 20px (125% DPI tray): Tab 3..17 (w=14), Bars w=2 at x=5, 9, 13 -> 1px cyan beside 1px arch walls, 2px inner gaps
            20 => new SillIconLayout(
                CanvasSize: 20,
                BaseLeft: 0f, BaseTop: 0f, BaseWidth: 20f, BaseHeight: 20f, BaseRadius: 5f,
                OuterRimWidth: 1f,
                TabLeft: 3f, TabTop: 10f, TabWidth: 14f, TabHeight: 10f, TabTopRadius: 3.0f,
                ArchStrokeWidth: 1f,
                PixelHintedBars: true,
                LeftBar: new SillIconBarSpec(5f, 13f, 2f, 4f, 0f),
                CenterBar: new SillIconBarSpec(9f, 12f, 2f, 6f, 0f),
                RightBar: new SillIconBarSpec(13f, 13f, 2f, 4f, 0f)),

            // 24px (150% DPI tray): Tab 4..20 (w=16), Bars w=2 at x=7, 11, 15 -> 2-2-2-2-2-2-2 symmetric rhythm
            24 => new SillIconLayout(
                CanvasSize: 24,
                BaseLeft: 0f, BaseTop: 0f, BaseWidth: 24f, BaseHeight: 24f, BaseRadius: 6f,
                OuterRimWidth: 1f,
                TabLeft: 4f, TabTop: 12f, TabWidth: 16f, TabHeight: 12f, TabTopRadius: 4.0f,
                ArchStrokeWidth: 1f,
                PixelHintedBars: true,
                LeftBar: new SillIconBarSpec(7f, 16f, 2f, 4f, 0f),
                CenterBar: new SillIconBarSpec(11f, 14f, 2f, 8f, 0f),
                RightBar: new SillIconBarSpec(15f, 16f, 2f, 4f, 0f)),

            // 28px (175% DPI tray): Tab 3..25 (w=22), Bars w=4 at x=6, 12, 18 -> 2px cyan beside 1px arch walls, 2px inner gaps
            28 => new SillIconLayout(
                CanvasSize: 28,
                BaseLeft: 0f, BaseTop: 0f, BaseWidth: 28f, BaseHeight: 28f, BaseRadius: 7f,
                OuterRimWidth: 1f,
                TabLeft: 3f, TabTop: 14f, TabWidth: 22f, TabHeight: 14f, TabTopRadius: 4.5f,
                ArchStrokeWidth: 1f,
                PixelHintedBars: false,
                LeftBar: new SillIconBarSpec(6f, 18f, 4f, 6f, 2f),
                CenterBar: new SillIconBarSpec(12f, 16f, 4f, 10f, 2f),
                RightBar: new SillIconBarSpec(18f, 18f, 4f, 6f, 2f)),

            // 32px (200% DPI tray & canonical master): Tab 5..27 (w=22), Bars w=4 at x=8, 14, 20 -> 2px cyan beside 1px arch walls, 2px inner gaps
            32 => new SillIconLayout(
                CanvasSize: 32,
                BaseLeft: 1f, BaseTop: 1f, BaseWidth: 30f, BaseHeight: 30f, BaseRadius: 8f,
                OuterRimWidth: 1f,
                TabLeft: 5f, TabTop: 16f, TabWidth: 22f, TabHeight: 15f, TabTopRadius: 5.0f,
                ArchStrokeWidth: 1f,
                PixelHintedBars: false,
                LeftBar: new SillIconBarSpec(8f, 21f, 4f, 6f, 2f),
                CenterBar: new SillIconBarSpec(14f, 19f, 4f, 10f, 2f),
                RightBar: new SillIconBarSpec(20f, 21f, 4f, 6f, 2f)),

            // 48px: Tab 8..40 (w=32), Bars w=6 at x=12, 21, 30 -> 2px crisp arch + 2px cyan beside walls, 3px inner gaps
            48 => new SillIconLayout(
                CanvasSize: 48,
                BaseLeft: 2f, BaseTop: 2f, BaseWidth: 44f, BaseHeight: 44f, BaseRadius: 12f,
                OuterRimWidth: 1f,
                TabLeft: 8f, TabTop: 24f, TabWidth: 32f, TabHeight: 22f, TabTopRadius: 7.5f,
                ArchStrokeWidth: 2f,
                PixelHintedBars: false,
                LeftBar: new SillIconBarSpec(12f, 31f, 6f, 10f, 3f),
                CenterBar: new SillIconBarSpec(21f, 28f, 6f, 16f, 3f),
                RightBar: new SillIconBarSpec(30f, 31f, 6f, 10f, 3f)),

            < 32 => ResolveHintedSub32(size),

            _ => ResolveScaledMaster(size)
        };
    }

    public static SillIconLayout ResolveContinuous(float sizeDip)
    {
        float clamped = Math.Clamp(sizeDip, 12f, 512f);
        float s = clamped / 32f;
        float barW = 4f * s;
        float barR = barW * 0.5f;
        return new SillIconLayout(
            CanvasSize: (int)Math.Round(clamped),
            BaseLeft: 1f * s,
            BaseTop: 1f * s,
            BaseWidth: 30f * s,
            BaseHeight: 30f * s,
            BaseRadius: 8f * s,
            OuterRimWidth: Math.Clamp(0.55f * s, 1f, 2.8f),
            TabLeft: 5f * s,
            TabTop: 16f * s,
            TabWidth: 22f * s,
            TabHeight: 15f * s,
            TabTopRadius: 5f * s,
            ArchStrokeWidth: Math.Clamp(0.65f * s, 1f, 3.6f),
            PixelHintedBars: false,
            LeftBar: new SillIconBarSpec(8f * s, 21f * s, barW, 6f * s, barR),
            CenterBar: new SillIconBarSpec(14f * s, 19f * s, barW, 10f * s, barR),
            RightBar: new SillIconBarSpec(20f * s, 21f * s, barW, 6f * s, barR));
    }

    private static SillIconLayout ResolveScaledMaster(int size)
    {
        float s = size / 32f;
        // Whole-pixel stroke widths ensure vertical rim & arch edges align 100% symmetrically to integer pixels
        float rimW = size switch
        {
            <= 56 => 1f,
            <= 160 => 2f,
            _ => 3f
        };
        float archW = size switch
        {
            <= 44 => 1f,
            <= 96 => 2f,
            <= 160 => 3f,
            _ => 4f
        };

        // Snap soundbar columns & heights to whole pixels for all intermediate sizes < 96px (e.g. 36px, 40px @ 250% DPI, 44px, 64px)
        if (size < 96)
        {
            int bw = Math.Max(4, (int)MathF.Round(4f * s));
            if (((size - bw) & 1) != 0)
            {
                bw++;
            }
            int gap = Math.Max(2, (int)MathF.Round(2f * s));
            int cx = (size - bw) / 2;
            int leftX = cx - bw - gap;
            int rightX = cx + bw + gap;

            int sidePad = Math.Max(2, gap);
            int archPx = (int)archW;
            int tabLeft = Math.Max(2, leftX - sidePad - archPx);
            int tabWidth = size - 2 * tabLeft;
            int tabTop = size / 2;
            int baseInset = Math.Max(1, (int)MathF.Round(1f * s));
            int tabHeight = (size - baseInset) - tabTop;

            int tallH = Math.Max(8, (int)MathF.Round(10f * s));
            int shortH = Math.Max(5, (int)MathF.Round(6f * s));
            if (((tallH - shortH) & 1) != 0)
            {
                tallH++;
            }
            int tallY = (int)MathF.Round(19f * s);
            int shortY = tallY + (tallH - shortH) / 2;
            float br = bw * 0.5f;

            return new SillIconLayout(
                CanvasSize: size,
                BaseLeft: baseInset,
                BaseTop: baseInset,
                BaseWidth: size - 2 * baseInset,
                BaseHeight: size - 2 * baseInset,
                BaseRadius: MathF.Round(8f * s),
                OuterRimWidth: rimW,
                TabLeft: tabLeft,
                TabTop: tabTop,
                TabWidth: tabWidth,
                TabHeight: tabHeight,
                TabTopRadius: MathF.Round(5f * s * 2f) * 0.5f,
                ArchStrokeWidth: archW,
                PixelHintedBars: false,
                LeftBar: new SillIconBarSpec(leftX, shortY, bw, shortH, br),
                CenterBar: new SillIconBarSpec(cx, tallY, bw, tallH, br),
                RightBar: new SillIconBarSpec(rightX, shortY, bw, shortH, br));
        }

        float barW = MathF.Round(4f * s);
        float barR = barW * 0.5f;
        float scaledBaseInset = MathF.Round(1f * s);
        float scaledTabLeft = MathF.Round(5f * s);
        return new SillIconLayout(
            CanvasSize: size,
            BaseLeft: scaledBaseInset,
            BaseTop: scaledBaseInset,
            BaseWidth: size - 2f * scaledBaseInset,
            BaseHeight: size - 2f * scaledBaseInset,
            BaseRadius: MathF.Round(8f * s),
            OuterRimWidth: rimW,
            TabLeft: scaledTabLeft,
            TabTop: MathF.Round(16f * s),
            TabWidth: size - 2f * scaledTabLeft,
            TabHeight: (size - scaledBaseInset) - MathF.Round(16f * s),
            TabTopRadius: MathF.Round(5f * s),
            ArchStrokeWidth: archW,
            PixelHintedBars: false,
            LeftBar: new SillIconBarSpec(MathF.Round(8f * s), MathF.Round(21f * s), barW, MathF.Round(6f * s), barR),
            CenterBar: new SillIconBarSpec((size - barW) * 0.5f, MathF.Round(19f * s), barW, MathF.Round(10f * s), barR),
            RightBar: new SillIconBarSpec(size - MathF.Round(8f * s) - barW, MathF.Round(21f * s), barW, MathF.Round(6f * s), barR));
    }

    private static SillIconLayout ResolveHintedSub32(int size)
    {
        float s = size / 32f;
        int barW;
        if (size >= 26)
        {
            barW = (size & 1) == 0 ? 4 : 3;
        }
        else
        {
            barW = (size & 1) == 0 ? 2 : 3;
            if (size < 19 && barW > 2)
            {
                barW = 1;
            }
        }

        int cx = (size - barW) / 2;
        int gap = size >= 22 ? 2 : 1;
        int leftX = cx - barW - gap;
        int rightX = cx + barW + gap;
        int wallPad = gap;
        int tabLeft = Math.Max(2, leftX - wallPad - 1);
        int tabWidth = size - 2 * tabLeft;
        int tabTop = size / 2;
        int tabHeight = size - tabTop;
        int tallH = Math.Max(4, (int)Math.Round(tabHeight * 0.65f));
        int shortH = Math.Max(3, tallH - 2);
        if (((tallH - shortH) & 1) != 0)
        {
            tallH++;
        }
        int tallY = tabTop + Math.Max(1, (tabHeight - tallH) / 2);
        int shortY = tallY + (tallH - shortH) / 2;
        bool aliasedBars = size < 26;
        float barR = aliasedBars ? 0f : barW * 0.5f;

        return new SillIconLayout(
            CanvasSize: size,
            BaseLeft: 0f,
            BaseTop: 0f,
            BaseWidth: size,
            BaseHeight: size,
            BaseRadius: Math.Max(3f, MathF.Round(size * 0.25f)),
            OuterRimWidth: 1f,
            TabLeft: tabLeft,
            TabTop: tabTop,
            TabWidth: tabWidth,
            TabHeight: tabHeight,
            TabTopRadius: Math.Max(2f, MathF.Round(5f * s * 2f) * 0.5f),
            ArchStrokeWidth: 1f,
            PixelHintedBars: aliasedBars,
            LeftBar: new SillIconBarSpec(leftX, shortY, barW, shortH, barR),
            CenterBar: new SillIconBarSpec(cx, tallY, barW, tallH, barR),
            RightBar: new SillIconBarSpec(rightX, shortY, barW, shortH, barR));
    }
}
