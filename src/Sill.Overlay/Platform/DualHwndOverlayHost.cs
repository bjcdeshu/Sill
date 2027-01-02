#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Sill.Contracts;
using Sill.Overlay.Geometry;
using Sill.Overlay.Interaction;
using Sill.Overlay.Karaoke;
using Sill.Overlay.Rendering;

namespace Sill.Overlay.Platform;

/// <summary>
/// Owns the dedicated STA message/composition thread + DispatcherQueueController,
/// permanently click-through HWND_Visual (0.0ms WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP),
/// zero-focus-steal MA_NOACTIVATE HWND_Input (shown ONLY over settled expanded transport bar OR unlocked draggable floating pill),
/// and QPC-driven adaptive waitable timer loop with automatic D3D/D2D fault recovery.
/// </summary>
internal sealed unsafe class DualHwndOverlayHost : IDisposable
{
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_MOUSEHWHEEL = 0x020E;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint WM_APP_WAKE = 0x8001;
    private const uint WM_APP_SHUTDOWN = 0x8002;

    private const int MA_NOACTIVATE = 3;
    private const int HTTRANSPARENT = -1;
    private const int HTCLIENT = 1;
    private const int GWLP_USERDATA = -21;

    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const int DWMWA_USE_HOSTBACKDROPBRUSH = 17;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_DONOTROUND = 1;
    private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

    private const uint QS_ALLINPUT = 0x04FF;
    private const uint MWMO_INPUTAVAILABLE = 0x0004;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint PM_REMOVE = 0x0001;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;
    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const uint TME_LEAVE = 0x00000002;

    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    private const int VK_MBUTTON = 0x04;
    private const int VK_XBUTTON1 = 0x05;
    private const int VK_XBUTTON2 = 0x06;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const int SM_SWAPBUTTON = 23;

    private const int IDC_ARROW = 32512;
    private const int IDC_SIZEALL = 32646;
    private const int IDC_HAND = 32649;

    private static readonly object s_classRegLock = new();
    private static bool s_classesRegistered;
    private const string VisualClassName = "SillOverlayVisualHostWnd";
    private const string InputClassName = "SillOverlayInputProxyWnd";

    private readonly Action<AppCommand> _onCommand;
    private readonly Action<OverlayActivity> _onActivity;
    private readonly bool _offscreenHeadlessMode;
    private readonly ManualResetEventSlim _startedGate = new(false);
    private readonly ConcurrentQueue<Action> _staWorkItems = new();

    private Thread? _staThread;
    private GCHandle _selfHandle;
    private volatile IntPtr _hwndVisual;
    private volatile IntPtr _hwndInput;
    private IntPtr _dqController;
    private IntPtr _waitableTimer;
    private IntPtr _hCursorArrow;
    private IntPtr _hCursorHand;
    private IntPtr _hCursorSizeAll;

    private OverlayScene? _pendingScene;
    private SpectrumFrame? _pendingSpectrum;
    private int _wakePosted;
    private volatile bool _disposed;
    private Exception? _startupError;
    private volatile string? _lastRuntimeFault;
    private int _consecutiveRenderFaults;

    // STA-thread state
    private OverlayScene? _activeScene;
    private SpectrumFrame _latestSpectrum = SpectrumFrame.Silent();
    private readonly HoverEvadeStateMachine _hoverMachine = new();
    private readonly OverlayVisualRenderer _renderer = new();

    private RectPx _currentCanvasBounds = new(0, 0, 0, 0);
    private RectPx _lastPresentedIslandScreenBounds = new(0, 0, 0, 0);
    private RectPx _lastLogicalIslandScreenBounds = new(0, 0, 0, 0);
    private RectPx _lastRenderedLogicalIslandScreenBounds = new(0, 0, 0, 0);
    private long _lastRenderedSceneRevision;
    private bool _visualWindowShown;
    private bool _inputWindowShown;
    private volatile bool _logicalInputCaptureActive;
    private RectPx _currentInputBounds = new(0, 0, 0, 0);
    private float _currentInputTopRadiusPx;
    private float _currentInputBottomRadiusPx;
    private InputMaskSignature _stampedInputSignature;
    private bool _trackingInputMouseLeave;
    private bool _buttonCaptureActive;
    private TransportButtonKind _hoveredButton;
    private TransportButtonKind _pressedButton;
    private int _lastInputMouseScreenX;
    private int _lastInputMouseScreenY;
    private bool _hasLastInputMouseScreen;
    private CursorObservation? _headlessCursorOverride;

    // Unified Ctrl-summoned Floating Pill 240Hz drag state (MA_NOACTIVATE — never steals foreground focus!)
    private bool _dragCandidateDown;
    private bool _isDraggingFloatingPill;
    private int _dragStartScreenX;
    private int _dragStartScreenY;
    private double _dragGrabRatioX;
    private double _dragGrabRatioY;
    private double _dragInitialScaleFactor = 1.0;
    private int _dragPillWidthPx;
    private int _dragPillHeightPx;
    private int _dragPassiveRowHeightPx;
    private double _dragLatchedDesiredLyricWidthPx = 220.0;
    private bool _dragLatchedHasSecondLine;
    private bool _dragLatchedCompactMode;
    private double _lastPassiveDesiredLyricWidthPx = 220.0;
    private bool _lastPassiveHasSecondLine;
    private bool _lastPassiveCompactMode;
    private VerticalGrowthAnchor _dragInitialVerticalAnchor;
    private FloatingAnchorOverride? _floatingAnchorOverride;

    // Throttled QPC cursor polling, 240Hz deadline & latched expanded width state
    private long _nextCursorPollQpc;
    private long _next240HzFrameQpc;
    private bool _forceImmediateCursorPoll = true;
    private CursorObservation _lastCursorObs;
    private HoverMachineDecision _lastDecision;
    private bool _hasLastDecision;

    private bool _wasMiniPlayerExpanded;
    private double _latchedExpandedDesiredWidthPx;
    private double _latchedExpandedScaleFactor = 1.0;
    private IslandLayoutMetrics? _cachedPassiveLayout;
    private PassiveLayoutCacheKey _cachedPassiveKey;
    private IslandLayoutMetrics? _cachedExpandedLayout;
    private PassiveLayoutCacheKey _cachedExpandedKey;

    private string? _lastTrackKey;
    private LyricDocument? _lastLyricDocRef;
    private double _lastMonitorScale;
    private int _lastMaxIslandWidthDip;
    private int _trackSequenceCounter;
    private int _currentTrackDriftPx;
    private OverlayActivity _lastReportedActivity = new(false, false, false, false);

    private readonly record struct InputMaskSignature(
        int Width,
        int Height,
        int TopRadiusDeciPx,
        int BottomRadiusDeciPx);

    private readonly record struct FloatingAnchorOverride(
        string MonitorId,
        double NormalizedX,
        double NormalizedY,
        string? BaseMonitorId,
        double? BaseNormalizedX,
        double? BaseNormalizedY,
        double? ReleasedAtMs);

    private readonly record struct PassiveLayoutCacheKey(
        RectPx MonitorBounds,
        uint Dpi,
        AppearanceSettings Appearance,
        int DesiredWidthHalfPx,
        bool IsExpanded,
        bool HasSecondLine,
        bool CompactMode,
        int DriftOffsetPx,
        bool HeadlessRelocated);

    public DualHwndOverlayHost(
        Action<AppCommand> onCommand,
        Action<OverlayActivity> onActivity,
        bool offscreenHeadlessMode = false)
    {
        _onCommand = onCommand;
        _onActivity = onActivity;
        _offscreenHeadlessMode = offscreenHeadlessMode;
    }

    public IntPtr VisualHwnd => _hwndVisual;
    public IntPtr InputHwnd => _hwndInput;
    public bool IsInputCaptureActive => _logicalInputCaptureActive;
    public string? LastBackdropDiagnostic => _lastRuntimeFault ?? _renderer.LastBackdropDiagnostic;
    public string? LastRenderedCoverHash => _renderer.LastRenderedCoverHash;
    public uint ActiveSpectrumColorArgb => _renderer.ActiveSpectrumColorArgb;
    public RectPx CurrentIslandScreenBounds => _lastRenderedLogicalIslandScreenBounds.Width > 0
        ? _lastRenderedLogicalIslandScreenBounds
        : _lastLogicalIslandScreenBounds;
    public long LastRenderedSceneRevision => Volatile.Read(ref _lastRenderedSceneRevision);
    public int CurrentLineSurfacePaddingPx => _renderer.CurrentLineSurfacePaddingPx;

