#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sill.App.Branding;
using Sill.App.Hotkeys;
using Sill.App.Platform;
using Sill.App.Services;
using Sill.App.Tray;
using Sill.App.UI;
using Sill.Contracts;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.WIC;
using Xunit;

using ThemeMode = Sill.Contracts.ThemeMode;
using GdiColor = System.Drawing.Color;
using GdiFont = System.Drawing.Font;
using GdiFontStyle = System.Drawing.FontStyle;
using GdiPen = System.Drawing.Pen;
using GdiSolidBrush = System.Drawing.SolidBrush;

namespace Sill.App.Tests;

public sealed class TrayAndBrandingTests
{
    private static string ResolveRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "Sill.sln")))
            {
                return Path.GetFullPath(dir);
            }
            dir = Path.GetFullPath(Path.Combine(dir, ".."));
        }
        throw new DirectoryNotFoundException("Could not locate Sill.sln root.");
    }

    [Fact]
    public void TrayFlyoutModel_Placement_CoverCrop_AndLayoutHitTesting_SatisfyV030Spec()
    {
        var track = new TrackMetadata(new TrackKey("k1"), "晴天", new[] { "周杰伦" }, "叶惠美", 269_000);
        var media = new MediaSnapshot(
            1,
            "cloudmusic.exe",
            "cloudmusic.exe",
            track,
            null,
            new ClockAnchor(1, 100, 0, 1.0, 0, 0, PlayState.Playing, ClockQuality.Probed),
            TransportCapabilities.Play | TransportCapabilities.Pause | TransportCapabilities.Next | TransportCapabilities.Previous,
            Array.Empty<SessionSummary>());

        // SystemUsesLightTheme = true, AppsUseLightTheme = false -> ThemeMode.System resolves Flyout as Light!
        var env = EnvironmentSnapshot.Default with
        {
            AppsUseLightTheme = false,
            SystemUsesLightTheme = true
        };

        AppSettings settings = AppSettings.CreateDefault() with
        {
            Appearance = AppSettings.CreateDefault().Appearance with
            {
                Theme = ThemeMode.System,
                DockMode = IslandDockMode.Floating,
                GlassTintArgb = AppearanceSettings.DefaultGlassTintArgb,
                GlassBlurEnabled = true,
                TwoLines = true,
                HideTranslation = false,
                Secondary = SecondLineMode.Translation
            }
        };

        var scene = new OverlayScene(
            Revision: 5,
            Media: media,
            Environment: env,
            Lyrics: null,
            Settings: settings,
            TrackOffsetMs: -200,
            Suppression: SuppressionFlags.None,
            InteractiveLocked: false,
            MiniPlayerExpanded: false,
            CompactMode: false,
            DimmedPaused: false,
            ToastUntilQpc: null);

        var hotkeys = new[]
        {
            new HotkeyBindingStatus(
                AppCommandKind.ToggleVisible,
                HotModifiers.Alt | HotModifiers.Shift,
                0x44,
                HotModifiers.Alt | HotModifiers.Shift,
                GlobalHotkeyManager.VkL,
                HotkeyRegistrationState.FallbackActive,
                1409),
            new HotkeyBindingStatus(
                AppCommandKind.RefreshLyrics,
                HotModifiers.Alt | HotModifiers.Shift,
                0x52,
                HotModifiers.Alt | HotModifiers.Shift,
                0x52,
                HotkeyRegistrationState.RegisteredPreferred,
                0)
        };

        TrayFlyoutModel model = TrayFlyoutModel.Build(scene, hotkeys);
        Assert.True(model.IsLight);
        Assert.Equal(ThemeMode.System, model.Theme);
        Assert.True(model.IsIslandVisible);
        Assert.Equal("Alt+Shift+L", model.ToggleHotkeyHint);
        Assert.Equal("晴天", model.TrackTitle);
        Assert.Equal("周杰伦", model.TrackArtist);
        Assert.True(model.ShowResetFloatingButton);
        Assert.Equal(35, model.GlassOpacityPercent);
        Assert.Equal("35% 通透（默认）", model.GlassOpacityReadout);
        Assert.True(model.TwoLineTranslationActive);
        Assert.Equal("-0.2s", model.OffsetReadout);

        // Plain opacity preset readouts
        Assert.Equal("20% 高透", TrayFlyoutModel.FormatOpacityReadout(20));
        Assert.Equal("35% 通透（默认）", TrayFlyoutModel.FormatOpacityReadout(35));
        Assert.Equal("50% 标准", TrayFlyoutModel.FormatOpacityReadout(50));
        Assert.Equal("75% 浓色", TrayFlyoutModel.FormatOpacityReadout(75));
        Assert.Equal("100% 纯色", TrayFlyoutModel.FormatOpacityReadout(100));
        Assert.Equal("42%", TrayFlyoutModel.FormatOpacityReadout(42));

        // 1. Top StartAllBack auto-hide taskbar at Y = 0 (even near rightmost corner X = 2548, Y = 14 @ 125% 120 DPI) -> opens BELOW tray icon!
        var mon2560 = new RectPx(0, 0, 2560, 1440);
        var topIcon = new RectPx(2536, 4, 2556, 24);
        RectPx topBounds = TrayFlyoutPlacement.ComputeBounds(topIcon, (2546, 14), mon2560, mon2560, 120u, out TrayAnchorEdge topEdge);
        Assert.Equal(TrayAnchorEdge.Top, topEdge);
        Assert.Equal(430, topBounds.Width);  // ceil(344 * 1.25)
        Assert.Equal(425, topBounds.Height); // ceil(340 * 1.25)
        Assert.Equal(34, topBounds.Top);     // icon.Bottom (24) + gap (10)
        Assert.True(topBounds.Right <= 2560 - 12);

        // 2. Bottom Windows 11 taskbar @ 125% DPI -> opens ABOVE tray icon!
        var bottomWork = new RectPx(0, 0, 2560, 1380);
        var bottomIcon = new RectPx(2380, 1390, 2404, 1414);
        RectPx botBounds = TrayFlyoutPlacement.ComputeBounds(bottomIcon, (2392, 1402), mon2560, bottomWork, 120u, out TrayAnchorEdge botEdge);
        Assert.Equal(TrayAnchorEdge.Bottom, botEdge);
        Assert.True(botBounds.Bottom <= bottomWork.Bottom - 12);

        // 3. Stale/far iconRect (> 24px away from cursor) falls back cleanly to cursor point
        RectPx fallbackAnchor = TrayFlyoutPlacement.ResolveAnchorRect(new RectPx(100, 100, 120, 120), (2400, 12));
        Assert.Equal(2400, fallbackAnchor.Left);
        Assert.Equal(12, fallbackAnchor.Top);

        // 3b. Extreme 400% (384 DPI) scaling on 1080p work-area clamps effective DPI so entire 344x340 DIP card fits inside workBounds!
        var work1080 = new RectPx(0, 0, 1920, 1020);
        uint clampedDpi = TrayFlyoutPlacement.ComputeEffectiveDpi(work1080, 384u);
        Assert.InRange(clampedDpi, 96u, 288u);
        RectPx extremeBounds = TrayFlyoutPlacement.ComputeBounds(null, (1800, 1000), new RectPx(0, 0, 1920, 1080), work1080, 384u, out _);
        Assert.True(extremeBounds.Width <= work1080.Width - 12);
        Assert.True(extremeBounds.Height <= work1080.Height - 12);

        // 3c. Keyboard Tab / Shift+Tab focus order skips ResetFloatingPosition when docked and includes it when Floating
        Assert.Equal(TrayFlyoutHitTarget.VisibilityToggle, TrayFlyoutLayout.StepKeyboardTarget(TrayFlyoutHitTarget.None, reverse: false, isFloatingDock: false, hasActiveSession: true));
        Assert.Equal(TrayFlyoutHitTarget.FooterQuit, TrayFlyoutLayout.StepKeyboardTarget(TrayFlyoutHitTarget.None, reverse: true, isFloatingDock: false, hasActiveSession: true));
        Assert.Equal(TrayFlyoutHitTarget.OpacitySlider, TrayFlyoutLayout.StepKeyboardTarget(TrayFlyoutHitTarget.DockFloating, reverse: false, isFloatingDock: false, hasActiveSession: true));
        Assert.Equal(TrayFlyoutHitTarget.ResetFloatingPosition, TrayFlyoutLayout.StepKeyboardTarget(TrayFlyoutHitTarget.DockFloating, reverse: false, isFloatingDock: true, hasActiveSession: true));
        Assert.Equal(TrayFlyoutHitTarget.DockBottom, TrayFlyoutLayout.StepKeyboardTarget(TrayFlyoutHitTarget.NowPlayingSearch, reverse: false, isFloatingDock: false, hasActiveSession: false));

        // 4. Layout Hit-Testing across all 7 rows + Floating inline reset button + Slider snap stops
        Assert.Equal(TrayFlyoutHitTarget.VisibilityToggle, TrayFlyoutLayout.HitTest(88f, 26f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.VisibilityToggle, TrayFlyoutLayout.HitTest(136f, 26f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.ThemeSystem, TrayFlyoutLayout.HitTest(190f, 26f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.ThemeLight, TrayFlyoutLayout.HitTest(250f, 26f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.ThemeDark, TrayFlyoutLayout.HitTest(310f, 26f, isFloatingDock: false));

        Assert.Equal(TrayFlyoutHitTarget.NowPlayingSearch, TrayFlyoutLayout.HitTest(110f, 80f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.TransportPrevious, TrayFlyoutLayout.HitTest(234f, 84f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.TransportPlayPause, TrayFlyoutLayout.HitTest(270f, 84f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.TransportNext, TrayFlyoutLayout.HitTest(306f, 84f, isFloatingDock: false));

        // When NOT floating, x=316 hits DockFloating segment; when Floating, x=316 hits inline ResetFloatingPosition!
        Assert.Equal(TrayFlyoutHitTarget.DockFloating, TrayFlyoutLayout.HitTest(316f, 140f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.ResetFloatingPosition, TrayFlyoutLayout.HitTest(316f, 140f, isFloatingDock: true));
        Assert.Equal(TrayFlyoutHitTarget.DockBottom, TrayFlyoutLayout.HitTest(40f, 140f, isFloatingDock: true));
        Assert.Equal(TrayFlyoutHitTarget.DockTop, TrayFlyoutLayout.HitTest(150f, 140f, isFloatingDock: true));

        Assert.True(TrayFlyoutLayout.IsPointInOpacityRow(170f, 188f));
        Assert.False(TrayFlyoutLayout.IsPointInOpacityRow(170f, 90f));
        Assert.Equal(TrayFlyoutHitTarget.OpacitySlider, TrayFlyoutLayout.HitTest(170f, 194f, isFloatingDock: false));
        foreach (int stop in new[] { 0, 20, 35, 50, 75, 100 })
        {
            float sx = TrayFlyoutLayout.PercentToSliderX(stop);
            Assert.Equal(stop, TrayFlyoutLayout.SliderXToPercent(sx + 2.5f, allowMagneticSnap: true));
        }

        Assert.Equal(TrayFlyoutHitTarget.ChipTwoLineTranslation, TrayFlyoutLayout.HitTest(60f, 230f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.ChipGlassBlur, TrayFlyoutLayout.HitTest(170f, 230f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.ChipRefreshLyrics, TrayFlyoutLayout.HitTest(280f, 230f, isFloatingDock: false));

        Assert.Equal(TrayFlyoutHitTarget.OffsetMinus100, TrayFlyoutLayout.HitTest(198f, 266f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.OffsetReset, TrayFlyoutLayout.HitTest(252f, 266f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.OffsetPlus100, TrayFlyoutLayout.HitTest(308f, 266f, isFloatingDock: false));

        Assert.Equal(TrayFlyoutHitTarget.FooterOpenSettings, TrayFlyoutLayout.HitTest(90f, 312f, isFloatingDock: false));
        Assert.Equal(TrayFlyoutHitTarget.FooterQuit, TrayFlyoutLayout.HitTest(250f, 312f, isFloatingDock: false));

        // 5. Verify non-square 16:9 cover art center-crops cleanly to square without stretching or throwing!
        byte[] wideCoverPng;
        using (var wideBmp = new Bitmap(160, 90, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (Graphics wg = Graphics.FromImage(wideBmp))
        {
            wg.Clear(GdiColor.FromArgb(0x22, 0x55, 0x88));
            using var ms = new MemoryStream();
            wideBmp.Save(ms, ImageFormat.Png);
            wideCoverPng = ms.ToArray();
        }
        var widePayload = new ArtworkPayload("wide-16x9", "image/png", wideCoverPng, 0xFF225588);

        using (ID2D1Factory1 d2d = D2D1.D2D1CreateFactory<ID2D1Factory1>())
        using (var wic = new IWICImagingFactory())
        using (IWICBitmap wb = wic.CreateBitmap(64, 64, Vortice.WIC.PixelFormat.Format32bppPBGRA, BitmapCreateCacheOption.CacheOnLoad))
        using (ID2D1RenderTarget rt = d2d.CreateWicBitmapRenderTarget(
            wb,
            new RenderTargetProperties(
                RenderTargetType.Default,
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96f, 96f, RenderTargetUsage.None, FeatureLevel.Default)))
        {
            using ID2D1Bitmap? decoded = TrayFlyoutRenderer.TryDecodeCoverBitmap(wic, rt, widePayload, 44, 96f);
            Assert.NotNull(decoded);
            Assert.Equal(44, decoded!.PixelSize.Width);
            Assert.Equal(44, decoded.PixelSize.Height);
        }

        // 6. Offscreen Direct2D1 TrayFlyoutRenderer check at 120 DPI (125%) & 144 DPI (150%) in both Light & Dark themes
        byte[] lightPng125 = TrayFlyoutRenderer.RenderOffscreenPngBytes(model with { Cover = widePayload }, default, dpi: 120, roundedCardPreview: true);
        byte[] darkPng150 = TrayFlyoutRenderer.RenderOffscreenPngBytes(model with { IsLight = false, Theme = ThemeMode.Dark }, default, dpi: 144, roundedCardPreview: true);
        Assert.True(lightPng125.Length > 8000);
        Assert.True(darkPng150.Length > 8000);
    }

    [Fact]
    public void ProductIcon1_MultiSizeIcoPackager_Freshness_AndZeroFloweryWords_SatisfyInvariants()
    {
        string repoRoot = ResolveRepoRoot();
        string icoPath = Path.Combine(repoRoot, "src", "Sill.App", "Assets", "Sill.ico");

        string? generateIcoEnv = Environment.GetEnvironmentVariable("SILL_REGENERATE_ASSETS");
        if (string.Equals(generateIcoEnv, "1", StringComparison.Ordinal) || !File.Exists(icoPath))
        {
            SillIconPackager.WriteIcoFile(icoPath, dimmed: false);
        }

        byte[] expectedIco = SillIconPackager.BuildMultiSizeIcoBytes(SillIconGeometry.StandardIcoSizes, dimmed: false);
        byte[] committedIco = File.ReadAllBytes(icoPath);
        Assert.Equal(expectedIco, committedIco);

        IReadOnlyList<IcoFrameEntry> frames = SillIconPackager.ParseIcoFrames(committedIco);
        Assert.Equal(8, frames.Count);
        Assert.Equal(SillIconGeometry.StandardIcoSizes, frames.Select(f => f.Width).ToArray());
        Assert.All(frames, f =>
        {
            Assert.Equal(f.Width, f.Height);
            Assert.Equal((ushort)1, f.Planes);
            Assert.Equal((ushort)32, f.BitCount);
            Assert.Equal(f.Width >= 128, f.IsPngEncoded);
        });

        // Verify Win32 Icon parser & horizontal symmetry across all standard + intermediate DPI tray sizes (including 28px & 40px!)
        int[] allTestedSizes = { 16, 20, 24, 28, 32, 36, 40, 48, 64, 128, 256 };
        foreach (int px in allTestedSizes)
        {
            if (SillIconGeometry.StandardIcoSizes.Contains(px))
            {
                using var ms = new MemoryStream(committedIco, writable: false);
                using var icon = new Icon(ms, new System.Drawing.Size(px, px));
                Assert.True(icon.Width > 0 && icon.Height > 0);
            }

            using SafeIconHandle active = SillVectorIconFactory.CreateTrayIcon(px, dimmed: false);
            using SafeIconHandle dimmed = SillVectorIconFactory.CreateTrayIcon(px, dimmed: true);
            Assert.False(active.IsInvalid);
            Assert.False(dimmed.IsInvalid);

            SillIconLayout layout = SillIconGeometry.Resolve(px);
            // Ensure outer soundbars NEVER collide with the white specular arch side stroke!
            float leftCyanGap = layout.LeftBar.X - (layout.TabLeft + layout.ArchStrokeWidth);
            Assert.True(leftCyanGap >= 0.99f, $"Size {px}px has insufficient cyan gap ({leftCyanGap:F2}px) between arch wall and left bar.");

            using Bitmap bmp = SillVectorIconFactory.RenderVectorBitmap(px, dimmed: false);
            int midY = (int)MathF.Round(layout.CenterBar.Y + layout.CenterBar.Height * 0.5f);
            for (int x = 0; x < px / 2; x++)
            {
                GdiColor leftPx = bmp.GetPixel(x, midY);
                GdiColor rightPx = bmp.GetPixel(px - 1 - x, midY);
                Assert.Equal(leftPx.R, rightPx.R);
                Assert.Equal(leftPx.G, rightPx.G);
                Assert.Equal(leftPx.B, rightPx.B);
                Assert.Equal(leftPx.A, rightPx.A);
            }
        }

        // Verify zero flowery theme/opacity words anywhere in src/Sill.App/**
        string[] forbiddenWords = { "冰晶", "轻透", "深邃", "纯黑", "烟熏", "曜石" };
        string appSrcDir = Path.Combine(repoRoot, "src", "Sill.App");
        foreach (string csFile in Directory.EnumerateFiles(appSrcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (csFile.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                csFile.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string sourceText = File.ReadAllText(csFile);
            foreach (string word in forbiddenWords)
            {
                Assert.DoesNotContain(word, sourceText);
            }
        }

        // Optional offscreen visual preview export for Claude visual review & Swarm timeline screenshots
        string? exportDir = Environment.GetEnvironmentVariable("SILL_EXPORT_PREVIEW_DIR");
        if (!string.IsNullOrWhiteSpace(exportDir))
        {
            Directory.CreateDirectory(exportDir);
            ExportIconContactSheet(Path.Combine(exportDir, "sill_v030_icon1_contact_sheet.png"));
            ExportDualThemeFlyoutSheet(Path.Combine(exportDir, "sill_v030_tray_flyout_dual_theme.png"));
            ExportDualThemeStudioSheet(Path.Combine(exportDir, "sill_v030_studio_dual_theme.png"));
        }
    }

    private static void ExportIconContactSheet(string outPath)
    {
        const int width = 1520;
        const int height = 900;
        using var sheet = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(sheet);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(GdiColor.FromArgb(0x11, 0x12, 0x16));

        using var titleFont = new GdiFont("Microsoft YaHei UI", 15f, GdiFontStyle.Bold, GraphicsUnit.Pixel);
        using var labelFont = new GdiFont("Consolas", 12f, GdiFontStyle.Regular, GraphicsUnit.Pixel);
        using var whiteBrush = new GdiSolidBrush(GdiColor.FromArgb(0xF2, 0xF2, 0xF5));
        using var subBrush = new GdiSolidBrush(GdiColor.FromArgb(0x9E, 0xA2, 0xB0));
        using var darkTextBrush = new GdiSolidBrush(GdiColor.FromArgb(0x14, 0x16, 0x1C));

        g.DrawString("Sill v0.3.0 — Product Icon #1 Multi-Size Contact Sheet (Light #EEF2F6 & Dark #18181C Taskbars + 4x Pixel Grid)", titleFont, whiteBrush, 28, 20);

        // Band 1: Light Taskbar (#EEF2F6)
        Rectangle lightBand = new(28, 58, width - 56, 310);
        using (var lb = new GdiSolidBrush(GdiColor.FromArgb(0xEE, 0xF2, 0xF6)))
        {
            g.FillRectangle(lb, lightBand);
        }
        g.DrawString("Light Taskbar (#EEF2F6) — Active (left) & Dimmed/Hidden (right) @ 1:1 Native Scale", titleFont, darkTextBrush, 44, 72);
        DrawIconRowOnBackdrop(g, labelFont, darkTextBrush, startX: 48, centerY: 215, dimmed: false);
        DrawIconRowOnBackdrop(g, labelFont, darkTextBrush, startX: 1050, centerY: 215, dimmed: true, maxPx: 64);

        // Band 2: Dark Taskbar (#18181C)
        Rectangle darkBand = new(28, 386, width - 56, 310);
        using (var db = new GdiSolidBrush(GdiColor.FromArgb(0x18, 0x18, 0x1C)))
        using (var dp = new GdiPen(GdiColor.FromArgb(45, 255, 255, 255), 1f))
        {
            g.FillRectangle(db, darkBand);
            g.DrawRectangle(dp, darkBand);
        }
        g.DrawString("Dark Taskbar (#18181C) — Active (left) & Dimmed/Hidden (right) @ 1:1 Native Scale", titleFont, whiteBrush, 44, 400);
        DrawIconRowOnBackdrop(g, labelFont, whiteBrush, startX: 48, centerY: 543, dimmed: false);
        DrawIconRowOnBackdrop(g, labelFont, whiteBrush, startX: 1050, centerY: 543, dimmed: true, maxPx: 64);

        // Bottom strip: 4x Nearest-Neighbor Pixel-Hinted Inspection across all Windows tray DPIs: 16, 20 (125%), 24 (150%), 28 (175%), 32 (200%), 40 (250%)
        g.DrawString("4x Nearest-Neighbor Tray DPI Grid:", titleFont, whiteBrush, 28, 720);
        int[] trayInspectSizes = { 16, 20, 24, 28, 32, 40 };
        int mx = 340;
        foreach (int sz in trayInspectSizes)
        {
            using Bitmap iconBmp = SillVectorIconFactory.RenderVectorBitmap(sz, dimmed: false);
            int zoom = 4;
            int zw = sz * zoom;
            int zy = 712 + (148 - zw) / 2;

            // Clean symmetric half-light / half-dark split behind magnified icon
            using var lSplit = new GdiSolidBrush(GdiColor.FromArgb(0xEE, 0xF2, 0xF6));
            using var dSplit = new GdiSolidBrush(GdiColor.FromArgb(0x18, 0x18, 0x1C));
            int pad = 8;
            int totalBoxW = zw + pad * 2;
            g.FillRectangle(lSplit, mx - pad, zy - pad, totalBoxW / 2, zw + pad * 2);
            g.FillRectangle(dSplit, mx - pad + totalBoxW / 2, zy - pad, totalBoxW - totalBoxW / 2, zw + pad * 2);

            System.Drawing.Drawing2D.InterpolationMode prevInterp = g.InterpolationMode;
            PixelOffsetMode prevOff = g.PixelOffsetMode;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(iconBmp, new Rectangle(mx, zy, zw, zw));
            g.InterpolationMode = prevInterp;
            g.PixelOffsetMode = prevOff;

            g.DrawString($"{sz}px (4x)", labelFont, subBrush, mx, zy + zw + pad + 4);
            mx += zw + 56;
        }

        sheet.Save(outPath, ImageFormat.Png);
    }

    private static void DrawIconRowOnBackdrop(Graphics g, GdiFont font, System.Drawing.Brush textBrush, int startX, int centerY, bool dimmed, int maxPx = 256)
    {
        int x = startX;
        foreach (int sz in SillIconGeometry.StandardIcoSizes)
        {
            if (sz > maxPx) break;
            using Bitmap bmp = SillVectorIconFactory.RenderVectorBitmap(sz, dimmed);
            int y = centerY - sz / 2;
            g.DrawImage(bmp, new Rectangle(x, y, sz, sz));
            g.DrawString($"{sz}", font, textBrush, x + Math.Max(0, (sz - 22) / 2), centerY + Math.Max(sz / 2 + 8, 28));
            x += sz + 26;
        }
    }

    private static void ExportDualThemeFlyoutSheet(string outPath)
    {
        byte[] fakeCoverPng;
        using (var cov = new Bitmap(96, 96, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (Graphics cg = Graphics.FromImage(cov))
        {
            cg.SmoothingMode = SmoothingMode.AntiAlias;
            using var lg = new System.Drawing.Drawing2D.LinearGradientBrush(new PointF(0, 0), new PointF(96, 96), GdiColor.FromArgb(0x1E, 0x4E, 0x79), GdiColor.FromArgb(0x52, 0x99, 0xD3));
            cg.FillRectangle(lg, 0, 0, 96, 96);
            using var ring = new GdiPen(GdiColor.FromArgb(180, 255, 255, 255), 3f);
            cg.DrawEllipse(ring, 24, 24, 48, 48);
            using var ms = new MemoryStream();
            cov.Save(ms, ImageFormat.Png);
            fakeCoverPng = ms.ToArray();
        }

        var artwork = new ArtworkPayload("preview-cover", "image/png", fakeCoverPng, 0xFF7DD3FC);
        var lightModel = new TrayFlyoutModel(
            TooltipText: "Sill",
            IsLight: true,
            Theme: ThemeMode.Light,
            IsIslandVisible: true,
            ToggleHotkeyHint: "Alt+Shift+D",
            RefreshHotkeyHint: "Alt+Shift+R",
            HasActiveSession: true,
            HasTrack: true,
            IsPlaying: true,
            TrackTitle: "晴天",
            TrackArtist: "周杰伦",
            Cover: artwork,
            DockMode: IslandDockMode.Floating,
            ShowResetFloatingButton: true,
            GlassOpacityPercent: 35,
            GlassOpacityReadout: "35% 通透（默认）",
            TwoLineTranslationActive: true,
            GlassBlurEnabled: true,
            OffsetMs: 0,
            OffsetReadout: "0.0s",
            IsGlobalOffset: false);

        var darkModel = lightModel with
        {
            IsLight = false,
            Theme = ThemeMode.Dark,
            DockMode = IslandDockMode.Bottom,
            ShowResetFloatingButton = false,
            OffsetMs = 200,
            OffsetReadout = "+0.2s"
        };

        byte[] lightBytes = TrayFlyoutRenderer.RenderOffscreenPngBytes(lightModel, new TrayFlyoutHoverState(Hovered: TrayFlyoutHitTarget.TransportPlayPause), dpi: 192, roundedCardPreview: true);
        byte[] darkBytes = TrayFlyoutRenderer.RenderOffscreenPngBytes(darkModel, new TrayFlyoutHoverState(Hovered: TrayFlyoutHitTarget.FooterQuit), dpi: 192, roundedCardPreview: true);

        using var lightImg = new Bitmap(new MemoryStream(lightBytes));
        using var darkImg = new Bitmap(new MemoryStream(darkBytes));

        int pad = 44;
        int w = lightImg.Width * 2 + pad * 3;
        int h = lightImg.Height + pad * 2 + 36;
        using var canvas = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(canvas);
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        // Left half Light desktop backdrop, right half Dark desktop backdrop
        using (var lBg = new System.Drawing.Drawing2D.LinearGradientBrush(new PointF(0, 0), new PointF(w / 2f, h), GdiColor.FromArgb(0xE2, 0xEB, 0xF6), GdiColor.FromArgb(0xF1, 0xEA, 0xF3)))
        using (var dBg = new System.Drawing.Drawing2D.LinearGradientBrush(new PointF(w / 2f, 0), new PointF(w, h), GdiColor.FromArgb(0x13, 0x16, 0x20), GdiColor.FromArgb(0x19, 0x15, 0x22)))
        {
            g.FillRectangle(lBg, 0, 0, w / 2, h);
            g.FillRectangle(dBg, w / 2, 0, w - w / 2, h);
        }

        using var headerFont = new GdiFont("Microsoft YaHei UI", 18f, GdiFontStyle.Bold, GraphicsUnit.Pixel);
        using var darkInk = new GdiSolidBrush(GdiColor.FromArgb(0x14, 0x16, 0x1C));
        using var lightInk = new GdiSolidBrush(GdiColor.FromArgb(0xF2, 0xF2, 0xF5));

        g.DrawString("Light Tray Flyout (344×340 DIP @ 200% DPI · 灵动药丸 + 重置位置)", headerFont, darkInk, pad, 18);
        g.DrawString("Dark Tray Flyout (344×340 DIP @ 200% DPI · 下吸附 + 退出悬停)", headerFont, lightInk, w / 2 + pad / 2, 18);

        g.DrawImage(lightImg, new System.Drawing.Rectangle(pad, pad + 24, lightImg.Width, lightImg.Height));
        g.DrawImage(darkImg, new System.Drawing.Rectangle(w / 2 + pad / 2, pad + 24, darkImg.Width, darkImg.Height));

        canvas.Save(outPath, ImageFormat.Png);
    }

    private sealed class PreviewStubDeps :
        IMediaModule, IMediaSessionService, IEnvironmentWatcher, ISpectrumAnalyzer,
        ILyricsModule, ILyricsEngine, IUserStateStore, IHabitImporter,
        IOverlayModule, IOverlayController, IWin32HotkeyBackend
    {
        public MediaSnapshot Current => MediaSnapshot.Empty;
        public UserState Stored { get; set; } = UserState.CreateDefault();
        public EnvironmentSnapshot Env { get; private set; } = EnvironmentSnapshot.Default with { AppsUseLightTheme = true, SystemUsesLightTheme = true };
        EnvironmentSnapshot IEnvironmentWatcher.Current => Env;

        private Action<EnvironmentSnapshot>? _envChanged;
        public event Action<MediaSnapshot>? Changed { add { } remove { } }
        event Action<EnvironmentSnapshot>? IEnvironmentWatcher.Changed
        {
            add => _envChanged += value;
            remove => _envChanged -= value;
        }
        event Action<SpectrumFrame>? ISpectrumAnalyzer.Changed { add { } remove { } }
        public event Action<AppCommand>? CommandRequested { add { } remove { } }
        public event Action<OverlayActivity>? ActivityChanged { add { } remove { } }
        public event Action<int>? HotkeyPressed { add { } remove { } }

        public void EmitEnvironment(EnvironmentSnapshot next)
        {
            Env = next;
            _envChanged?.Invoke(next);
        }

        public IMediaSessionService CreateSessionService() => this;
        public IEnvironmentWatcher CreateEnvironmentWatcher() => this;
        public ISpectrumAnalyzer CreateSpectrumAnalyzer() => this;
        public ILyricsEngine CreateLyricsEngine(string dataRoot) => this;
        public IUserStateStore CreateStateStore(string dataRoot) => this;
        public IHabitImporter CreateHabitImporter() => this;
        public IOverlayController CreateOverlayController() => this;

        public System.Threading.Tasks.Task StartAsync(MediaSettings settings, CancellationToken cancel) => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task ConfigureAsync(MediaSettings settings, CancellationToken cancel) => System.Threading.Tasks.Task.CompletedTask;
        public System.Threading.Tasks.Task<bool> ExecuteAsync(string sessionId, MediaCommand command, CancellationToken cancel) => System.Threading.Tasks.Task.FromResult(true);
        public void NotifyExternalTrackDuration(TrackKey key, long inferredDurationMs) { }
        public void Start(string? targetMonitorId) { }
        public void SelectMonitor(string? targetMonitorId) { }
        public void Configure(bool active, int bandCount) { }
        public System.Threading.Tasks.Task<LyricsResolveResult> ResolveAsync(TrackMetadata track, TrackPreference preference, LyricSettings settings, bool forceBypassCache, CancellationToken cancel) =>
            System.Threading.Tasks.Task.FromResult(new LyricsResolveResult(track.Key, null, null));
        public System.Threading.Tasks.Task<IReadOnlyList<LyricCandidate>> SearchAsync(TrackMetadata track, string customQuery, LyricSettings settings, CancellationToken cancel) =>
            System.Threading.Tasks.Task.FromResult<IReadOnlyList<LyricCandidate>>(Array.Empty<LyricCandidate>());
        public System.Threading.Tasks.Task<LyricDocument?> FetchBySourceAsync(SourceRef source, bool preferSimplifiedChinese, CancellationToken cancel) =>
            System.Threading.Tasks.Task.FromResult<LyricDocument?>(null);
        public System.Threading.Tasks.Task<UserState> ReadAsync(CancellationToken cancel) => System.Threading.Tasks.Task.FromResult(Stored);
        public System.Threading.Tasks.Task<bool> TryCommitAsync(long expectedRevision, UserState nextState, CancellationToken cancel)
        {
            if (Stored.Revision != expectedRevision) return System.Threading.Tasks.Task.FromResult(false);
            Stored = nextState with { Revision = expectedRevision + 1 };
            return System.Threading.Tasks.Task.FromResult(true);
        }
        public System.Threading.Tasks.Task<IReadOnlyList<ImportCandidateSource>> DiscoverAsync(string? customFolder, CancellationToken cancel) =>
            System.Threading.Tasks.Task.FromResult<IReadOnlyList<ImportCandidateSource>>(Array.Empty<ImportCandidateSource>());
        public System.Threading.Tasks.Task<ImportPreview> BuildPreviewAsync(ImportCandidateSource source, UserState baseline, CancellationToken cancel) =>
            System.Threading.Tasks.Task.FromResult(new ImportPreview("fp", 0, baseline, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()));
        void IOverlayController.Start() { }
        public void ApplyScene(OverlayScene scene) { }
        public void UpdateSpectrum(SpectrumFrame frame) { }
        public bool TryRegister(int id, HotModifiers modifiers, int virtualKey, out int win32Error) { win32Error = 0; return true; }
        public void Unregister(int id) { }
        public T InvokeOnHotkeyThread<T>(Func<T> action) => action();
        public void Dispose() { }
    }

    private static void ExportDualThemeStudioSheet(string outPath)
    {
        byte[]? lightShot = null;
        byte[]? darkShot = null;

        var sta = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

            var deps = new PreviewStubDeps();
            using var coordinator = new SceneCoordinator(deps, deps, deps, @"C:\Temp\SillPreviewStudio", new NoOpStartupRegistrationService());
            coordinator.StartAsync().GetAwaiter().GetResult();
            using var hk = new GlobalHotkeyManager(deps, reclaimInterval: Timeout.InfiniteTimeSpan);
            hk.ApplyBindings(coordinator.CurrentScene.Settings.Hotkeys);

            var window = new SettingsStudioWindow(coordinator, hk, StudioInitialTab.Appearance);
            var rootElem = (FrameworkElement)window.Content;
            const double wDip = 960.0;
            const double hDip = 760.0;

            lightShot = RenderElementOffscreenPng(rootElem, wDip, hDip);

            deps.EmitEnvironment(deps.Env with { Revision = 2, AppsUseLightTheme = false, SystemUsesLightTheme = false });
            coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with { Theme = ThemeMode.Dark, DockMode = IslandDockMode.Floating }
            }).GetAwaiter().GetResult();

            // Flush Background scene pump so SettingsStudioWindow reconciles live Dark theme + Floating pill state!
            dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            darkShot = RenderElementOffscreenPng(rootElem, wDip, hDip);

            window.DisposeBindings();
            dispatcher.InvokeShutdown();
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join(TimeSpan.FromSeconds(10));

        if (lightShot is null || darkShot is null)
        {
            return;
        }

        using var lBmp = new Bitmap(new MemoryStream(lightShot));
        using var dBmp = new Bitmap(new MemoryStream(darkShot));
        int gap = 24;
        using var combined = new Bitmap(lBmp.Width + dBmp.Width + gap * 3, lBmp.Height + gap * 2, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(combined);
        g.Clear(GdiColor.FromArgb(0x0E, 0x0F, 0x13));
        g.DrawImage(lBmp, new System.Drawing.Rectangle(gap, gap, lBmp.Width, lBmp.Height));
        g.DrawImage(dBmp, new System.Drawing.Rectangle(lBmp.Width + gap * 2, gap, dBmp.Width, dBmp.Height));
        combined.Save(outPath, ImageFormat.Png);
    }

    private static byte[] RenderElementOffscreenPng(FrameworkElement element, double widthDip, double heightDip)
    {
        element.Width = widthDip;
        element.Height = heightDip;
        element.Measure(new System.Windows.Size(widthDip, heightDip));
        element.Arrange(new Rect(0, 0, widthDip, heightDip));
        element.UpdateLayout();

        var rtb = new RenderTargetBitmap((int)widthDip, (int)heightDip, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
