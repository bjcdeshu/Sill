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
    public void TrayMenuSnapshotBuilder_ReflectsShapesVanishOffsetsAnd1409FallbackLabels()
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
                Shape = GlassShape.MicroGapPill,
                Vanish = VanishStyle.OpticalDissolve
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
        Assert.Equal("○ 齐底无耳玻璃坞 (A · 默认)", snap.FlushTabShapeLabel);
        Assert.Equal("● 磁吸微缝胶囊 (B)", snap.MicroGapPillShapeLabel);
        Assert.Equal("○ 缩回底边隐身", snap.SlideIntoBezelVanishLabel);
        Assert.Equal("● 原位雾化渐隐", snap.OpticalDissolveVanishLabel);
        Assert.Equal("显示灵动词岛 (Alt+Shift+L · 原 Alt+Shift+D 被占用)", snap.ToggleVisibleLabel);
        Assert.Equal("重新匹配歌词 (Alt+Shift+R)", snap.RefreshLyricsLabel);
        Assert.Equal("歌词时间微调 (当前: +0.3s)", snap.OffsetMenuLabel);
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

        Assert.Equal(0x20, WinShunStudioTokens.WindowBackgroundColor.R);
        Assert.Equal(0x2C, WinShunStudioTokens.CardSurfaceColor.R);
        Assert.Equal(10.0, WinShunStudioTokens.CardCornerRadiusDip);
        Assert.Equal(0x1F, WinShunStudioTokens.CardBorderColor.A);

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

        string buildPs1 = File.ReadAllText(Path.Combine(repoRoot, "scripts", "build.ps1"));
        Assert.DoesNotContain("Remove-Item -Recurse -Force $OutputDir", buildPs1);
    }
}
