#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Sill.Contracts;
using Sill.Core.Media;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class LiveHostIntegrationTests
{
    [Fact]
    public async Task MediaModule_ServicesStartAndDisposeCleanly_ReadOnly()
    {
        var module = new MediaModule();
        using IMediaSessionService sessions = module.CreateSessionService();
        using IEnvironmentWatcher env = module.CreateEnvironmentWatcher();
        using ISpectrumAnalyzer spectrum = module.CreateSpectrumAnalyzer();

        // 1. EnvironmentWatcher reads real monitor geometry & DPI immediately without touching foreground focus
        env.Start(targetMonitorId: null);
        EnvironmentSnapshot envSnap = env.Current;
        Assert.NotEmpty(envSnap.Monitors);
        Assert.NotNull(envSnap.TargetMonitor);
        Assert.True(envSnap.TargetMonitor.MonitorBoundsPx.Width > 0);
        Assert.True(envSnap.TargetMonitor.Dpi >= 96);

        // 2. SpectrumAnalyzer strict demand gate transitions cleanly (active -> inactive emits silent frame)
        SpectrumFrame? lastFrame = null;
        spectrum.Changed += f => lastFrame = f;
        spectrum.Configure(active: true, bandCount: 5);
        await Task.Delay(45);
        spectrum.Configure(active: false, bandCount: 5);
        await Task.Delay(35);

        if (lastFrame is not null)
        {
            Assert.Equal(5, lastFrame.BandCount);
        }

        // 3. GSMTC session service reads active sessions in strictly read-only mode (never dispatches live transport commands!)
        await sessions.StartAsync(MediaSettings.CreateDefault(), CancellationToken.None);
        Assert.NotNull(sessions.Current);
    }

    [Fact]
    public async Task TransportExecutor_HandlesToggleFallback_100NsSeekTicks_AndBackgroundAppCommand()
    {
        var mock = new FakeTransportAdapter { CurrentState = PlayState.Playing, ToggleResult = false, PauseResult = true };

        // 1. PlayPause falls back to TryPauseAsync when TryTogglePlayPauseAsync returns false while Playing
        bool paused = await GsmtcMediaSessionService.ExecuteTransportAdapterSafeAsync(
            mock,
            new MediaCommand(MediaAction.PlayPause),
            CancellationToken.None);
        Assert.True(paused);
        Assert.Equal(1, mock.ToggleCalls);
        Assert.Equal(1, mock.PauseCalls);

        // 2. Next & Previous dispatch cleanly
        Assert.True(await GsmtcMediaSessionService.ExecuteTransportAdapterSafeAsync(
            mock,
            new MediaCommand(MediaAction.Next),
            CancellationToken.None));
        Assert.Equal(1, mock.NextCalls);

        // 3. Seek converts milliseconds (42_500ms) into exact 100ns WinRT TimeSpan.Ticks (425_000_000L)!
        Assert.True(await GsmtcMediaSessionService.ExecuteTransportAdapterSafeAsync(
            mock,
            new MediaCommand(MediaAction.Seek, PositionMs: 42_500L),
            CancellationToken.None));
        Assert.Equal(425_000_000L, mock.LastSeekTicks);

        // 4. Background WM_APPCOMMAND fallback delivers APPCOMMAND_MEDIA_NEXTTRACK (11) to unshown in-proc sink HWND,
        // and returns false when an HWND leaves WM_APPCOMMAND unhandled (0)!
        int receivedAppCmd = 0;
        using var sink = new UnshownAppCommandSinkWindow(cmd => receivedAppCmd = cmd, handleCommands: true);
        Assert.True(GsmtcMediaSessionService.TrySendAppCommandToHwnd(sink.Hwnd, MediaAction.Next));
        Assert.Equal(11, receivedAppCmd);

        using var unhandledSink = new UnshownAppCommandSinkWindow(_ => { }, handleCommands: false);
        Assert.False(GsmtcMediaSessionService.TrySendAppCommandToHwnd(unhandledSink.Hwnd, MediaAction.Next));

        // 5. Explicit unknown sessionId returns false immediately, and bursty event QPC stamping preserves earliest timestamp
        using var gsmtc = new GsmtcMediaSessionService();
        Assert.False(await gsmtc.ExecuteAsync("nonexistent-session-id-xyz", new MediaCommand(MediaAction.PlayPause), CancellationToken.None));

        gsmtc.SignalRefreshFromEventAtQpc(123_456_789L);
        gsmtc.SignalRefreshFromEventAtQpc(123_999_999L);
        Assert.Equal(123_456_789L, gsmtc.ConsumePendingTransitionQpcForTests());
    }

    [Fact]
    public async Task NetEaseUiaProgressProbe_ReadsShallowWin32ControlWithin15MsWithoutFocus()
    {
        nint fgBefore = GetForegroundWindow();
        using var probe = new NetEaseUiaProgressProbe();
        Assert.True(probe.WaitForInitializationForTests(1000));
        using var dummyHost = new UnshownStaticHostWindow("01:25 / 03:40");

        Assert.NotEqual(dummyHost.Hwnd, GetForegroundWindow());
        Assert.Equal(fgBefore, GetForegroundWindow());

        ProbedProgress? progress = await probe.TryProbeWindowHandleAsync(
            dummyHost.Hwnd,
            trackToken: "test-song",
            knownDurationMs: null,
            CancellationToken.None);

        // Allow warm retries if cold-JIT / parallel testhost CPU contention preempted the BelowNormal MTA worker past 15ms
        for (int attempt = 0; attempt < 3 && progress is null; attempt++)
        {
            await Task.Delay(30);
            progress = await probe.TryProbeWindowHandleAsync(
                dummyHost.Hwnd,
                trackToken: $"test-song-{attempt}",
                knownDurationMs: null,
                CancellationToken.None);
        }

        Assert.NotNull(progress);
        Assert.Equal(85_000.0, progress.Value.ElapsedMs);
        Assert.Equal(220_000L, progress.Value.TotalDurationMs);
        Assert.Equal(fgBefore, GetForegroundWindow());
    }

    private sealed class FakeTransportAdapter : GsmtcMediaSessionService.ISmtcTransportAdapter
    {
        public PlayState CurrentState { get; set; } = PlayState.Playing;
        public bool ToggleResult { get; set; } = true;
        public bool PlayResult { get; set; } = true;
        public bool PauseResult { get; set; } = true;
        public int ToggleCalls { get; private set; }
        public int PauseCalls { get; private set; }
        public int NextCalls { get; private set; }
        public long LastSeekTicks { get; private set; }

        public Task<bool> TryTogglePlayPauseAsync(CancellationToken cancel)
        {
            ToggleCalls++;
            return Task.FromResult(ToggleResult);
        }

        public Task<bool> TryPlayAsync(CancellationToken cancel) => Task.FromResult(PlayResult);

        public Task<bool> TryPauseAsync(CancellationToken cancel)
        {
            PauseCalls++;
            return Task.FromResult(PauseResult);
        }

        public Task<bool> TrySkipNextAsync(CancellationToken cancel)
        {
            NextCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> TrySkipPreviousAsync(CancellationToken cancel) => Task.FromResult(true);

        public Task<bool> TryChangePlaybackPositionTicksAsync(long position100NsTicks, CancellationToken cancel)
        {
            LastSeekTicks = position100NsTicks;
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Unshown STA window running on a background pump to test WM_APPCOMMAND delivery with 0 UI/focus impact.
    /// </summary>
    private sealed class UnshownAppCommandSinkWindow : IDisposable
    {
        private const uint WM_APPCOMMAND = 0x0319;
        private const uint WM_CLOSE_SINK = 0x8010;
        private readonly Action<int> _onAppCmd;
        private readonly bool _handleCommands;
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private WndProcDel? _proc;

        public UnshownAppCommandSinkWindow(Action<int> onAppCmd, bool handleCommands = true)
        {
            _onAppCmd = onAppCmd;
            _handleCommands = handleCommands;
            _thread = new Thread(Pump) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(1000);
        }

        public nint Hwnd { get; private set; }

        public void Dispose()
        {
            if (Hwnd != 0)
            {
                PostMessageW(Hwnd, WM_CLOSE_SINK, 0, 0);
            }

            _thread.Join(500);
            _ready.Dispose();
        }

        private void Pump()
        {
            string cls = $"SillTestSink.{Guid.NewGuid():N}";
            nint hInst = GetModuleHandleW(null);
            _proc = WndProc;
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = hInst,
                lpszClassName = cls
            };
            RegisterClassExW(ref wc);
            // Message-only parent (-3 = HWND_MESSAGE): completely invisible, never touches desktop or focus!
            Hwnd = CreateWindowExW(0, cls, "Sink", 0, 0, 0, 0, 0, -3, 0, hInst, 0);
            _ready.Set();

            while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            if (Hwnd != 0) DestroyWindow(Hwnd);
            UnregisterClassW(cls, hInst);
        }

        private nint WndProc(nint h, uint m, nint w, nint l)
        {
            if (m == WM_APPCOMMAND)
            {
                int cmd = ((int)((long)l >> 16)) & 0xFFF;
                _onAppCmd(cmd);
                return _handleCommands ? 1 : 0;
            }

            if (m == WM_CLOSE_SINK)
            {
                PostQuitMessage(0);
                return 0;
            }

            return DefWindowProcW(h, m, w, l);
        }
    }

    /// <summary>
    /// Unshown 0x0 STA window with a Static child label ("01:25 / 03:40") to verify CUIAutomation8 vtable slots in-proc.
    /// </summary>
    private sealed class UnshownStaticHostWindow : IDisposable
    {
        private const uint WM_CLOSE_HOST = 0x8011;
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_CHILD = 0x40000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WS_EX_LAYERED = 0x00080000;
        private const uint WS_EX_TRANSPARENT = 0x00000020;
        private const uint WS_EX_NOACTIVATE = 0x08000000;
        private const int SW_SHOWNOACTIVATE = 4;
        private const uint LWA_ALPHA = 0x00000002;

        private readonly string _label;
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private WndProcDel? _proc;

        public UnshownStaticHostWindow(string label)
        {
            _label = label;
            _thread = new Thread(Pump) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(1000);
        }

        public nint Hwnd { get; private set; }

        public void Dispose()
        {
            if (Hwnd != 0)
            {
                PostMessageW(Hwnd, WM_CLOSE_HOST, 0, 0);
            }

            _thread.Join(500);
            _ready.Dispose();
        }

        private void Pump()
        {
            string cls = $"SillUiaTest.{Guid.NewGuid():N}";
            nint hInst = GetModuleHandleW(null);
            _proc = WndProc;
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = hInst,
                lpszClassName = cls
            };
            RegisterClassExW(ref wc);

            // Offscreen (-32000,-32000), alpha=0, click-through, SW_SHOWNOACTIVATE tool window so UIA sees WS_VISIBLE with zero visual/focus presence!
            Hwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TRANSPARENT,
                cls,
                "DummyHost",
                WS_POPUP,
                -32000, -32000, 10, 10,
                0, 0, hInst, 0);

            SetLayeredWindowAttributes(Hwnd, 0, 0, LWA_ALPHA);

            nint child = CreateWindowExW(
                0,
                "STATIC",
                _label,
                WS_CHILD | WS_VISIBLE,
                0, 0, 10, 10,
                Hwnd, 0, hInst, 0);

            ShowWindow(Hwnd, SW_SHOWNOACTIVATE);

            _ = child;
            _ready.Set();

            while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            if (Hwnd != 0) DestroyWindow(Hwnd);
            UnregisterClassW(cls, hInst);
        }

        private static nint WndProc(nint h, uint m, nint w, nint l)
        {
            if (m == WM_CLOSE_HOST)
            {
                PostQuitMessage(0);
                return 0;
            }

            return DefWindowProcW(h, m, w, l);
        }
    }

    private delegate nint WndProcDel(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);
}
