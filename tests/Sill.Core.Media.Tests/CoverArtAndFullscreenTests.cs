#nullable enable
using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Sill.Contracts;
using Sill.Core.Media;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class CoverArtAndFullscreenTests
{
    private static readonly MonitorDescriptor Primary2560x1440 = new(
        Id: @"\\.\DISPLAY1",
        Label: "GIGABYTE GO27Q24G",
        MonitorBoundsPx: new RectPx(0, 0, 2560, 1440),
        WorkBoundsPx: new RectPx(0, 0, 2560, 1440),
        Dpi: 120,
        IsPrimary: true);

    [Fact]
    public async Task CoverArtExtractor_ExtractsWarmPastelAndDecodesRealWicPng()
    {
        const int W = 16;
        const int H = 16;
        byte[] rgba = new byte[W * H * 4];

        // Fill outer border with letterbox black and center with warm coral-amber (R=230, G=110, B=75)
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int idx = (y * W + x) * 4;
                bool border = x < 2 || x >= W - 2 || y < 2 || y >= H - 2;
                rgba[idx] = border ? (byte)5 : (byte)230;
                rgba[idx + 1] = border ? (byte)5 : (byte)110;
                rgba[idx + 2] = border ? (byte)5 : (byte)75;
                rgba[idx + 3] = 255;
            }
        }

        uint directAccent = CoverArtExtractor.ExtractSuggestedAccentFromRgba(rgba, W, H);
        byte a = (byte)(directAccent >> 24);
        byte r = (byte)(directAccent >> 16);
        byte g = (byte)(directAccent >> 8);
        byte b = (byte)directAccent;

        Assert.Equal(0xFF, a);
        Assert.True(r > g && g > b, $"Expected warm pastel R>G>B, got ({r},{g},{b})");
        Assert.True(r <= 242 && g <= 242 && b <= 242, "Must obey RWBG WOLED <= 242 peak luminance cap");

        // Encode as real PNG via WIC BitmapEncoder and read back via TryReadArtworkAsync!
        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight, W, H, 96, 96, rgba);
        await encoder.FlushAsync();
        stream.Seek(0);

        IRandomAccessStreamReference streamRef = RandomAccessStreamReference.CreateFromStream(stream);
        ArtworkPayload? payload = await CoverArtExtractor.TryReadArtworkAsync(streamRef, default);

        Assert.NotNull(payload);
        Assert.Equal("image/png", payload.MimeType);
        Assert.NotEmpty(payload.IdentityHash);
        Assert.NotEmpty(payload.EncodedBytes);
        Assert.NotNull(payload.SuggestedAccentArgb);
    }

    [Theory]
    [InlineData("Progman", "explorer.exe", 0, 0, 2560, 1440)]
    [InlineData("WorkerW", "explorer.exe", 0, 0, 2560, 1440)]
    [InlineData("Shell_TrayWnd", "explorer.exe", 0, 0, 2560, 48)]
    [InlineData("Shell_SecondaryTrayWnd", "explorer.exe", 0, 0, 2560, 48)]
    [InlineData("XamlExplorerHostIslandWindow", "explorer.exe", 0, 0, 2560, 1440)]
    [InlineData("StartAllBackTopBar", "explorer.exe", 0, 0, 2560, 44)]
    [InlineData("#32768", "cloudmusic.exe", 100, 100, 320, 480)]
    [InlineData("Windows.UI.Core.CoreWindow", "StartMenuExperienceHost.exe", 0, 0, 2560, 1440)]
    public void FullscreenClassifier_NeverTriggersOnShellOrStartAllBackTopTaskbar(
        string className,
        string processName,
        int l, int t, int r, int b)
    {
        var obs = new ForegroundWindowObservation(
            Hwnd: 0x10020,
            ProcessId: 4444,
            ClassName: className,
            ProcessName: processName,
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            HasNonRudeProperty: false,
            WindowStyle: 0x80000000u, // WS_POPUP
            WindowExStyle: 0,
            WindowBoundsPx: new RectPx(l, t, r, b),
            ClientBoundsPx: new RectPx(l, t, r, b),
            MonitorId: @"\\.\DISPLAY1");

        // Even if ShellNotificationState transiently reports RunningD3dFullScreen, excluded shell HWNDs return false!
        Assert.False(FullscreenClassifier.IsTargetMonitorFullscreen(
            in obs,
            Primary2560x1440,
            currentProcessId: 9999,
            ShellNotificationState.RunningD3dFullScreen));
    }

    [Fact]
    public void FullscreenClassifier_DistinguishesMaximizedIdeFromValorantAndF11Fullscreen()
    {
        // 1. Maximized Antigravity / VS Code / Chrome on StartAllBack auto-hide top taskbar monitor (rcWork == 2560x1440):
        // Has WS_MAXIMIZE | WS_CAPTION, padded border WindowBounds (-8,-8,2568,1448), ClientBounds (0,1,2560,1440) -> NOT fullscreen!
        var maximizedIde = new ForegroundWindowObservation(
            Hwnd: 0x20040,
            ProcessId: 5555,
            ClassName: "Chrome_WidgetWin_1",
            ProcessName: "Antigravity.exe",
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            HasNonRudeProperty: false,
            WindowStyle: FullscreenClassifier.WsMaximize | FullscreenClassifier.WsCaption | FullscreenClassifier.WsThickFrame,
            WindowExStyle: 0,
            WindowBoundsPx: new RectPx(-8, -8, 2568, 1448),
            ClientBoundsPx: new RectPx(0, 1, 2560, 1440),
            MonitorId: @"\\.\DISPLAY1");

        Assert.False(FullscreenClassifier.IsTargetMonitorFullscreen(
            in maximizedIde,
            Primary2560x1440,
            currentProcessId: 9999,
            ShellNotificationState.AcceptsNotifications));

        // 1b. Maximized frameless custom-chrome desktop app (e.g., cloudmusic.exe OrpheusBrowserHost with WS_POPUP | WS_MAXIMIZE, NO WS_CAPTION!) -> NOT fullscreen!
        var maximizedFramelessMusicApp = maximizedIde with
        {
            ClassName = "OrpheusBrowserHost",
            ProcessName = "cloudmusic.exe",
            WindowStyle = 0x80000000u | FullscreenClassifier.WsMaximize,
            WindowBoundsPx = new RectPx(0, 0, 2560, 1440),
            ClientBoundsPx = new RectPx(0, 0, 2560, 1440)
        };

        Assert.False(FullscreenClassifier.IsTargetMonitorFullscreen(
            in maximizedFramelessMusicApp,
            Primary2560x1440,
            currentProcessId: 9999,
            ShellNotificationState.AcceptsNotifications));

        // 2. Valorant borderless fullscreen (WS_POPUP, 0,0,2560,1440) -> IS fullscreen!
        var valorantBorderless = new ForegroundWindowObservation(
            Hwnd: 0x30060,
            ProcessId: 6666,
            ClassName: "UnrealWindow",
            ProcessName: "VALORANT-Win64-Shipping.exe",
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            HasNonRudeProperty: false,
            WindowStyle: 0x80000000u, // WS_POPUP (no WS_CAPTION)
            WindowExStyle: 0,
            WindowBoundsPx: new RectPx(0, 0, 2560, 1440),
            ClientBoundsPx: new RectPx(0, 0, 2560, 1440),
            MonitorId: @"\\.\DISPLAY1");

        Assert.True(FullscreenClassifier.IsTargetMonitorFullscreen(
            in valorantBorderless,
            Primary2560x1440,
            currentProcessId: 9999,
            ShellNotificationState.Busy));

        // 3. Fullscreen game on secondary DISPLAY2 does NOT hide island on DISPLAY1!
        var secondMonitorGame = valorantBorderless with
        {
            MonitorId = @"\\.\DISPLAY2",
            WindowBoundsPx = new RectPx(2560, 0, 5120, 1440),
            ClientBoundsPx = new RectPx(2560, 0, 5120, 1440)
        };

        Assert.False(FullscreenClassifier.IsTargetMonitorFullscreen(
            in secondMonitorGame,
            Primary2560x1440,
            currentProcessId: 9999,
            ShellNotificationState.RunningD3dFullScreen));
    }
}
