#nullable enable
using System;
using System.IO;
using Sill.App.Branding;
using Sill.App.Hotkeys;
using Sill.App.Platform;
using Sill.App.Tray;
using Sill.App.UI;
using Sill.Contracts;
using Xunit;

namespace Sill.App.Tests;

public sealed class TrayAndBrandingTests
{
    [Fact]
    public void TrayMenuSnapshotBuilder_ReflectsTriModeDockScaleOpacityShapesVanishAnd1409Fallback()
    {
        var track = new TrackMetadata(new TrackKey("k1"), "From The Start", new[] { "Laufey" }, "", null);
        var media = new MediaSnapshot(
            1,
            "cloudmusic.exe",
            "cloudmusic.exe",
            track,
            null,
            new ClockAnchor(1, 100, 0, 1.0, 0, 0, PlayState.Playing, ClockQuality.StopwatchAnchored),
            TransportCapabilities.Play | TransportCapabilities.Pause | TransportCapabilities.Next | TransportCapabilities.Previous,
            Array.Empty<SessionSummary>());

        AppSettings settings = AppSettings.CreateDefault() with
        {
            Appearance = AppSettings.CreateDefault().Appearance with
            {
                DockMode = IslandDockMode.Bottom,
                Shape = GlassShape.MicroGapPill,
                Vanish = VanishStyle.OpticalDissolve,
                ScalePercent = 100,
                GlassTintArgb = 0x8A16161A,
                GlassBlurEnabled = true
            }
        };

        var scene = new OverlayScene(
            Revision: 3,
            Media: media,
            Environment: EnvironmentSnapshot.Default,
            Lyrics: null,
            Settings: settings,
            TrackOffsetMs: 300,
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

        TrayMenuSnapshot snap = TrayMenuSnapshotBuilder.Build(scene, hotkeys);

        Assert.Contains("From The Start — Laufey", snap.CurrentSongHeader);
        Assert.Equal("停靠模式 (下吸附)", snap.DockMenuLabel);
        Assert.Equal("● 下吸附（默认）", snap.DockBottomLabel);
        Assert.Equal("○ 上吸附", snap.DockTopLabel);
        Assert.Equal("○ 自由灵动药丸（可拖拽）", snap.DockFloatingLabel);
        Assert.False(snap.FloatingControlsEnabled);
        Assert.True(snap.ShapeVanishSelectable);

        Assert.Equal("○ 齐边无耳玻璃坞 (A · 默认)", snap.FlushTabShapeLabel);
        Assert.Equal("● 磁吸微缝胶囊 (B)", snap.MicroGapPillShapeLabel);
        Assert.Equal("○ 缩回边框", snap.SlideIntoBezelVanishLabel);
        Assert.Equal("● 雾化渐隐", snap.OpticalDissolveVanishLabel);

        Assert.Equal("缩放比例 (100%)", snap.ScaleMenuLabel);
        Assert.Null(snap.CustomScaleLabel);
        Assert.Equal(6, snap.ScalePresets.Count);
        Assert.Equal("○ 90% 紧凑", snap.ScalePresets[0].Label);
        Assert.Equal("● 100% 标准（默认）", snap.ScalePresets[1].Label);
        Assert.Equal("○ 150% 大号", snap.ScalePresets[5].Label);

        Assert.Equal(54, snap.GlassOpacityPercent);
        Assert.Equal("背景不透明度 (54%)", snap.GlassOpacityMenuLabel);
        Assert.Equal("● 54% 默认", snap.GlassOpacityPresets[2].Label);
        Assert.True(snap.GlassBlurEnabled);

        Assert.Equal("显示灵动词岛 (Alt+Shift+L · 原 Alt+Shift+D 被占用)", snap.ToggleVisibleLabel);
        Assert.Equal("重新匹配歌词 (Alt+Shift+R)", snap.RefreshLyricsLabel);
        Assert.Equal("歌词时间微调 (当前: +0.3s)", snap.OffsetMenuLabel);

        // Verify Floating mode + custom 118% scale snapshot behavior
        OverlayScene floatingScene = scene with
        {
            Settings = settings with
            {
                Appearance = settings.Appearance with
                {
                    DockMode = IslandDockMode.Floating,
                    FloatingNormalizedX = 0.25,
                    FloatingNormalizedY = 0.75,
                    FloatingLocked = true,
                    ScalePercent = 118
                }
            }
        };
        TrayMenuSnapshot floatSnap = TrayMenuSnapshotBuilder.Build(floatingScene, hotkeys);
        Assert.Equal("停靠模式 (自由药丸)", floatSnap.DockMenuLabel);
        Assert.Equal("● 自由灵动药丸（可拖拽）", floatSnap.DockFloatingLabel);
        Assert.True(floatSnap.FloatingControlsEnabled);
        Assert.True(floatSnap.FloatingLocked);
        Assert.True(floatSnap.CanResetFloating);
        Assert.False(floatSnap.ShapeVanishSelectable);
        Assert.Equal("● 自定义 (118%)…", floatSnap.CustomScaleLabel);
    }

    [Fact]
    public void VectorIconWinShunTokensAndManifest_SatisfyOpticalAndSafetyInvariants()
    {
        foreach (int px in new[] { 16, 24, 32, 48 })
        {
            using SafeIconHandle active = SillVectorIconFactory.CreateTrayIcon(px, dimmed: false);
            using SafeIconHandle dimmed = SillVectorIconFactory.CreateTrayIcon(px, dimmed: true);
            Assert.False(active.IsInvalid);
            Assert.False(dimmed.IsInvalid);
        }

        // WinShun v0.2.0 dark neutral studio palette (#16161A window, #1E1E24 204px rail, #23232A 10px cards, 0.08 hairline)
        Assert.Equal(0x16, WinShunStudioTokens.WindowBackgroundColor.R);
        Assert.Equal(0x16, WinShunStudioTokens.WindowBackgroundColor.G);
        Assert.Equal(0x1A, WinShunStudioTokens.WindowBackgroundColor.B);
        Assert.Equal(0x1E, WinShunStudioTokens.RailSurfaceColor.R);
        Assert.Equal(204.0, WinShunStudioTokens.RailWidthDip);
        Assert.Equal(0x23, WinShunStudioTokens.CardSurfaceColor.R);
        Assert.Equal(10.0, WinShunStudioTokens.CardCornerRadiusDip);
        Assert.Equal(0x14, WinShunStudioTokens.CardBorderColor.A);

        Assert.True(WildcardPatternMatcher.IsMatch("QuarkCloudDrive.exe", "*QuarkCloudDrive*"));
        Assert.True(WildcardPatternMatcher.IsMatch("cloudmusic.exe", "cloudmusic*"));
        Assert.False(WildcardPatternMatcher.IsMatch("cloudmusic.exe", "*Telegram*"));

        // Verify PerMonitorV2 manifest and non-destructive OutputDir build script invariants
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        if (!File.Exists(Path.Combine(repoRoot, "Sill.sln")))
        {
            repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
        }

        string manifestXml = File.ReadAllText(Path.Combine(repoRoot, "src", "Sill.App", "app.manifest"));
        Assert.Contains("PerMonitorV2", manifestXml);
        Assert.Contains("true/pm", manifestXml);
        Assert.Contains("0.2.0.0", manifestXml);

        string buildPs1 = File.ReadAllText(Path.Combine(repoRoot, "scripts", "build.ps1"));
        Assert.DoesNotContain("Remove-Item -Recurse -Force $OutputDir", buildPs1);
    }
}