    public void Start()
    {
        if (_staThread is not null) return;

        _selfHandle = GCHandle.Alloc(this);
        _staThread = new Thread(StaThreadMain)
        {
            Name = "Sill.Overlay.VisualSTA",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();

        if (!_startedGate.Wait(TimeSpan.FromSeconds(10)))
        {
            Dispose();
            throw new TimeoutException("Timed out waiting for Dual-HWND Overlay STA host to initialize.");
        }

        if (_startupError is not null)
        {
            Exception err = _startupError;
            Dispose();
            throw new InvalidOperationException("Failed to initialize Dual-HWND Overlay STA host.", err);
        }
    }

    public void PostScene(OverlayScene scene)
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _pendingScene, scene);
        SignalStaWake();
    }

    public void PostSpectrum(SpectrumFrame frame)
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _pendingSpectrum, frame);
        SignalStaWake();
    }

    internal void InvokeOnStaSynchronously(Action action)
    {
        if (_disposed) return;
        if (Thread.CurrentThread == _staThread)
        {
            action();
            return;
        }

        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);
        _staWorkItems.Enqueue(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                done.Set();
            }
        });
        SignalStaWake();
        done.Wait(TimeSpan.FromSeconds(5));
        if (captured is not null)
        {
            throw new InvalidOperationException("STA action faulted.", captured);
        }
    }

    internal void SimulateFloatingDragOnSta(int startScreenX, int startScreenY, int endScreenX, int endScreenY)
    {
        InvokeOnStaSynchronously(() =>
        {
            _ = StepAndPresentFrame();
            if (!BeginFloatingDragCore(startScreenX, startScreenY, captureHwnd: false))
            {
                return;
            }

            int midX = (startScreenX + endScreenX) / 2;
            int midY = (startScreenY + endScreenY) / 2;
            UpdateFloatingDragCore(midX, midY);
            _ = StepAndPresentFrame();

            UpdateFloatingDragCore(endScreenX, endScreenY);
            _ = StepAndPresentFrame();

            EndFloatingDragCore(releaseHwndCapture: false);
            _ = StepAndPresentFrame();
        });
    }

    internal void BeginFloatingDragStepOnSta(int startScreenX, int startScreenY)
    {
        InvokeOnStaSynchronously(() =>
        {
            _ = StepAndPresentFrame();
            _ = BeginFloatingDragCore(startScreenX, startScreenY, captureHwnd: false);
            _ = StepAndPresentFrame();
        });
    }

    internal void MoveFloatingDragStepOnSta(int screenX, int screenY)
    {
        InvokeOnStaSynchronously(() =>
        {
            UpdateFloatingDragCore(screenX, screenY);
            _ = StepAndPresentFrame();
        });
    }

    internal void EndFloatingDragStepOnSta()
    {
        InvokeOnStaSynchronously(() =>
        {
            EndFloatingDragCore(releaseHwndCapture: false);
            _ = StepAndPresentFrame();
        });
    }

    internal TransportButtonKind PressedButtonForTesting => _pressedButton;
    internal TransportButtonKind HoveredButtonForTesting => _hoveredButton;
    internal OverlayInteractionState HoverStateForTesting => _hoverMachine.State;
    internal RectPx CurrentInputBoundsForTesting => _currentInputBounds;
    internal RectPx PresentedIslandScreenBoundsForTesting => _lastPresentedIslandScreenBounds;
    internal IslandLayoutMetrics? CurrentExpandedLayoutForTesting => _cachedExpandedLayout;

    internal IntPtr GetThreadCaptureHwndOnSta()
    {
        IntPtr captured = IntPtr.Zero;
        InvokeOnStaSynchronously(() => captured = GetCapture());
        return captured;
    }

    internal void StepHeadlessCursorOnSta(CursorObservation? cursorOverride, bool snapSettled = false)
    {
        InvokeOnStaSynchronously(() =>
        {
            _headlessCursorOverride = cursorOverride;
            _forceImmediateCursorPoll = true;
            _ = StepAndPresentFrame();
            if (snapSettled)
            {
                for (int i = 0; i < 24 && _renderer.IsMotionSettling; i++)
                {
                    Thread.Sleep(5);
                    if (_headlessCursorOverride is { } cur)
                    {
                        _headlessCursorOverride = cur with { NowMs = cur.NowMs + 16.0 };
                    }
                    _forceImmediateCursorPoll = true;
                    _ = StepAndPresentFrame();
                }
            }
        });
    }

    private void SignalStaWake()
    {
        IntPtr hwnd = _hwndVisual;
        if (hwnd != IntPtr.Zero && Interlocked.CompareExchange(ref _wakePosted, 1, 0) == 0)
        {
            PostMessageW(hwnd, WM_APP_WAKE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private static double GetNowMsQpc(long qpcTimestamp) =>
        qpcTimestamp * 1000.0 / Stopwatch.Frequency;

    private void StaThreadMain()
    {
        try
        {
            EnsureWindowClassesRegistered();

            _hCursorArrow = LoadCursorW(IntPtr.Zero, (IntPtr)IDC_ARROW);
            _hCursorHand = LoadCursorW(IntPtr.Zero, (IntPtr)IDC_HAND);
            _hCursorSizeAll = LoadCursorW(IntPtr.Zero, (IntPtr)IDC_SIZEALL);

            var dqOpts = new DispatcherQueueOptions
            {
                dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                threadType = 2,    // DQTYPE_THREAD_CURRENT
                apartmentType = 2  // DQTAT_COM_STA
            };
            Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(dqOpts, out _dqController));

            _waitableTimer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (_waitableTimer == IntPtr.Zero)
            {
                _waitableTimer = CreateWaitableTimerW(IntPtr.Zero, false, null);
            }

            MonitorDescriptor initialMon = EnvironmentSnapshot.Default.TargetMonitor!;
            _currentCanvasBounds = _offscreenHeadlessMode
                ? new RectPx(-32000, -32000, -32000 + 1040, -32000 + 260)
                : IslandGeometryMath.ComputeFixedCanvasBounds(initialMon, 720);

            IntPtr hInstance = GetModuleHandleW(null);
            IntPtr selfPtr = GCHandle.ToIntPtr(_selfHandle);

            // 1. Create HWND_Visual (permanently click-through at 0.0ms)
            uint visualExStyle =
                WS_EX_TOOLWINDOW |
                WS_EX_NOACTIVATE |
                WS_EX_TOPMOST |
                WS_EX_TRANSPARENT |
                WS_EX_LAYERED |
                WS_EX_NOREDIRECTIONBITMAP;

            _hwndVisual = CreateWindowExW(
                visualExStyle,
                VisualClassName,
                "Sill Liquid Glass Overlay",
                WS_POPUP,
                _currentCanvasBounds.Left,
                _currentCanvasBounds.Top,
                _currentCanvasBounds.Width,
                _currentCanvasBounds.Height,
                IntPtr.Zero,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (_hwndVisual == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CreateWindowExW(HWND_Visual) failed: {Marshal.GetLastWin32Error()}");
            }

            SetWindowLongPtrW(_hwndVisual, GWLP_USERDATA, selfPtr);
            ApplyNonRudeDwmAttributes(_hwndVisual, enableHostBackdrop: true);

            // 2. Create owned zero-activate HWND_Input (hidden unless MiniPlayerExpanded is summoned via Ctrl)
            uint inputExStyle =
                WS_EX_TOOLWINDOW |
                WS_EX_NOACTIVATE |
                WS_EX_TOPMOST |
                WS_EX_LAYERED;

            _hwndInput = CreateWindowExW(
                inputExStyle,
                InputClassName,
                "Sill Transport Input Proxy",
                WS_POPUP,
                -32000,
                -32000,
                32,
                32,
                _hwndVisual,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (_hwndInput == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CreateWindowExW(HWND_Input) failed: {Marshal.GetLastWin32Error()}");
            }

            SetWindowLongPtrW(_hwndInput, GWLP_USERDATA, selfPtr);
            ApplyNonRudeDwmAttributes(_hwndInput, enableHostBackdrop: false);

            // 3. Initialize DirectComposition + Direct2D1 + DirectWrite RWBG WOLED visual tree
            _renderer.Initialize(_hwndVisual, _currentCanvasBounds.Width, _currentCanvasBounds.Height);

            _lastReportedActivity = new OverlayActivity(
                IsVisible: false,
                WantsSpectrum: false,
                IsHoverHidden: false,
                HasLiveHostBackdrop: _renderer.HasLiveHostBackdrop);
            _onActivity(_lastReportedActivity);

            _startedGate.Set();

            // 4. High-efficiency adaptive message & waitable-timer pump
            RunStaMessageLoop();
        }
        catch (Exception ex)
        {
            _startupError = ex;
            _startedGate.Set();
        }
        finally
        {
            CleanupOnStaThread();
        }
    }

    private void RunStaMessageLoop()
    {
        bool running = true;
        IntPtr timerHandle = _waitableTimer;

        while (running && !_disposed)
        {
            while (PeekMessageW(out NativeMsg msg, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                if (msg.message == WM_APP_SHUTDOWN || msg.message == 0x0012 /* WM_QUIT */)
                {
                    running = false;
                    break;
                }

                if (_offscreenHeadlessMode && msg.hwnd == _hwndInput && msg.message == WM_MOUSEMOVE)
                {
                    // Ignore OS-synthesized physical cursor WM_MOUSEMOVE queued during SetCapture/ReleaseCapture in headless tests
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            if (!running || _disposed) break;

            while (_staWorkItems.TryDequeue(out Action? item))
            {
                item();
            }

            int nextWakeMs;
            try
            {
                nextWakeMs = StepAndPresentFrame();
                if (_consecutiveRenderFaults > 0)
                {
                    _consecutiveRenderFaults = 0;
                    _lastRuntimeFault = null;
                }
            }
            catch (Exception ex)
            {
                _consecutiveRenderFaults++;
                _lastRuntimeFault = $"Overlay frame fault (#{_consecutiveRenderFaults}): {ex.GetType().Name}: {ex.Message}";
                HideBothWindows();
                EmitActivityIfChanged(new OverlayActivity(false, false, false, false));

                if (_hwndVisual != IntPtr.Zero && !_disposed)
                {
                    try
                    {
                        _renderer.Initialize(
                            _hwndVisual,
                            Math.Max(64, _currentCanvasBounds.Width),
                            Math.Max(32, _currentCanvasBounds.Height));
                    }
                    catch (Exception reinitEx)
                    {
                        _lastRuntimeFault = $"Overlay reinit fault (#{_consecutiveRenderFaults}): {reinitEx.GetType().Name}: {reinitEx.Message}";
                    }
                }

                EmitActivityIfChanged(new OverlayActivity(false, false, false, _renderer.HasLiveHostBackdrop));
                int backoffShift = Math.Min(_consecutiveRenderFaults - 1, 3);
                nextWakeMs = Math.Min(250 * (1 << backoffShift), 2000);
            }

            if (!_staWorkItems.IsEmpty)
            {
                continue;
            }

            if (timerHandle != IntPtr.Zero)
            {
                if (nextWakeMs <= 0)
                {
                    _next240HzFrameQpc = 0;
                    if (Volatile.Read(ref _pendingScene) is not null || !_staWorkItems.IsEmpty)
                    {
                        continue;
                    }
                    CancelWaitableTimer(timerHandle);
                    _ = MsgWaitForMultipleObjectsEx(0, null, uint.MaxValue, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                }
                else
                {
                    long dueTime100Ns;
                    if (nextWakeMs == 4)
                    {
                        long periodTicks = Math.Max(1L, (long)Math.Round(Stopwatch.Frequency / 240.0));
                        long afterRenderQpc = Stopwatch.GetTimestamp();
                        if (_next240HzFrameQpc <= 0)
                        {
                            _next240HzFrameQpc = afterRenderQpc + periodTicks;
                        }
                        else if (afterRenderQpc >= _next240HzFrameQpc)
                        {
                            long missed = (afterRenderQpc - _next240HzFrameQpc) / periodTicks + 1L;
                            _next240HzFrameQpc += missed * periodTicks;
                        }

                        long remTicks = Math.Max(0L, _next240HzFrameQpc - afterRenderQpc);
                        long rem100Ns = remTicks * 10_000_000L / Stopwatch.Frequency;
                        dueTime100Ns = -Math.Clamp(rem100Ns, 2_000L, 50_000L);
                    }
                    else
                    {
                        _next240HzFrameQpc = 0;
                        dueTime100Ns = -10_000L * Math.Clamp(nextWakeMs, 4, 2000);
                    }

                    SetWaitableTimer(timerHandle, ref dueTime100Ns, 0, IntPtr.Zero, IntPtr.Zero, false);
                    uint waitRes = MsgWaitForMultipleObjectsEx(1, &timerHandle, uint.MaxValue, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
                    if (waitRes == WAIT_OBJECT_0)
                    {
                        continue;
                    }
                }
            }
            else
            {
                uint waitMs = nextWakeMs <= 0 ? uint.MaxValue : (uint)nextWakeMs;
                _ = MsgWaitForMultipleObjectsEx(0, null, waitMs, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            }
        }
    }

    private int StepAndPresentFrame()
    {
        Interlocked.Exchange(ref _wakePosted, 0);

        long nowQpc = Stopwatch.GetTimestamp();
        double nowMs = GetNowMsQpc(nowQpc);

        SpectrumFrame? newSpec = Interlocked.Exchange(ref _pendingSpectrum, null);
        if (newSpec is not null)
        {
            _latestSpectrum = newSpec;
        }

        OverlayScene? newScene = Interlocked.Exchange(ref _pendingScene, null);
        if (newScene is not null)
        {
            OnNewSceneArrived(newScene);
            _forceImmediateCursorPoll = true;
        }

        if (_activeScene is null)
        {
            HideBothWindows();
            EmitActivityIfChanged(new OverlayActivity(false, false, false, _renderer.HasLiveHostBackdrop));
            return 0;
        }

        if (_renderer.IsDeviceLost() && _hwndVisual != IntPtr.Zero)
        {
            _renderer.Initialize(_hwndVisual, _currentCanvasBounds.Width, _currentCanvasBounds.Height);
        }

        // Poll physical cursor & primary mouse button at 240Hz while dragging on live desktop so fast flicks
        // outrunning non-activating MA_NOACTIVATE HWND_Input never strand or drop the drag!
        if ((_dragCandidateDown || _isDraggingFloatingPill) && !_offscreenHeadlessMode)
        {
            GetCursorPos(out POINT liveDragPt);
            if (IsPrimaryMouseButtonPhysicallyDown())
            {
                UpdateFloatingDragCore(liveDragPt.X, liveDragPt.Y);
            }
            else
            {
                UpdateFloatingDragCore(liveDragPt.X, liveDragPt.Y);
                EndFloatingDragCore(releaseHwndCapture: true);
            }
        }

        OverlayScene scene = ApplyEffectiveFloatingOverride(_activeScene, nowMs);
        AppearanceSettings app = scene.Settings.Appearance;
        MonitorDescriptor monitor = IslandGeometryMath.ResolveTargetMonitor(scene.Environment, app);

        // Update canvas HWND position ONLY when monitor, DPI, dock mode, or saved/dragged floating anchor changes
        if (!_offscreenHeadlessMode)
        {
            RectPx desiredCanvas = IslandGeometryMath.ComputeCanvasBounds(monitor, app);
            if (desiredCanvas != _currentCanvasBounds)
            {
                bool sizeChanged = desiredCanvas.Width != _currentCanvasBounds.Width
                    || desiredCanvas.Height != _currentCanvasBounds.Height;
                _currentCanvasBounds = desiredCanvas;
                SetWindowPos(
                    _hwndVisual,
                    HWND_TOPMOST,
                    desiredCanvas.Left,
                    desiredCanvas.Top,
                    desiredCanvas.Width,
                    desiredCanvas.Height,
                    SWP_NOACTIVATE);
                if (sizeChanged)
                {
                    _renderer.UpdateCanvasSize(desiredCanvas.Width, desiredCanvas.Height);
                }
                _forceImmediateCursorPoll = true;
            }
        }

        bool autoDimPaused = false;
        bool autoHidePaused = false;
        bool autoCompactPaused = false;
        int nextPauseBoundaryMs = 0;

        if (scene.Media.Clock.State == PlayState.Paused
            && !scene.MiniPlayerExpanded
            && !scene.InteractiveLocked
            && !_wasMiniPlayerExpanded
            && !_dragCandidateDown
            && !_isDraggingFloatingPill
            && _pressedButton == TransportButtonKind.None)
        {
            double pausedMs = Math.Max(0.0, (nowQpc - scene.Media.Clock.AtQpc) * 1000.0 / Stopwatch.Frequency);
            BehaviorSettings beh = scene.Settings.Behavior;

            if (beh.OnPause == PauseMode.CollapseCompact)
            {
                autoCompactPaused = true;
            }

            if (beh.PauseDimDelayMs > 0)
            {
                if (pausedMs >= beh.PauseDimDelayMs)
                {
                    autoDimPaused = true;
                }
                else
                {
                    nextPauseBoundaryMs = (int)Math.Ceiling(beh.PauseDimDelayMs - pausedMs) + 10;
                }
            }

            if (beh.OnPause == PauseMode.HideAfterDelay && beh.PauseHideDelayMs > 0)
            {
                if (pausedMs >= beh.PauseHideDelayMs)
                {
                    autoHidePaused = true;
                }
                else
                {
                    int remHide = (int)Math.Ceiling(beh.PauseHideDelayMs - pausedMs) + 10;
                    nextPauseBoundaryMs = nextPauseBoundaryMs > 0 ? Math.Min(nextPauseBoundaryMs, remHide) : remHide;
                }
            }
        }

        bool deferPauseSuppression = _wasMiniPlayerExpanded
            || _dragCandidateDown
            || _isDraggingFloatingPill
            || _pressedButton != TransportButtonKind.None;
        bool suppressed = IsSceneSuppressed(scene, deferPauseSuppression) || autoHidePaused;
        if (suppressed)
        {
            CancelActiveDragIfAny();
            CancelActiveButtonPressIfAny(releaseHwndCapture: true);
            var supObs = _offscreenHeadlessMode && _headlessCursorOverride is { } supOverride
                ? supOverride
                : SampleCursorAndModifiers(nowMs, scene.Settings.Behavior.MiniPlayerModifier);
            _lastCursorObs = supObs;
            _lastDecision = _hoverMachine.Step(
                in supObs,
                monitor.MonitorBoundsPx,
                _currentCanvasBounds,
                _currentCanvasBounds,
                monitor.ScaleFactor,
                scene.Settings.Behavior,
                app.Vanish,
                sceneSuppressed: true,
                forceExpandedByScene: false,
                dockMode: app.DockMode,
                pointerCaptureActive: false);
            _hasLastDecision = true;
            _wasMiniPlayerExpanded = false;
            _latchedExpandedDesiredWidthPx = 0.0;
            _latchedExpandedScaleFactor = 1.0;
            _forceImmediateCursorPoll = true;

            _renderer.HideAndResetMotion();
            HideBothWindows();
            EmitActivityIfChanged(new OverlayActivity(false, false, false, _renderer.HasLiveHostBackdrop));
            return 0;
        }

        if (autoDimPaused && !scene.DimmedPaused)
        {
            scene = scene with { DimmedPaused = true };
        }
        if (autoCompactPaused && !scene.CompactMode)
        {
            scene = scene with { CompactMode = true };
        }

        long? clampDur = scene.Media.Track?.DurationMs is long trackDur and > 0
            ? trackDur
            : scene.Lyrics?.InferredDurationMs;
        double playbackMs = scene.Media.Clock.EvaluateMs(nowQpc, clampDur)
            + scene.Settings.Lyrics.GlobalOffsetMs
            + scene.TrackOffsetMs;

        var lineSel = KaraokeLayoutEngine.ResolveActiveLine(scene, playbackMs, nowQpc);

        MeasuredLyricLine measured = _renderer.MeasureAndEnsureLineSurfaces(
            scene,
            in lineSel,
            monitor.ScaleFactor,
            _renderer.CurrentSmoothedPanOffsetPx);

        double rawPassiveDesiredWidthPx = measured.EffectiveContentWidthPx + 12.0;
        bool rawHasSecondLine = !string.IsNullOrWhiteSpace(measured.SecondaryText);

        bool freezeDragDimensions = _dragCandidateDown || _isDraggingFloatingPill;
        double passiveDesiredWidthPx;
        bool hasSecondLine;
        bool effectiveCompactMode;

        if (freezeDragDimensions)
        {
            double dpiRatio = Math.Max(0.25, monitor.ScaleFactor) / Math.Max(0.25, _dragInitialScaleFactor);
            passiveDesiredWidthPx = _dragLatchedDesiredLyricWidthPx * dpiRatio;
            hasSecondLine = _dragLatchedHasSecondLine;
            effectiveCompactMode = _dragLatchedCompactMode;
        }
        else
        {
            passiveDesiredWidthPx = rawPassiveDesiredWidthPx;
            hasSecondLine = rawHasSecondLine;
            effectiveCompactMode = scene.CompactMode;
            _lastPassiveDesiredLyricWidthPx = passiveDesiredWidthPx;
            _lastPassiveHasSecondLine = hasSecondLine;
            _lastPassiveCompactMode = effectiveCompactMode;
        }

        IslandLayoutMetrics passiveLogicalLayout = IslandGeometryMath.ComputeLayout(
            monitor,
            app,
            passiveDesiredWidthPx,
            isExpanded: false,
            hasSecondLine: hasSecondLine,
            compactMode: effectiveCompactMode,
            driftOffsetPx: _currentTrackDriftPx);

        IslandLayoutMetrics passiveLayout = GetOrComputeLayout(
            ref _cachedPassiveKey,
            ref _cachedPassiveLayout,
            monitor,
            app,
            passiveDesiredWidthPx,
            isExpanded: false,
            hasSecondLine: hasSecondLine,
            compactMode: effectiveCompactMode,
            driftOffsetPx: _currentTrackDriftPx);

        double expandedDpiRatio = Math.Max(0.25, monitor.ScaleFactor) / Math.Max(0.25, _latchedExpandedScaleFactor);
        double candidateExpandedWidthPx = _wasMiniPlayerExpanded
            ? _latchedExpandedDesiredWidthPx * expandedDpiRatio
            : passiveDesiredWidthPx;

        IslandLayoutMetrics expandedLayout = GetOrComputeLayout(
            ref _cachedExpandedKey,
            ref _cachedExpandedLayout,
            monitor,
            app,
            candidateExpandedWidthPx,
            isExpanded: true,
            hasSecondLine: hasSecondLine,
            compactMode: false,
            driftOffsetPx: _currentTrackDriftPx);

        bool forceExpanded = scene.MiniPlayerExpanded || scene.InteractiveLocked;
        bool pointerCaptureActive = _dragCandidateDown
            || _isDraggingFloatingPill
            || _pressedButton != TransportButtonKind.None;

        HoverMachineDecision decision;
        if (_forceImmediateCursorPoll || pointerCaptureActive || !_hasLastDecision || nowQpc >= _nextCursorPollQpc)
        {
            _forceImmediateCursorPoll = false;
            _lastCursorObs = _offscreenHeadlessMode && _headlessCursorOverride is { } headObs
                ? headObs
                : SampleCursorAndModifiers(nowMs, scene.Settings.Behavior.MiniPlayerModifier);

            RectPx livePillRect = passiveLayout.IslandScreenPx;
            RectPx? pendingWiderRect = null;
            float curVisW = _renderer.CurrentSmoothedWidthPx;
            if (curVisW > 1f && passiveLayout.IslandCanvasPx.Width > curVisW + 2.0f)
            {
                int visWInt = Math.Max(32, (int)Math.Round(curVisW));
                livePillRect = passiveLayout.HorizontalAnchor switch
                {
                    HorizontalGrowthAnchor.Left => new RectPx(
                        passiveLayout.IslandScreenPx.Left,
                        passiveLayout.IslandScreenPx.Top,
                        passiveLayout.IslandScreenPx.Left + visWInt,
                        passiveLayout.IslandScreenPx.Bottom),
                    HorizontalGrowthAnchor.Right => new RectPx(
                        passiveLayout.IslandScreenPx.Right - visWInt,
                        passiveLayout.IslandScreenPx.Top,
                        passiveLayout.IslandScreenPx.Right,
                        passiveLayout.IslandScreenPx.Bottom),
                    _ => new RectPx(
                        (passiveLayout.IslandScreenPx.Left + passiveLayout.IslandScreenPx.Right) / 2 - visWInt / 2,
                        passiveLayout.IslandScreenPx.Top,
                        (passiveLayout.IslandScreenPx.Left + passiveLayout.IslandScreenPx.Right) / 2 + visWInt / 2,
                        passiveLayout.IslandScreenPx.Bottom)
                };
                pendingWiderRect = passiveLayout.IslandScreenPx;
            }

            decision = _hoverMachine.Step(
                in _lastCursorObs,
                monitor.MonitorBoundsPx,
                livePillRect,
                expandedLayout.IslandScreenPx,
                monitor.ScaleFactor,
                scene.Settings.Behavior,
                app.Vanish,
                sceneSuppressed: false,
                forceExpandedByScene: forceExpanded,
                pendingWiderPillScreenPx: pendingWiderRect,
                dockMode: app.DockMode,
                horizontalAnchor: passiveLayout.HorizontalAnchor,
                pointerCaptureActive: pointerCaptureActive);

            _lastDecision = decision;
            _hasLastDecision = true;
            long pollDelayTicks = (long)(Math.Max(4, decision.RecommendedPollIntervalMs) * (Stopwatch.Frequency / 1000.0));
            _nextCursorPollQpc = nowQpc + pollDelayTicks;
        }
        else
        {
            decision = _lastDecision;
        }

        if (decision.IsMiniPlayerExpanded)
        {
            if (!_wasMiniPlayerExpanded)
            {
                _wasMiniPlayerExpanded = true;
                float curVisW = _renderer.CurrentSmoothedWidthPx;
                double presentedLyricWidthPx = curVisW > 1f
                    ? Math.Max(0.0, curVisW - (passiveLayout.IslandCanvasPx.Width - passiveLayout.LyricViewportCanvasPx.Width))
                    : passiveDesiredWidthPx;
                _latchedExpandedDesiredWidthPx = presentedLyricWidthPx;
                _latchedExpandedScaleFactor = Math.Max(0.25, monitor.ScaleFactor);
                candidateExpandedWidthPx = _latchedExpandedDesiredWidthPx;
                expandedLayout = GetOrComputeLayout(
                    ref _cachedExpandedKey,
                    ref _cachedExpandedLayout,
                    monitor,
                    app,
                    candidateExpandedWidthPx,
                    isExpanded: true,
                    hasSecondLine: hasSecondLine,
                    compactMode: false,
                    driftOffsetPx: _currentTrackDriftPx);
            }
        }
        else
        {
            _wasMiniPlayerExpanded = false;
            _latchedExpandedDesiredWidthPx = 0.0;
            _latchedExpandedScaleFactor = 1.0;
        }

        IslandLayoutMetrics activeLayout = decision.IsMiniPlayerExpanded ? expandedLayout : passiveLayout;
        IslandLayoutMetrics activeLogicalLayout = decision.IsMiniPlayerExpanded
            ? IslandGeometryMath.ComputeLayout(
                monitor, app, candidateExpandedWidthPx, isExpanded: true, hasSecondLine: hasSecondLine, compactMode: false, driftOffsetPx: _currentTrackDriftPx)
            : passiveLogicalLayout;

        _lastPresentedIslandScreenBounds = activeLayout.IslandScreenPx;
        _lastLogicalIslandScreenBounds = activeLogicalLayout.IslandScreenPx;

        KaraokeSweepState sweep = KaraokeLayoutEngine.EvaluateSweep(
            measured,
            lineSel.Line,
            playbackMs,
            activeLayout.LyricViewportCanvasPx.Width,
            monitor.ScaleFactor,
            app);

        HoverVanishVisualSample vanish = _hoverMachine.EvaluateVisualSample(
            nowMs,
            app.Vanish,
            activeLayout.IslandCanvasPx.Height,
            monitor.ScaleFactor,
            app.DockMode);

        TransportButtonKind visualPressedButton =
            _pressedButton != TransportButtonKind.None && _hoveredButton == _pressedButton
                ? _pressedButton
                : TransportButtonKind.None;

        _renderer.RenderFrame(
            scene,
            activeLayout,
            measured,
            in sweep,
            in vanish,
            _latestSpectrum,
            _hoveredButton,
            visualPressedButton,
            nowMs,
            isVisible: true,
            snapImmediately: freezeDragDimensions);

        (RectPx renderedScreenRect, float renderedTopR, float renderedBottomR) =
            _renderer.ResolveRenderedScreenSilhouette(activeLayout);
        (RectPx renderedLogicalRect, _, _) =
            _renderer.ResolveRenderedScreenSilhouette(activeLogicalLayout);
        _lastRenderedLogicalIslandScreenBounds = renderedLogicalRect;

        if (!_offscreenHeadlessMode && !_visualWindowShown)
        {
            ShowWindow(_hwndVisual, SW_SHOWNOACTIVATE);
            _visualWindowShown = true;
        }

        // Expanded Transport Bar / Ctrl-summoned Floating Pill shows HWND_Input once width & height have settled
        // (and stays locked active throughout any active pointer capture / drag).
        bool boxSettledForInput = _renderer.IsExpandedBoxSettled(
            activeLayout.IslandCanvasPx.Width,
            activeLayout.IslandCanvasPx.Height,
            tolerancePx: 1.0f);

        bool logicalShouldCaptureInput = pointerCaptureActive
            || (decision.ShouldShowInputWindow && boxSettledForInput);
        _logicalInputCaptureActive = logicalShouldCaptureInput;
        Volatile.Write(ref _lastRenderedSceneRevision, scene.Revision);

        if (_offscreenHeadlessMode)
        {
            if (logicalShouldCaptureInput)
            {
                _currentInputBounds = renderedScreenRect;
                _currentInputTopRadiusPx = renderedTopR;
                _currentInputBottomRadiusPx = renderedBottomR;
            }
            else if (!_dragCandidateDown && _pressedButton == TransportButtonKind.None)
            {
                _hoveredButton = TransportButtonKind.None;
                _pressedButton = TransportButtonKind.None;
            }
        }

        UpdateInputProxyWindow(
            logicalShouldCaptureInput && !_offscreenHeadlessMode,
            renderedScreenRect,
            renderedTopR,
            renderedBottomR,
            isAnimatingDimensions: !freezeDragDimensions && _renderer.IsMotionSettling);

        bool wantsSpectrum = !decision.IsHoverHidden
            && app.ShowSpectrum
            && scene.Media.Clock.State == PlayState.Playing
            && scene.Environment.IsDisplayOn;

        EmitActivityIfChanged(new OverlayActivity(
            IsVisible: true,
            WantsSpectrum: wantsSpectrum,
            IsHoverHidden: decision.IsHoverHidden,
            HasLiveHostBackdrop: _renderer.HasLiveHostBackdrop));

        bool isPlaying = scene.Media.Clock.State == PlayState.Playing;
        bool isLineSyncedOverflowPanning = !decision.IsHoverHidden
            && isPlaying
            && measured.Syllables.Count == 0
            && lineSel.Line is { StartMs: long ls, EndMs: long le } && le > ls
            && measured.PrimaryWidthPx > activeLayout.LyricViewportCanvasPx.Width + 1.5f;

        bool activelyAnimatingVisuals =
            _dragCandidateDown
            || _isDraggingFloatingPill
            || decision.State is OverlayInteractionState.EvadingOut or OverlayInteractionState.RecoveringIn
            || (!decision.IsHoverHidden && _renderer.IsMotionSettling)
            || (!decision.IsHoverHidden && isPlaying
                && (sweep.ActiveSyllableIndex >= 0 || wantsSpectrum || isLineSyncedOverflowPanning));

        if (activelyAnimatingVisuals)
        {
            return 4; // 240Hz frame cadence
        }

        int wakeMs = decision.RecommendedPollIntervalMs;

        if (!decision.IsHoverHidden && isPlaying)
        {
            double effectiveSpeed = Math.Max(0.25, scene.Media.Clock.Rate + Math.Max(0.0, scene.Media.Clock.SlewRate));

            for (int i = 0; i < measured.Syllables.Count; i++)
            {
                long sylStart = measured.Syllables[i].StartMs;
                if (sylStart > playbackMs)
                {
                    double wallDeltaMs = (sylStart - playbackMs) / effectiveSpeed;
                    int msToSyl = (int)Math.Clamp(Math.Ceiling(wallDeltaMs), 4.0, 2000.0);
                    wakeMs = wakeMs > 0 ? Math.Min(wakeMs, msToSyl) : msToSyl;
                    break;
                }
            }

            if (scene.Lyrics is { Lines.Count: > 0 } doc)
            {
                int nextIdx = lineSel.LineIndex + 1;
                if (nextIdx >= 0 && nextIdx < doc.Lines.Count && doc.Lines[nextIdx].StartMs is long nextStartMs)
                {
                    double wallDeltaMs = (nextStartMs - playbackMs) / effectiveSpeed;
                    int msToNextLine = (int)Math.Clamp(Math.Ceiling(wallDeltaMs), 4.0, 2000.0);
                    wakeMs = wakeMs > 0 ? Math.Min(wakeMs, msToNextLine) : msToNextLine;
                }
            }
        }

        if (nextPauseBoundaryMs > 0)
        {
            wakeMs = wakeMs > 0 ? Math.Min(wakeMs, nextPauseBoundaryMs) : nextPauseBoundaryMs;
        }

        return wakeMs;
    }

    private OverlayScene ApplyEffectiveFloatingOverride(OverlayScene scene, double nowMs)
    {
        if (_floatingAnchorOverride is not { } ov)
        {
            return scene;
        }

        AppearanceSettings app = scene.Settings.Appearance;
        if (app.DockMode != IslandDockMode.Floating)
        {
            _floatingAnchorOverride = null;
            return scene;
        }

        if (!_isDraggingFloatingPill && ov.ReleasedAtMs is double relMs)
        {
            bool savedAnchorChanged =
                !string.Equals(app.FloatingMonitorId, ov.BaseMonitorId, StringComparison.Ordinal)
                || !NullableDoubleClose(app.FloatingNormalizedX, ov.BaseNormalizedX)
                || !NullableDoubleClose(app.FloatingNormalizedY, ov.BaseNormalizedY);

            if (savedAnchorChanged || (nowMs - relMs) > 1500.0)
            {
                _floatingAnchorOverride = null;
                return scene;
            }
        }

        return scene with
        {
            Settings = scene.Settings with
            {
                Appearance = app with
                {
                    FloatingMonitorId = ov.MonitorId,
                    FloatingNormalizedX = ov.NormalizedX,
                    FloatingNormalizedY = ov.NormalizedY
                }
            }
        };
    }

    private static bool NullableDoubleClose(double? a, double? b)
    {
        if (!a.HasValue && !b.HasValue) return true;
        if (!a.HasValue || !b.HasValue) return false;
        return Math.Abs(a.Value - b.Value) <= 1e-5;
    }

    private IslandLayoutMetrics GetOrComputeLayout(
        ref PassiveLayoutCacheKey cachedKey,
        ref IslandLayoutMetrics? cachedMetrics,
        MonitorDescriptor monitor,
        AppearanceSettings appearance,
        double desiredWidthPx,
        bool isExpanded,
        bool hasSecondLine,
        bool compactMode,
        int driftOffsetPx)
    {
        var key = new PassiveLayoutCacheKey(
            MonitorBounds: monitor.MonitorBoundsPx,
            Dpi: monitor.Dpi,
            Appearance: appearance,
            DesiredWidthHalfPx: (int)Math.Round(desiredWidthPx * 2.0),
            IsExpanded: isExpanded,
            HasSecondLine: hasSecondLine,
            CompactMode: compactMode,
            DriftOffsetPx: driftOffsetPx,
            HeadlessRelocated: _offscreenHeadlessMode);

        if (cachedMetrics is not null && key == cachedKey)
        {
            return cachedMetrics;
        }

        IslandLayoutMetrics computed = IslandGeometryMath.ComputeLayout(
            monitor,
            appearance,
            desiredWidthPx,
            isExpanded,
            hasSecondLine,
            compactMode,
            driftOffsetPx);

        if (_offscreenHeadlessMode)
        {
            computed = RelocateLayoutToCanvas(computed, _currentCanvasBounds);
        }

        cachedKey = key;
        cachedMetrics = computed;
        return computed;
    }

    private void OnNewSceneArrived(OverlayScene next)
    {
        OverlayScene? prev = _activeScene;
        _activeScene = next;

        AppearanceSettings app = next.Settings.Appearance;
        if (_floatingAnchorOverride is { ReleasedAtMs: not null } ov && !_isDraggingFloatingPill)
        {
            bool savedAnchorChanged =
                app.DockMode != IslandDockMode.Floating
                || !string.Equals(app.FloatingMonitorId, ov.BaseMonitorId, StringComparison.Ordinal)
                || !NullableDoubleClose(app.FloatingNormalizedX, ov.BaseNormalizedX)
                || !NullableDoubleClose(app.FloatingNormalizedY, ov.BaseNormalizedY);

            if (savedAnchorChanged)
            {
                _floatingAnchorOverride = null;
            }
        }

        // Cancel any in-flight drag if user switched away from Floating mode
        if (app.DockMode != IslandDockMode.Floating && (_dragCandidateDown || _isDraggingFloatingPill))
        {
            CancelActiveDragIfAny();
        }

        MonitorDescriptor mon = IslandGeometryMath.ResolveTargetMonitor(next.Environment, app);

        string? trackKey = next.Media.Track?.Key.Value;
        bool trackChanged = !string.Equals(trackKey, _lastTrackKey, StringComparison.Ordinal);
        bool lyricsChanged = !ReferenceEquals(next.Lyrics, _lastLyricDocRef);
        bool dockModeChanged = prev?.Settings.Appearance.DockMode != app.DockMode;
        bool dpiOrMaxWidthChanged = Math.Abs(mon.ScaleFactor - _lastMonitorScale) > 1e-4
            || app.MaxIslandWidthDip != _lastMaxIslandWidthDip
            || dockModeChanged;

        if (trackChanged || dockModeChanged)
        {
            _lastTrackKey = trackKey;
            if (trackChanged)
            {
                _trackSequenceCounter++;
                _lastLyricDocRef = null;
                if (!_dragCandidateDown && !_isDraggingFloatingPill && _pressedButton == TransportButtonKind.None)
                {
                    _wasMiniPlayerExpanded = false;
                    _latchedExpandedDesiredWidthPx = 0.0;
                    _latchedExpandedScaleFactor = 1.0;
                }
            }

            _currentTrackDriftPx = IslandGeometryMath.ComputeTrackDriftPx(
                trackKey,
                _trackSequenceCounter,
                next.Settings.Behavior.WoledPixelDrift,
                app.DockMode);
        }

        if (trackChanged || lyricsChanged || dpiOrMaxWidthChanged)
        {
            _lastLyricDocRef = next.Lyrics;
            _lastMonitorScale = mon.ScaleFactor;
            _lastMaxIslandWidthDip = app.MaxIslandWidthDip;

            int estimatedSongWideMaxPx = EstimateSongWideMaxWidthPx(next, mon);
            int maxAllowedPx = IslandGeometryMath.SnapEvenPx(
                Math.Clamp(app.MaxIslandWidthDip, 320, 720),
                mon.ScaleFactor);
            _hoverMachine.NotifyTrackAndSongMaxWidth(
                trackKey,
                estimatedSongWideMaxPx,
                maxAllowedPx,
                forceReset: trackChanged || dpiOrMaxWidthChanged);
        }
    }

    private static int EstimateSongWideMaxWidthPx(OverlayScene scene, MonitorDescriptor monitor)
    {
        double s = monitor.ScaleFactor;
        double u = Math.Clamp(scene.Settings.Appearance.ScalePercent, 50, 200) / 100.0;
        double approxPxPerChar = 14.2 * u * s;
        int maxAllowed = IslandGeometryMath.SnapEvenPx(
            Math.Clamp(scene.Settings.Appearance.MaxIslandWidthDip, 320, 720),
            s);

        int widestChars = 14;
        if (scene.Lyrics is { Lines.Count: > 0 } doc)
        {
            for (int i = 0; i < doc.Lines.Count; i++)
            {
                int len = doc.Lines[i].Text?.Length ?? 0;
                if (len > widestChars) widestChars = len;
            }
        }

        int rawPx = (int)Math.Round(widestChars * approxPxPerChar + 110 * s);
        return Math.Clamp(IslandGeometryMath.MakeEven(rawPx), 220, maxAllowed);
    }

    private void UpdateInputProxyWindow(
        bool shouldShow,
        RectPx targetScreenRect,
        float topRadiusPx,
        float bottomRadiusPx,
        bool isAnimatingDimensions = false)
    {
        if (_hwndInput == IntPtr.Zero) return;

        if (!shouldShow && !_dragCandidateDown && _pressedButton == TransportButtonKind.None)
        {
            if (_inputWindowShown)
            {
                ShowWindow(_hwndInput, SW_HIDE);
                _inputWindowShown = false;
                _trackingInputMouseLeave = false;
                _hoveredButton = TransportButtonKind.None;
                _pressedButton = TransportButtonKind.None;
            }
            return;
        }

        int w = Math.Max(16, targetScreenRect.Width);
        int h = Math.Max(16, targetScreenRect.Height);
        var desiredSig = new InputMaskSignature(
            w,
            h,
            (int)Math.Round(topRadiusPx * 10f),
            (int)Math.Round(bottomRadiusPx * 10f));

        if (_inputWindowShown && isAnimatingDimensions)
        {
            int dw = Math.Abs(targetScreenRect.Width - _currentInputBounds.Width);
            int dh = Math.Abs(targetScreenRect.Height - _currentInputBounds.Height);
            int dx = Math.Abs(targetScreenRect.Left - _currentInputBounds.Left);
            int dy = Math.Abs(targetScreenRect.Top - _currentInputBounds.Top);
            if (dw < 2 && dh < 2 && dx < 2 && dy < 2)
            {
                return;
            }
        }

        if (!_inputWindowShown || desiredSig != _stampedInputSignature)
        {
            _currentInputBounds = targetScreenRect;
            _currentInputTopRadiusPx = topRadiusPx;
            _currentInputBottomRadiusPx = bottomRadiusPx;
            _stampedInputSignature = desiredSig;
            StampMinimalAlphaHitSurface(
                _hwndInput,
                targetScreenRect,
                topRadiusPx,
                bottomRadiusPx);
            if (!_inputWindowShown)
            {
                ShowWindow(_hwndInput, SW_SHOWNOACTIVATE);
                _inputWindowShown = true;
            }
        }
        else if (targetScreenRect != _currentInputBounds)
        {
            // Fast 0-GDI-allocation move when dragging unlocked floating pill across screen!
            _currentInputBounds = targetScreenRect;
            _currentInputTopRadiusPx = topRadiusPx;
            _currentInputBottomRadiusPx = bottomRadiusPx;
            SetWindowPos(
                _hwndInput,
                HWND_TOPMOST,
                targetScreenRect.Left,
                targetScreenRect.Top,
                w,
                h,
                SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// Populates HWND_Input via UpdateLayeredWindow with alpha = 1/255 inside the island silhouette
    /// (visually 0.00 imperceptible, 100% mouse hit-active) and alpha = 0 outside rounded corners.
    /// </summary>
    private static void StampMinimalAlphaHitSurface(IntPtr hwnd, RectPx screenRect, float topRadiusPx, float bottomRadiusPx)
    {
        int w = Math.Max(16, screenRect.Width);
        int h = Math.Max(16, screenRect.Height);

        IntPtr memDc = CreateCompatibleDC(IntPtr.Zero);
        if (memDc == IntPtr.Zero) return;

        IntPtr hDib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = w,
                biHeight = -h, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            };

            hDib = CreateDIBSection(memDc, ref bmi, 0, out void* bits, IntPtr.Zero, 0);
            if (hDib == IntPtr.Zero || bits == null) return;

            oldObj = SelectObject(memDc, hDib);

            uint* px = (uint*)bits;
            float rt = Math.Max(0f, topRadiusPx);
            float rb = Math.Max(0f, bottomRadiusPx);

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    bool inside = IsPointInsideRoundedBox(x + 0.5f, y + 0.5f, w, h, rt, rb);
                    px[y * w + x] = inside ? 0x01000000u : 0x00000000u;
                }
            }

            var dstPt = new POINT { X = screenRect.Left, Y = screenRect.Top };
            var size = new SIZE { cx = w, cy = h };
            var srcPt = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
            SetWindowPos(hwnd, HWND_TOPMOST, screenRect.Left, screenRect.Top, w, h, SWP_NOACTIVATE);
        }
        finally
        {
            if (oldObj != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (hDib != IntPtr.Zero) DeleteObject(hDib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
        }
    }

    private static bool IsPointInsideRoundedBox(float x, float y, float w, float h, float rt, float rb)
    {
        if (rt > 0.5f && y < rt)
        {
            if (x < rt)
            {
                float dx = rt - x, dy = rt - y;
                return dx * dx + dy * dy <= rt * rt;
            }
            if (x > w - rt)
            {
                float dx = x - (w - rt), dy = rt - y;
                return dx * dx + dy * dy <= rt * rt;
            }
        }
        else if (rb > 0.5f && y > h - rb)
        {
            if (x < rb)
            {
                float dx = rb - x, dy = y - (h - rb);
                return dx * dx + dy * dy <= rb * rb;
            }
            if (x > w - rb)
            {
                float dx = x - (w - rb), dy = y - (h - rb);
                return dx * dx + dy * dy <= rb * rb;
            }
        }
        return true;
    }

    private bool IsFloatingDockActive() =>
        _activeScene is { Settings.Appearance.DockMode: IslandDockMode.Floating };

    private bool BeginFloatingDragCore(int cursorScreenX, int cursorScreenY, bool captureHwnd)
    {
        if (!IsFloatingDockActive() || _activeScene is null)
        {
            return false;
        }

        _hoverMachine.NotifyExpandedInteraction();

        double nowMs = GetNowMsQpc(Stopwatch.GetTimestamp());
        OverlayScene effScene = ApplyEffectiveFloatingOverride(_activeScene, nowMs);
        AppearanceSettings app = effScene.Settings.Appearance;
        MonitorDescriptor mon = IslandGeometryMath.ResolveTargetMonitor(effScene.Environment, app);

        RectPx pillRect = _lastRenderedLogicalIslandScreenBounds.Width > 0
            ? _lastRenderedLogicalIslandScreenBounds
            : (_lastLogicalIslandScreenBounds.Width > 0
                ? _lastLogicalIslandScreenBounds
                : IslandGeometryMath.ComputeLayout(
                    mon,
                    app,
                    desiredLyricWidthPx: 220,
                    isExpanded: _wasMiniPlayerExpanded,
                    hasSecondLine: false,
                    compactMode: false,
                    driftOffsetPx: 0).IslandScreenPx);

        (_, VerticalGrowthAnchor vAnchor) = IslandGeometryMath.ResolveGrowthAnchors(app);
        int passiveRowH = _cachedPassiveLayout is { } pas
            ? Math.Max(20, (int)Math.Round(pas.IslandCanvasPx.Height))
            : pillRect.Height;

        int safeW = Math.Max(64, pillRect.Width);
        int safeH = Math.Max(24, pillRect.Height);
        float curSmoothedW = _renderer.CurrentSmoothedWidthPx;
        double latchedLyricW = curSmoothedW > 1f && _cachedPassiveLayout is { } cp
            ? Math.Max(0.0, curSmoothedW - (cp.IslandCanvasPx.Width - cp.LyricViewportCanvasPx.Width))
            : _lastPassiveDesiredLyricWidthPx;

        _dragCandidateDown = true;
        _isDraggingFloatingPill = false;
        _dragStartScreenX = cursorScreenX;
        _dragStartScreenY = cursorScreenY;
        _dragGrabRatioX = Math.Clamp((cursorScreenX - pillRect.Left) / (double)safeW, 0.0, 1.0);
        _dragGrabRatioY = Math.Clamp((cursorScreenY - pillRect.Top) / (double)safeH, 0.0, 1.0);
        _dragInitialScaleFactor = Math.Max(0.25, mon.ScaleFactor);
        _dragPillWidthPx = safeW;
        _dragPillHeightPx = safeH;
        _dragPassiveRowHeightPx = passiveRowH;
        _dragLatchedDesiredLyricWidthPx = latchedLyricW;
        _dragLatchedHasSecondLine = _lastPassiveHasSecondLine;
        _dragLatchedCompactMode = _lastPassiveCompactMode;
        _dragInitialVerticalAnchor = vAnchor;

        if (captureHwnd && _hwndInput != IntPtr.Zero)
        {
            SetCapture(_hwndInput);
        }

        return true;
    }

    private void UpdateFloatingDragCore(int cursorScreenX, int cursorScreenY)
    {
        if (!_dragCandidateDown || _activeScene is null)
        {
            return;
        }

        int dx = cursorScreenX - _dragStartScreenX;
        int dy = cursorScreenY - _dragStartScreenY;
        if (!_isDraggingFloatingPill && (dx * dx + dy * dy) < 9)
        {
            return;
        }

        _isDraggingFloatingPill = true;

        AppearanceSettings baseApp = _activeScene.Settings.Appearance;
        MonitorDescriptor fallbackMon = IslandGeometryMath.ResolveTargetMonitor(_activeScene.Environment, baseApp);
        MonitorDescriptor targetMon = IslandGeometryMath.FindMonitorForScreenPoint(
            _activeScene.Environment.Monitors,
            fallbackMon,
            cursorScreenX,
            cursorScreenY);

        RectPx mb = targetMon.MonitorBoundsPx;
        double dpiRatio = Math.Max(0.25, targetMon.ScaleFactor) / _dragInitialScaleFactor;
        int marginPx = Math.Max(4, IslandGeometryMath.SnapPx(IslandGeometryMath.FloatingScreenMarginDip, targetMon.ScaleFactor));
        int scaledW = IslandGeometryMath.MakeEven((int)Math.Round(_dragPillWidthPx * dpiRatio));
        int scaledH = IslandGeometryMath.MakeEven((int)Math.Round(_dragPillHeightPx * dpiRatio));
        int scaledPassiveH = IslandGeometryMath.MakeEven((int)Math.Round(_dragPassiveRowHeightPx * dpiRatio));

        int w = Math.Min(Math.Max(64, scaledW), Math.Max(64, mb.Width - marginPx * 2));
        int h = Math.Min(Math.Max(24, scaledH), Math.Max(24, mb.Height - marginPx * 2));
        int grabOffX = (int)Math.Round(_dragGrabRatioX * w);
        int grabOffY = (int)Math.Round(_dragGrabRatioY * h);

        int newLeft = Math.Clamp(cursorScreenX - grabOffX, mb.Left + marginPx, Math.Max(mb.Left + marginPx, mb.Right - marginPx - w));
        int newTop = Math.Clamp(cursorScreenY - grabOffY, mb.Top + marginPx, Math.Max(mb.Top + marginPx, mb.Bottom - marginPx - h));
        var draggedPillRect = new RectPx(newLeft, newTop, newLeft + w, newTop + h);

        FloatingAnchorCoordinate anchor = IslandGeometryMath.ComputeFloatingAnchorFromPillRect(
            targetMon,
            draggedPillRect,
            passiveRowHeightPx: scaledPassiveH,
            currentVerticalAnchor: _dragInitialVerticalAnchor);

        _floatingAnchorOverride = new FloatingAnchorOverride(
            MonitorId: anchor.MonitorId,
            NormalizedX: anchor.NormalizedX,
            NormalizedY: anchor.NormalizedY,
            BaseMonitorId: baseApp.FloatingMonitorId,
            BaseNormalizedX: baseApp.FloatingNormalizedX,
            BaseNormalizedY: baseApp.FloatingNormalizedY,
            ReleasedAtMs: null);
    }

    private void EndFloatingDragCore(bool releaseHwndCapture)
    {
        if (!_dragCandidateDown)
        {
            return;
        }

        bool wasDragging = _isDraggingFloatingPill;
        _dragCandidateDown = false;
        _isDraggingFloatingPill = false;

        if (releaseHwndCapture)
        {
            ReleaseCapture();
        }

        if (wasDragging && _floatingAnchorOverride is { } committed)
        {
            double nowMs = GetNowMsQpc(Stopwatch.GetTimestamp());
            _floatingAnchorOverride = committed with { ReleasedAtMs = nowMs };
            _hoverMachine.NotifyDragCommitted(nowMs);
            _onCommand(new AppCommand(
                AppCommandKind.UpdateFloatingPosition,
                NormalizedX: committed.NormalizedX,
                NormalizedY: committed.NormalizedY,
                MonitorId: committed.MonitorId));
        }
    }

    private void CancelActiveDragIfAny()
    {
        bool hadDrag = _dragCandidateDown || _isDraggingFloatingPill;
        _dragCandidateDown = false;
        _isDraggingFloatingPill = false;

        // Clear any uncommitted mid-drag override so a cancelled drag never strands the pill at a half-dragged position!
        if (_floatingAnchorOverride is { ReleasedAtMs: null })
        {
            _floatingAnchorOverride = null;
        }

        if (hadDrag)
        {
            ReleaseCapture();
        }
    }

    private void CancelActiveButtonPressIfAny(bool releaseHwndCapture)
    {
        bool hadCapture = _buttonCaptureActive;
        _pressedButton = TransportButtonKind.None;
        _buttonCaptureActive = false;

        if (releaseHwndCapture && hadCapture && _hwndInput != IntPtr.Zero && GetCapture() == _hwndInput)
        {
            ReleaseCapture();
        }
    }

    private void HideBothWindows()
    {
        CancelActiveDragIfAny();
        CancelActiveButtonPressIfAny(releaseHwndCapture: true);
        _logicalInputCaptureActive = false;
        if (_inputWindowShown && _hwndInput != IntPtr.Zero)
        {
            ShowWindow(_hwndInput, SW_HIDE);
            _inputWindowShown = false;
            _trackingInputMouseLeave = false;
        }
        if (_visualWindowShown && _hwndVisual != IntPtr.Zero)
        {
            ShowWindow(_hwndVisual, SW_HIDE);
            _visualWindowShown = false;
        }
        _hoveredButton = TransportButtonKind.None;
        _pressedButton = TransportButtonKind.None;
    }

    private void EmitActivityIfChanged(OverlayActivity next)
    {
        if (next != _lastReportedActivity)
        {
            _lastReportedActivity = next;
            _onActivity(next);
        }
    }

    private static bool IsSceneSuppressed(OverlayScene scene, bool deferPausedTimeout = false)
    {
        SuppressionFlags effectiveSuppression = deferPausedTimeout
            ? (scene.Suppression & ~SuppressionFlags.PausedTimeout)
            : scene.Suppression;
        if (effectiveSuppression != SuppressionFlags.None) return true;
        if (!scene.Environment.IsDisplayOn || scene.Environment.IsSessionLocked) return true;
        if (scene.Settings.Behavior.HideInFullscreen && scene.Environment.IsTargetFullscreen) return true;
        if (scene.Media.Track is null && !scene.MiniPlayerExpanded && !scene.InteractiveLocked) return true;
        return false;
    }

    private static IslandLayoutMetrics RelocateLayoutToCanvas(IslandLayoutMetrics m, RectPx canvas)
    {
        var box = m.IslandCanvasPx;
        var screen = new RectPx(
            canvas.Left + (int)Math.Round(box.Left),
            canvas.Top + (int)Math.Round(box.Top),
            canvas.Left + (int)Math.Round(box.Right),
            canvas.Top + (int)Math.Round(box.Bottom));
        return m with { CanvasScreenPx = canvas, IslandScreenPx = screen };
    }

    private static bool IsPrimaryMouseButtonPhysicallyDown()
    {
        int vkPrimary = GetSystemMetrics(SM_SWAPBUTTON) != 0 ? VK_RBUTTON : VK_LBUTTON;
        return (GetAsyncKeyState(vkPrimary) & 0x8000) != 0;
    }

    private static HotModifiers SampleHeldModifiers()
    {
        HotModifiers mods = HotModifiers.None;
        if ((GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0) mods |= HotModifiers.Control;
        if ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0) mods |= HotModifiers.Alt;
        if ((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0) mods |= HotModifiers.Shift;
        if ((GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0) mods |= HotModifiers.Win;
        return mods;
    }

    private static bool SampleForeignNonModifierKeyDown()
    {
        for (int vk = 0x08; vk <= 0xFE; vk++)
        {
            if (vk is VK_SHIFT or VK_CONTROL or VK_MENU
                or 0x14 /* VK_CAPITAL */
                or (>= 0x15 and <= 0x1F) /* IME Kana/Hangul/Junja/Final/Kanji/Convert/NonConvert/Accept/ModeChange */
                or VK_LWIN or VK_RWIN
                or 0x90 /* VK_NUMLOCK */ or 0x91 /* VK_SCROLL */
                or VK_LSHIFT or VK_RSHIFT
                or VK_LCONTROL or VK_RCONTROL
                or VK_LMENU or VK_RMENU
                or 0xE5 /* VK_PROCESSKEY */
                or (>= 0xF0 and <= 0xF5) /* OEM/JIS lock & toggle keys */)
            {
                continue;
            }

            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static CursorObservation SampleCursorAndModifiers(double nowMs, HotModifiers summonModifier)
    {
        GetCursorPos(out POINT pt);

        bool mouseDown =
            (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 ||
            (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0 ||
            (GetAsyncKeyState(VK_MBUTTON) & 0x8000) != 0 ||
            (GetAsyncKeyState(VK_XBUTTON1) & 0x8000) != 0 ||
            (GetAsyncKeyState(VK_XBUTTON2) & 0x8000) != 0;

        HotModifiers heldMods = SampleHeldModifiers();
        bool foreignKeyDown = summonModifier != HotModifiers.None
            && (heldMods & summonModifier) == summonModifier
            && SampleForeignNonModifierKeyDown();

        return new CursorObservation(nowMs, pt.X, pt.Y, mouseDown, heldMods, foreignKeyDown);
    }

    private static void ApplyNonRudeDwmAttributes(IntPtr hwnd, bool enableHostBackdrop)
    {
        SetPropW(hwnd, "NonRudeHWND", (IntPtr)1);
        int cornerPref = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
        int borderColor = unchecked((int)DWMWA_COLOR_NONE);
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        int disableTransitions = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));

        if (enableHostBackdrop)
        {
            int useBackdrop = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, ref useBackdrop, sizeof(int));
        }
    }

    private IntPtr HandleVisualWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return (IntPtr)MA_NOACTIVATE;
            case WM_NCHITTEST:
                return (IntPtr)HTTRANSPARENT;
            case WM_ERASEBKGND:
                return (IntPtr)1;
            case WM_DPICHANGED:
            case WM_DISPLAYCHANGE:
                _forceImmediateCursorPoll = true;
                SignalStaWake();
                return IntPtr.Zero;
            case WM_APP_WAKE:
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private IntPtr HandleInputWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                // CRITICAL: Clicking transport controls or dragging summoned floating pill NEVER steals focus!
                return (IntPtr)MA_NOACTIVATE;

            case WM_NCHITTEST:
                return (IntPtr)HTCLIENT;

            case WM_SETCURSOR:
            {
                if (_hoveredButton != TransportButtonKind.None)
                {
                    SetCursor(_hCursorHand);
                }
                else if (_pressedButton != TransportButtonKind.None)
                {
                    SetCursor(_hCursorArrow);
                }
                else if (IsFloatingDockActive())
                {
                    SetCursor(_hCursorSizeAll);
                }
                else
                {
                    SetCursor(_hCursorArrow);
                }
                return (IntPtr)1;
            }

            case WM_ERASEBKGND:
                return (IntPtr)1;

            case WM_MOUSEMOVE:
            {
                RecordInputClientPoint(lParam, out _, out _, out _, out _);

                if (!_dragCandidateDown && _pressedButton == TransportButtonKind.None)
                {
                    EnsureInputMouseLeaveTracking(hwnd);
                }

                if (_dragCandidateDown)
                {
                    GetCursorPos(out POINT dragPt);
                    UpdateFloatingDragCore(dragPt.X, dragPt.Y);
                    if (_isDraggingFloatingPill)
                    {
                        SetCursor(_hCursorSizeAll);
                        _forceImmediateCursorPoll = true;
                        SignalStaWake();
                    }
                    return IntPtr.Zero;
                }

                TransportButtonKind rawHit = HitTestInputPoint(lParam);
                if (_pressedButton != TransportButtonKind.None)
                {
                    TransportButtonKind capturedHover = rawHit == _pressedButton ? rawHit : TransportButtonKind.None;
                    if (capturedHover != _hoveredButton)
                    {
                        _hoveredButton = capturedHover;
                        SetCursor(capturedHover != TransportButtonKind.None ? _hCursorHand : _hCursorArrow);
                        SignalStaWake();
                    }
                    return IntPtr.Zero;
                }

                if (rawHit != _hoveredButton)
                {
                    _hoveredButton = rawHit;
                    SetCursor(rawHit != TransportButtonKind.None
                        ? _hCursorHand
                        : (IsFloatingDockActive() ? _hCursorSizeAll : _hCursorArrow));
                    SignalStaWake();
                }
                return IntPtr.Zero;
            }

            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
            {
                if (!_dragCandidateDown && !_isDraggingFloatingPill)
                {
                    CancelActiveButtonPressIfAny(releaseHwndCapture: true);
                    if (_inputWindowShown && _hwndInput != IntPtr.Zero)
                    {
                        ShowWindow(_hwndInput, SW_HIDE);
                        _inputWindowShown = false;
                        _trackingInputMouseLeave = false;
                    }
                    _logicalInputCaptureActive = false;
                    _hoveredButton = TransportButtonKind.None;
                    _pressedButton = TransportButtonKind.None;

                    double nowMs = GetNowMsQpc(Stopwatch.GetTimestamp());
                    GetCursorPos(out POINT curPt);
                    bool shouldEvade = (_activeScene?.Settings.Behavior.HoverHide ?? true)
                        && _hasLastDecision
                        && _lastDecision.KeepOutBoxScreenPx.Contains(curPt.X, curPt.Y);
                    _hoverMachine.NotifyWheelCollapsed(nowMs, shouldEvade);
                    _wasMiniPlayerExpanded = false;
                    _latchedExpandedDesiredWidthPx = 0.0;
                    _latchedExpandedScaleFactor = 1.0;

                    if (!_offscreenHeadlessMode)
                    {
                        int wheelX = (short)(lParam.ToInt64() & 0xFFFF);
                        int wheelY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                        var targetPt = (wheelX != 0 || wheelY != 0)
                            ? new POINT { X = wheelX, Y = wheelY }
                            : curPt;
                        IntPtr targetHwnd = WindowFromPoint(targetPt);
                        if (targetHwnd != IntPtr.Zero && targetHwnd != _hwndInput && targetHwnd != _hwndVisual)
                        {
                            PostMessageW(targetHwnd, msg, wParam, lParam);
                        }
                    }

                    _forceImmediateCursorPoll = true;
                    SignalStaWake();
                }
                return IntPtr.Zero;
            }

            case WM_MOUSELEAVE:
            {
                _trackingInputMouseLeave = false;
                if (_dragCandidateDown || _pressedButton != TransportButtonKind.None)
                {
                    return IntPtr.Zero;
                }

                (int curX, int curY) = ResolveCurrentInputPointerScreenPos();
                int relX = curX - _currentInputBounds.Left;
                int relY = curY - _currentInputBounds.Top;
                if (IsClientPointInsideInputSurface(relX, relY))
                {
                    EnsureInputMouseLeaveTracking(hwnd);
                    return IntPtr.Zero;
                }

                _hoveredButton = TransportButtonKind.None;

                if (_activeScene is { InteractiveLocked: false, MiniPlayerExpanded: false } unlockedScene)
                {
                    CollapseUnlockedExpandedOnPointerExit(unlockedScene, curX, curY);
                }

                _forceImmediateCursorPoll = true;
                SignalStaWake();
                return IntPtr.Zero;
            }

            case WM_LBUTTONDOWN:
            {
                RecordInputClientPoint(lParam, out _, out _, out _, out _);
                TransportButtonKind hit = HitTestInputPoint(lParam);
                if (hit != TransportButtonKind.None)
                {
                    _hoveredButton = hit;
                    _pressedButton = hit;
                    _hoverMachine.NotifyExpandedInteraction();
                    IntPtr captureTarget = _hwndInput != IntPtr.Zero ? _hwndInput : hwnd;
                    if (captureTarget != IntPtr.Zero)
                    {
                        SetCapture(captureTarget);
                        _buttonCaptureActive = true;
                    }
                    SignalStaWake();
                    return IntPtr.Zero;
                }

                if (IsFloatingDockActive())
                {
                    GetCursorPos(out POINT pt);
                    if (BeginFloatingDragCore(pt.X, pt.Y, captureHwnd: true))
                    {
                        SetCursor(_hCursorSizeAll);
                    }
                }
                return IntPtr.Zero;
            }

            case WM_LBUTTONUP:
            {
                if (_dragCandidateDown)
                {
                    GetCursorPos(out POINT pt);
                    UpdateFloatingDragCore(pt.X, pt.Y);
                    EndFloatingDragCore(releaseHwndCapture: true);
                    _forceImmediateCursorPoll = true;
                    SignalStaWake();
                    return IntPtr.Zero;
                }

                RecordInputClientPoint(lParam, out int clientX, out int clientY, out int screenX, out int screenY);
                TransportButtonKind hit = HitTestInputPoint(lParam);
                TransportButtonKind wasPressed = _pressedButton;
                CancelActiveButtonPressIfAny(releaseHwndCapture: true);

                bool insideInputSurface = hit != TransportButtonKind.None || IsClientPointInsideInputSurface(clientX, clientY);
                _hoveredButton = insideInputSurface ? hit : TransportButtonKind.None;

                if (wasPressed != TransportButtonKind.None && hit == wasPressed)
                {
                    AppCommandKind cmdKind = hit switch
                    {
                        TransportButtonKind.Previous => AppCommandKind.Previous,
                        TransportButtonKind.PlayPause => AppCommandKind.PlayPause,
                        TransportButtonKind.Next => AppCommandKind.Next,
                        _ => AppCommandKind.PlayPause
                    };
                    _onCommand(new AppCommand(cmdKind));
                }

                SyncInputWindowAfterButtonCaptureEnd(hwnd, screenX, screenY, insideInputSurface);
                _forceImmediateCursorPoll = true;
                SignalStaWake();
                return IntPtr.Zero;
            }

            case WM_CAPTURECHANGED:
            {
                if (_dragCandidateDown)
                {
                    // Non-activating MA_NOACTIVATE HWND_Input may lose capture when a fast drag outruns the rect;
                    // if the primary mouse button is still held on live desktop, keep tracking via the 240Hz tick loop!
                    if (_offscreenHeadlessMode || !IsPrimaryMouseButtonPhysicallyDown())
                    {
                        EndFloatingDragCore(releaseHwndCapture: false);
                    }
                    _forceImmediateCursorPoll = true;
                    SignalStaWake();
                }

                if (_pressedButton != TransportButtonKind.None || _buttonCaptureActive)
                {
                    CancelActiveButtonPressIfAny(releaseHwndCapture: true);
                    (int curX, int curY) = ResolveCurrentInputPointerScreenPos();
                    int relX = curX - _currentInputBounds.Left;
                    int relY = curY - _currentInputBounds.Top;
                    bool insideInputSurface = IsClientPointInsideInputSurface(relX, relY);
                    if (!insideInputSurface)
                    {
                        _hoveredButton = TransportButtonKind.None;
                    }
                    SyncInputWindowAfterButtonCaptureEnd(hwnd, curX, curY, insideInputSurface);
                    _forceImmediateCursorPoll = true;
                    SignalStaWake();
                }
                return IntPtr.Zero;
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void EnsureInputMouseLeaveTracking(IntPtr hwnd)
    {
        if (_trackingInputMouseLeave || !_inputWindowShown || hwnd == IntPtr.Zero)
        {
            return;
        }

        var tme = new TRACKMOUSEEVENT
        {
            cbSize = (uint)sizeof(TRACKMOUSEEVENT),
            dwFlags = TME_LEAVE,
            hwndTrack = hwnd,
            dwHoverTime = 0
        };
        TrackMouseEvent(ref tme);
        _trackingInputMouseLeave = true;
    }

    private void RecordInputClientPoint(IntPtr lParam, out int clientX, out int clientY, out int screenX, out int screenY)
    {
        clientX = (short)(lParam.ToInt64() & 0xFFFF);
        clientY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        screenX = _currentInputBounds.Left + clientX;
        screenY = _currentInputBounds.Top + clientY;
        _lastInputMouseScreenX = screenX;
        _lastInputMouseScreenY = screenY;
        _hasLastInputMouseScreen = true;
    }

    private (int ScreenX, int ScreenY) ResolveCurrentInputPointerScreenPos()
    {
        if (_offscreenHeadlessMode && _hasLastInputMouseScreen)
        {
            return (_lastInputMouseScreenX, _lastInputMouseScreenY);
        }

        GetCursorPos(out POINT pt);
        return (pt.X, pt.Y);
    }

    private bool IsClientPointInsideInputSurface(int clientX, int clientY)
    {
        int w = _currentInputBounds.Width;
        int h = _currentInputBounds.Height;
        if (w <= 0 || h <= 0 || clientX < 0 || clientY < 0 || clientX >= w || clientY >= h)
        {
            return false;
        }

        return IsPointInsideRoundedBox(
            clientX + 0.5f,
            clientY + 0.5f,
            w,
            h,
            _currentInputTopRadiusPx,
            _currentInputBottomRadiusPx);
    }

    private void SyncInputWindowAfterButtonCaptureEnd(IntPtr hwnd, int screenX, int screenY, bool insideInputSurface)
    {
        if (insideInputSurface)
        {
            EnsureInputMouseLeaveTracking(hwnd);
            return;
        }

        _trackingInputMouseLeave = false;
        if (_activeScene is { InteractiveLocked: false, MiniPlayerExpanded: false } unlockedScene)
        {
            CollapseUnlockedExpandedOnPointerExit(unlockedScene, screenX, screenY);
        }
    }

    private void CollapseUnlockedExpandedOnPointerExit(OverlayScene unlockedScene, int screenX, int screenY)
    {
        if (_inputWindowShown && _hwndInput != IntPtr.Zero)
        {
            ShowWindow(_hwndInput, SW_HIDE);
            _inputWindowShown = false;
        }
        _logicalInputCaptureActive = false;

        double nowMs = GetNowMsQpc(Stopwatch.GetTimestamp());
        bool shouldEvade = unlockedScene.Settings.Behavior.HoverHide
            && _hasLastDecision
            && _lastDecision.KeepOutBoxScreenPx.Contains(screenX, screenY);
        _hoverMachine.NotifyPointerLeftInputWindow(nowMs, shouldEvade);
        _wasMiniPlayerExpanded = false;
        _latchedExpandedDesiredWidthPx = 0.0;
        _latchedExpandedScaleFactor = 1.0;
    }

    private TransportButtonKind HitTestInputPoint(IntPtr lParam)
    {
        if (_activeScene is null || !_wasMiniPlayerExpanded && !_activeScene.MiniPlayerExpanded && !_activeScene.InteractiveLocked)
        {
            return TransportButtonKind.None;
        }

        int clientX = (short)(lParam.ToInt64() & 0xFFFF);
        int clientY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        int screenX = _currentInputBounds.Left + clientX;
        int screenY = _currentInputBounds.Top + clientY;
        int canvasX = screenX - _currentCanvasBounds.Left;
        int canvasY = screenY - _currentCanvasBounds.Top;

        if (_cachedExpandedLayout is { } cachedExpanded)
        {
            return cachedExpanded.TransportBar.HitTestCanvas(canvasX, canvasY);
        }

        OverlayScene effScene = ApplyEffectiveFloatingOverride(_activeScene, GetNowMsQpc(Stopwatch.GetTimestamp()));
        MonitorDescriptor mon = IslandGeometryMath.ResolveTargetMonitor(effScene.Environment, effScene.Settings.Appearance);
        double latchedDpiRatio = Math.Max(0.25, mon.ScaleFactor) / Math.Max(0.25, _latchedExpandedScaleFactor);
        double latchedWidth = _latchedExpandedDesiredWidthPx > 0.0
            ? _latchedExpandedDesiredWidthPx * latchedDpiRatio
            : Math.Max((_renderer.CurrentMeasuredLine?.EffectiveContentWidthPx ?? 120f) + 12.0, _hoverMachine.SongWideMaxWidthPx);

        IslandLayoutMetrics expanded = IslandGeometryMath.ComputeLayout(
            mon,
            effScene.Settings.Appearance,
            latchedWidth,
            isExpanded: true,
            hasSecondLine: !string.IsNullOrWhiteSpace(_renderer.CurrentMeasuredLine?.SecondaryText),
            compactMode: false,
            driftOffsetPx: _currentTrackDriftPx);

        return expanded.TransportBar.HitTestCanvas(canvasX, canvasY);
    }

    private static void EnsureWindowClassesRegistered()
    {
        lock (s_classRegLock)
        {
            if (s_classesRegistered) return;

            IntPtr hInstance = GetModuleHandleW(null);
            fixed (char* pVisName = VisualClassName)
            fixed (char* pInpName = InputClassName)
            {
                var wcVis = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = &StaticVisualWndProc,
                    hInstance = hInstance,
                    lpszClassName = pVisName
                };
                RegisterClassExW(ref wcVis);

                var wcInp = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = &StaticInputWndProc,
                    hInstance = hInstance,
                    hCursor = IntPtr.Zero, // Dynamic cursor managed in WM_SETCURSOR (IDC_SIZEALL / IDC_HAND / IDC_ARROW)
                    lpszClassName = pInpName
                };
                RegisterClassExW(ref wcInp);
            }

            s_classesRegistered = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static IntPtr StaticVisualWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr userData = GetWindowLongPtrW(hwnd, GWLP_USERDATA);
        if (userData != IntPtr.Zero)
        {
            var host = GCHandle.FromIntPtr(userData).Target as DualHwndOverlayHost;
            if (host is not null && !host._disposed)
            {
                return host.HandleVisualWndProc(hwnd, msg, wParam, lParam);
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static IntPtr StaticInputWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr userData = GetWindowLongPtrW(hwnd, GWLP_USERDATA);
        if (userData != IntPtr.Zero)
        {
            var host = GCHandle.FromIntPtr(userData).Target as DualHwndOverlayHost;
            if (host is not null && !host._disposed)
            {
                return host.HandleInputWndProc(hwnd, msg, wParam, lParam);
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void CleanupOnStaThread()
    {
        CancelActiveDragIfAny();
        CancelActiveButtonPressIfAny(releaseHwndCapture: true);
        _renderer.Dispose();

        if (_hwndInput != IntPtr.Zero)
        {
            SetWindowLongPtrW(_hwndInput, GWLP_USERDATA, IntPtr.Zero);
            DestroyWindow(_hwndInput);
            _hwndInput = IntPtr.Zero;
        }

        if (_hwndVisual != IntPtr.Zero)
        {
            SetWindowLongPtrW(_hwndVisual, GWLP_USERDATA, IntPtr.Zero);
            DestroyWindow(_hwndVisual);
            _hwndVisual = IntPtr.Zero;
        }

        if (_waitableTimer != IntPtr.Zero)
        {
            CloseHandle(_waitableTimer);
            _waitableTimer = IntPtr.Zero;
        }

        if (_dqController != IntPtr.Zero)
        {
            Marshal.Release(_dqController);
            _dqController = IntPtr.Zero;
        }

        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        IntPtr hwnd = _hwndVisual;
        if (hwnd != IntPtr.Zero)
        {
            PostMessageW(hwnd, WM_APP_SHUTDOWN, IntPtr.Zero, IntPtr.Zero);
        }

        Thread? sta = _staThread;
        _staThread = null;

        bool exitedCleanly = sta is null || sta.Join(TimeSpan.FromSeconds(5));
        if (sta is null && _selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }

        if (exitedCleanly)
        {
            _startedGate.Dispose();
        }
    }

    // =========================================================================
    // Win32 P/Invoke Signatures
    // =========================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr dispatcherQueueController);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerW(IntPtr lpTimerAttributes, [MarshalAs(UnmanagedType.Bool)] bool bManualReset, string? lpTimerName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(IntPtr hTimer, ref long pDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelWaitableTimer(IntPtr hTimer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPropW(IntPtr hWnd, string lpString, IntPtr hData);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMsg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref NativeMsg lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint nCount, IntPtr* pHandles, uint dwMilliseconds, uint dwWakeMask, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out void* ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
}
