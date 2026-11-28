#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Sill.App.Hotkeys;
using Sill.App.Platform;
using Sill.App.Services;
using Sill.Contracts;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.WIC;

namespace Sill.App.Tray;

public enum TrayFlyoutCloseReason
{
    Explicit = 0,
    Deactivated = 1,
    EscapeKey = 2,
    ActionNavigated = 3,
    EnvironmentChanged = 4
}

/// <summary>
/// Pure Win32 <c>WS_POPUP</c> (<c>WS_EX_TOOLWINDOW | WS_EX_TOPMOST</c>) + Direct2D1 Tray Flyout window
/// hosted on <see cref="StaMessageWindow"/>'s STA thread.
/// Retains zero HWND, D2D render target, DirectWrite, or WIC objects once closed.
/// </summary>
public sealed class TrayFlyoutWindow : IDisposable
{
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_TOPMOST = 0x00000008;

    private const int SW_SHOW = 5;

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_ACTIVATE = 0x0006;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_DPICHANGED = 0x02E0;

    private const int WA_INACTIVE = 0;
    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    private const int VK_MBUTTON = 0x04;
    private const int VK_TAB = 0x09;
    private const int VK_RETURN = 0x0D;
    private const int VK_SHIFT = 0x10;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_SPACE = 0x20;
    private const int VK_LEFT = 0x25;
    private const int VK_RIGHT = 0x27;
    private const uint TME_LEAVE = 0x00000002;
    private const uint CS_DBLCLKS = 0x0008;

    private const nuint TimerWheelCommitId = 1;
    private const nuint TimerOutsideClickWatchId = 2;

    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;

    private static readonly IntPtr IDC_ARROW = new(32512);
    private static readonly IntPtr IDC_HAND = new(32649);

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public int rcPaintLeft;
        public int rcPaintTop;
        public int rcPaintRight;
        public int rcPaintBottom;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out StaMessageWindow.POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref StaMessageWindow.POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect lpRect);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(IntPtr hWnd, nuint nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr hWnd, nuint uIDEvent);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    private readonly StaMessageWindow _messageWindow;
    private readonly SceneCoordinator _coordinator;
    private readonly GlobalHotkeyManager _hotkeyManager;
    private readonly Action<TrayFlyoutCloseReason>? _onClosed;

    private readonly IntPtr _hInstance;
    private readonly string _className;
    private readonly WndProcDelegate _wndProcDelegate;
    private readonly uint _dpi;
    private readonly double _dpiScale;
    private readonly int _pixelWidth;
    private readonly int _pixelHeight;

    private IntPtr _hwnd;
    private bool _classRegistered;

    private ID2D1Factory1? _d2dFactory;
    private IDWriteFactory? _dwriteFactory;
    private IWICImagingFactory? _wicFactory;
    private ID2D1HwndRenderTarget? _renderTarget;
    private TrayFlyoutResources? _resources;
    private ID2D1Bitmap? _coverBitmap;
    private string? _cachedCoverHash;

    private TrayFlyoutModel _model;
    private TrayFlyoutHoverState _hover;
    private bool _appliedIsLight;
    private bool _mouseTrackingActive;
    private int? _dragSliderPercent;
    private int? _pendingWheelPercent;
    private System.Threading.Tasks.Task? _lastOpacityCommitTask;
    private Func<AppearanceSettings, AppearanceSettings>? _ownedTransientMutator;
    private int _wheelDeltaAccumulator;
    private bool _wheelCommitTimerArmed;
    private bool _outsideClickTimerArmed;
    private bool _outsideMouseWasDownOnArm;
    private long _floatingActivatedAtTick = -10_000;
    private long _opacityCommitSeq;
    private long _lastTransientPublishQpc;
    private bool _closing;
    private bool _disposed;

    public TrayFlyoutWindow(
        StaMessageWindow messageWindow,
        SceneCoordinator coordinator,
        GlobalHotkeyManager hotkeyManager,
        RectPx boundsPx,
        uint dpi,
        Action<TrayFlyoutCloseReason>? onClosed = null)
    {
        _messageWindow = messageWindow ?? throw new ArgumentNullException(nameof(messageWindow));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _hotkeyManager = hotkeyManager ?? throw new ArgumentNullException(nameof(hotkeyManager));
        _onClosed = onClosed;

        _dpi = dpi > 0 ? dpi : 96u;
        _dpiScale = _dpi / 96.0;
        _pixelWidth = Math.Max(100, boundsPx.Width);
        _pixelHeight = Math.Max(100, boundsPx.Height);

        _model = TrayFlyoutModel.Build(_coordinator.CurrentScene, _hotkeyManager.GetStatuses());
        _appliedIsLight = _model.IsLight;

        _hInstance = GetModuleHandleW(null);
        _className = $"Sill.TrayFlyout.{Environment.ProcessId}.{Guid.NewGuid():N}";
        _wndProcDelegate = WndProc;

        try
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = _hInstance,
                hCursor = LoadCursorW(IntPtr.Zero, IDC_ARROW),
                lpszClassName = _className
            };

            if (RegisterClassExW(ref wc) == 0)
            {
                throw new InvalidOperationException($"RegisterClassExW for TrayFlyoutWindow failed: {Marshal.GetLastWin32Error()}");
            }
            _classRegistered = true;

            _hwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
                _className,
                "SillFlyout",
                WS_POPUP,
                boundsPx.Left,
                boundsPx.Top,
                _pixelWidth,
                _pixelHeight,
                IntPtr.Zero,
                IntPtr.Zero,
                _hInstance,
                IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException($"CreateWindowExW for TrayFlyoutWindow failed: {Marshal.GetLastWin32Error()}");
            }

            ApplyDwmAttributes(_hwnd, _appliedIsLight, includeCornerAndTransitions: true);
            InitializeDirect2D();

            _coordinator.ScenePublished += OnCoordinatorScenePublished;
            _hotkeyManager.StatusChanged += OnHotkeyStatusChanged;
            _messageWindow.TaskbarCreated += OnExternalEnvironmentReset;
            _messageWindow.DisplayMetricsChanged += OnExternalEnvironmentReset;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool IsOpen => !_disposed && !_closing && _hwnd != IntPtr.Zero;

    public void ShowInteractive()
    {
        if (!IsOpen)
        {
            return;
        }

        ShowWindow(_hwnd, SW_SHOW);
        bool activated = SetForegroundWindow(_hwnd) && GetForegroundWindow() == _hwnd;
        if (activated)
        {
            SetFocus(_hwnd);
        }
        else if (!_outsideClickTimerArmed)
        {
            // Fallback light-dismiss watcher when Windows foreground lock blocks SetForegroundWindow
            _outsideMouseWasDownOnArm = IsAnyMouseButtonDown();
            if (SetTimer(_hwnd, TimerOutsideClickWatchId, 50u, IntPtr.Zero) != 0)
            {
                _outsideClickTimerArmed = true;
            }
        }
        InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    public void Close(TrayFlyoutCloseReason reason = TrayFlyoutCloseReason.Explicit)
    {
        if (_closing || _disposed)
        {
            return;
        }

        _closing = true;
        if (_pendingWheelPercent.HasValue)
        {
            int pending = _pendingWheelPercent.Value;
            _pendingWheelPercent = null;
            CommitOpacityPercent(pending);
        }
        else if (_dragSliderPercent.HasValue)
        {
            _dragSliderPercent = null;
            ClearOwnedTransientMutator();
        }

        Dispose();
        try { _onClosed?.Invoke(reason); } catch { }
    }

    private void InitializeDirect2D()
    {
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
        _dwriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();
        _wicFactory = new IWICImagingFactory();

        RecreateRenderTargetAndCover();
    }

    private void RecreateRenderTargetAndCover()
    {
        _coverBitmap?.Dispose();
        _coverBitmap = null;
        _cachedCoverHash = null;
        _resources?.Dispose();
        _resources = null;
        _renderTarget?.Dispose();
        _renderTarget = null;

        if (_d2dFactory is null || _dwriteFactory is null || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var rtProps = new RenderTargetProperties(
            RenderTargetType.Default,
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore),
            _dpi,
            _dpi,
            RenderTargetUsage.None,
            FeatureLevel.Default);

        var hwndProps = new HwndRenderTargetProperties
        {
            Hwnd = _hwnd,
            PixelSize = new SizeI(_pixelWidth, _pixelHeight),
            PresentOptions = PresentOptions.Immediately
        };

        _renderTarget = _d2dFactory.CreateHwndRenderTarget(rtProps, hwndProps);
        _resources = new TrayFlyoutResources(_d2dFactory, _dwriteFactory, _renderTarget, _dpi);
        SyncCoverBitmapIfNeeded(_model.Cover);
    }

    private void SyncCoverBitmapIfNeeded(ArtworkPayload? cover)
    {
        string? nextHash = cover?.IdentityHash;
        if (string.Equals(_cachedCoverHash, nextHash, StringComparison.Ordinal))
        {
            return;
        }

        _coverBitmap?.Dispose();
        _coverBitmap = null;
        _cachedCoverHash = nextHash;

        if (cover is not null && _wicFactory is not null && _renderTarget is not null)
        {
            int coverPx = (int)Math.Ceiling(44.0 * _dpiScale);
            _coverBitmap = TrayFlyoutRenderer.TryDecodeCoverBitmap(_wicFactory, _renderTarget, cover, coverPx, _dpi);
        }
    }

    private static void ApplyDwmAttributes(IntPtr hwnd, bool isLight, bool includeCornerAndTransitions)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        if (includeCornerAndTransitions)
        {
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int disableTrans = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTrans, sizeof(int));
        }

        int dark = isLight ? 0 : 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int borderColorRef = TrayFlyoutPalette.For(isLight).DwmBorderColorRef;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
    }

    private void OnCoordinatorScenePublished(OverlayScene _)
    {
        if (_disposed || _closing)
        {
            return;
        }

        _messageWindow.Post(RefreshModelFromCoordinator);
    }

    private void OnHotkeyStatusChanged(IReadOnlyList<HotkeyBindingStatus> _)
    {
        if (_disposed || _closing)
        {
            return;
        }

        _messageWindow.Post(RefreshModelFromCoordinator);
    }

    private void OnExternalEnvironmentReset()
    {
        if (_disposed || _closing)
        {
            return;
        }

        _messageWindow.Post(() => Close(TrayFlyoutCloseReason.EnvironmentChanged));
    }

    private void RefreshModelFromCoordinator()
    {
        if (!IsOpen)
        {
            return;
        }

        int? activePreview = _dragSliderPercent ?? _pendingWheelPercent;
        _model = TrayFlyoutModel.Build(_coordinator.CurrentScene, _hotkeyManager.GetStatuses(), activePreview);
        if (_model.IsLight != _appliedIsLight)
        {
            _appliedIsLight = _model.IsLight;
            ApplyDwmAttributes(_hwnd, _appliedIsLight, includeCornerAndTransitions: false);
        }

        SyncCoverBitmapIfNeeded(_model.Cover);
        InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_disposed)
        {
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        try
        {
            return WndProcCore(hWnd, msg, wParam, lParam);
        }
        catch
        {
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private IntPtr WndProcCore(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return new IntPtr(1);

            case WM_PAINT:
            {
                BeginPaint(hWnd, out PAINTSTRUCT ps);
                try
                {
                    RenderFrame();
                }
                finally
                {
                    EndPaint(hWnd, ref ps);
                }
                return IntPtr.Zero;
            }

            case WM_SETCURSOR:
            {
                bool interactive = _hover.Hovered != TrayFlyoutHitTarget.None || _hover.IsDraggingSlider;
                SetCursor(LoadCursorW(IntPtr.Zero, interactive ? IDC_HAND : IDC_ARROW));
                return new IntPtr(1);
            }

            case WM_ACTIVATE:
            {
                int state = unchecked((int)(wParam.ToInt64() & 0xFFFF));
                if (state == WA_INACTIVE && !_closing)
                {
                    _messageWindow.Post(() => Close(TrayFlyoutCloseReason.Deactivated));
                    return IntPtr.Zero;
                }
                break;
            }

            case WM_TIMER:
            {
                nuint timerId = (nuint)wParam.ToInt64();
                if (timerId == TimerWheelCommitId)
                {
                    DisarmWheelCommitTimer();
                    if (_pendingWheelPercent.HasValue)
                    {
                        int finalPct = _pendingWheelPercent.Value;
                        _pendingWheelPercent = null;
                        CommitOpacityPercent(finalPct);
                    }
                    return IntPtr.Zero;
                }
                if (timerId == TimerOutsideClickWatchId)
                {
                    CheckOutsideClickFallback();
                    return IntPtr.Zero;
                }
                break;
            }

            case WM_KEYDOWN:
            {
                int vk = unchecked((int)wParam.ToInt64());
                if (vk == VK_ESCAPE)
                {
                    if (_hover.IsDraggingSlider)
                    {
                        _hover = _hover with { IsDraggingSlider = false, Pressed = TrayFlyoutHitTarget.None };
                        _dragSliderPercent = null;
                        ReleaseCapture();
                        ClearOwnedTransientMutator();
                        RefreshModelFromCoordinator();
                    }
                    else
                    {
                        _messageWindow.Post(() => Close(TrayFlyoutCloseReason.EscapeKey));
                    }
                    return IntPtr.Zero;
                }

                if (!_hover.IsDraggingSlider)
                {
                    if (vk == VK_TAB)
                    {
                        bool shiftHeld = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
                        TrayFlyoutHitTarget nextFocus = TrayFlyoutLayout.StepKeyboardTarget(
                            _hover.Hovered,
                            reverse: shiftHeld,
                            _model.ShowResetFloatingButton,
                            _model.HasActiveSession);
                        _hover = _hover with { Hovered = nextFocus, Pressed = TrayFlyoutHitTarget.None };
                        InvalidateRect(hWnd, IntPtr.Zero, false);
                        return IntPtr.Zero;
                    }

                    if ((vk == VK_LEFT || vk == VK_RIGHT) && _hover.Hovered == TrayFlyoutHitTarget.OpacitySlider)
                    {
                        DisarmWheelCommitTimer();
                        int basePct = _pendingWheelPercent ?? _model.GlassOpacityPercent;
                        int delta = vk == VK_LEFT ? -5 : 5;
                        CommitOpacityPercent(Math.Clamp(basePct + delta, 0, 100));
                        return IntPtr.Zero;
                    }

                    if (vk == VK_RETURN || vk == VK_SPACE)
                    {
                        if (_hover.Hovered == TrayFlyoutHitTarget.OpacitySlider)
                        {
                            return IntPtr.Zero;
                        }
                        if (_hover.Hovered != TrayFlyoutHitTarget.None)
                        {
                            ExecuteHitAction(_hover.Hovered);
                            return IntPtr.Zero;
                        }
                        if (vk == VK_SPACE && _model.HasActiveSession)
                        {
                            _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.PlayPause));
                            return IntPtr.Zero;
                        }
                    }
                }
                break;
            }

            case WM_DISPLAYCHANGE:
            case WM_DPICHANGED:
                _messageWindow.Post(() => Close(TrayFlyoutCloseReason.EnvironmentChanged));
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
            {
                EnsureMouseLeaveTracking(hWnd);
                (float xDip, float yDip) = UnpackDipPoint(lParam);
                if (_hover.IsDraggingSlider)
                {
                    bool shiftHeld = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
                    int pct = TrayFlyoutLayout.SliderXToPercent(xDip, allowMagneticSnap: !shiftHeld);
                    UpdateSliderDragLive(pct);
                }
                else
                {
                    TrayFlyoutHitTarget hit = TrayFlyoutLayout.HitTest(xDip, yDip, _model.ShowResetFloatingButton);
                    if (_hover.Hovered != hit)
                    {
                        _hover = _hover with { Hovered = hit };
                        InvalidateRect(hWnd, IntPtr.Zero, false);
                    }
                }
                return IntPtr.Zero;
            }

            case WM_MOUSELEAVE:
            {
                _mouseTrackingActive = false;
                if (!_hover.IsDraggingSlider && (_hover.Hovered != TrayFlyoutHitTarget.None || _hover.Pressed != TrayFlyoutHitTarget.None))
                {
                    _hover = new TrayFlyoutHoverState();
                    InvalidateRect(hWnd, IntPtr.Zero, false);
                }
                return IntPtr.Zero;
            }

            case WM_LBUTTONDBLCLK:
            {
                (float xDip, float yDip) = UnpackDipPoint(lParam);
                TrayFlyoutHitTarget hit = TrayFlyoutLayout.HitTest(xDip, yDip, _model.ShowResetFloatingButton);
                if (hit == TrayFlyoutHitTarget.OpacitySlider)
                {
                    DisarmWheelCommitTimer();
                    _pendingWheelPercent = null;
                    CommitOpacityPercent(AppearanceSettings.DefaultGlassOpacityPercent);
                    return IntPtr.Zero;
                }
                // Guard against double-clicking 灵动药丸 accidentally pressing the newly revealed 重置位置 button!
                if (hit == TrayFlyoutHitTarget.ResetFloatingPosition)
                {
                    _hover = _hover with { Pressed = TrayFlyoutHitTarget.None };
                    return IntPtr.Zero;
                }
                goto case WM_LBUTTONDOWN;
            }

            case WM_LBUTTONDOWN:
            {
                (float xDip, float yDip) = UnpackDipPoint(lParam);
                TrayFlyoutHitTarget hit = TrayFlyoutLayout.HitTest(xDip, yDip, _model.ShowResetFloatingButton);
                if (hit == TrayFlyoutHitTarget.OpacitySlider)
                {
                    DisarmWheelCommitTimer();
                    _pendingWheelPercent = null;
                    SetCapture(hWnd);
                    bool shiftHeld = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
                    int pct = TrayFlyoutLayout.SliderXToPercent(xDip, allowMagneticSnap: !shiftHeld);
                    _hover = new TrayFlyoutHoverState(Hovered: TrayFlyoutHitTarget.OpacitySlider, Pressed: TrayFlyoutHitTarget.OpacitySlider, IsDraggingSlider: true);
                    UpdateSliderDragLive(pct, forceImmediate: true);
                }
                else if (hit != TrayFlyoutHitTarget.None)
                {
                    _hover = _hover with { Hovered = hit, Pressed = hit };
                    InvalidateRect(hWnd, IntPtr.Zero, false);
                }
                return IntPtr.Zero;
            }

            case WM_LBUTTONUP:
            {
                if (_hover.IsDraggingSlider)
                {
                    int finalPct = _dragSliderPercent ?? _model.GlassOpacityPercent;
                    _hover = _hover with { IsDraggingSlider = false, Pressed = TrayFlyoutHitTarget.None };
                    ReleaseCapture();
                    CommitOpacityPercent(finalPct);
                    return IntPtr.Zero;
                }

                (float xDip, float yDip) = UnpackDipPoint(lParam);
                TrayFlyoutHitTarget upHit = TrayFlyoutLayout.HitTest(xDip, yDip, _model.ShowResetFloatingButton);
                TrayFlyoutHitTarget pressed = _hover.Pressed;
                _hover = _hover with { Hovered = upHit, Pressed = TrayFlyoutHitTarget.None };
                InvalidateRect(hWnd, IntPtr.Zero, false);

                if (pressed != TrayFlyoutHitTarget.None && pressed == upHit)
                {
                    ExecuteHitAction(upHit);
                }
                return IntPtr.Zero;
            }

            case WM_CAPTURECHANGED:
            {
                if (_hover.IsDraggingSlider)
                {
                    int finalPct = _dragSliderPercent ?? _model.GlassOpacityPercent;
                    _hover = _hover with { IsDraggingSlider = false, Pressed = TrayFlyoutHitTarget.None };
                    CommitOpacityPercent(finalPct);
                }
                return IntPtr.Zero;
            }

            case WM_MOUSEWHEEL:
            {
                // WM_MOUSEWHEEL lParam is in screen coordinates; only adjust opacity when hovering OpacityRowRect!
                long raw = lParam.ToInt64();
                var pt = new StaMessageWindow.POINT
                {
                    X = unchecked((short)(raw & 0xFFFF)),
                    Y = unchecked((short)((raw >> 16) & 0xFFFF))
                };
                if (!ScreenToClient(hWnd, ref pt))
                {
                    return IntPtr.Zero;
                }

                float xDip = (float)(pt.X / _dpiScale);
                float yDip = (float)(pt.Y / _dpiScale);
                if (_hover.IsDraggingSlider || !TrayFlyoutLayout.IsPointInOpacityRow(xDip, yDip))
                {
                    return IntPtr.Zero;
                }

                int wheelDelta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                if (wheelDelta != 0)
                {
                    _wheelDeltaAccumulator += wheelDelta;
                    int halfNotches = _wheelDeltaAccumulator / 60; // 120 = ±2% per mouse notch; 60 = ±1% on precision touchpads
                    if (halfNotches != 0)
                    {
                        _wheelDeltaAccumulator -= halfNotches * 60;
                        int basePct = _pendingWheelPercent ?? _dragSliderPercent ?? _model.GlassOpacityPercent;
                        int nextPct = Math.Clamp(basePct + halfNotches, 0, 100);
                        _pendingWheelPercent = nextPct;
                        _model = _model with
                        {
                            GlassOpacityPercent = nextPct,
                            GlassOpacityReadout = TrayFlyoutModel.FormatOpacityReadout(nextPct)
                        };
                        InvalidateRect(hWnd, IntPtr.Zero, false);

                        InstallTransientOpacityMutator(nextPct);

                        SetTimer(hWnd, TimerWheelCommitId, 220u, IntPtr.Zero);
                        _wheelCommitTimerArmed = true;
                    }
                }
                return IntPtr.Zero;
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void CheckOutsideClickFallback()
    {
        if (!IsOpen)
        {
            return;
        }

        if (GetForegroundWindow() == _hwnd)
        {
            DisarmOutsideClickTimer();
            return;
        }

        bool downNow = IsAnyMouseButtonDown();
        if (_outsideMouseWasDownOnArm)
        {
            if (!downNow)
            {
                _outsideMouseWasDownOnArm = false;
            }
            return;
        }

        if (downNow && GetCursorPos(out StaMessageWindow.POINT pt) && GetWindowRect(_hwnd, out Win32Rect rc))
        {
            bool inside = pt.X >= rc.Left && pt.X <= rc.Right && pt.Y >= rc.Top && pt.Y <= rc.Bottom;
            if (!inside)
            {
                Close(TrayFlyoutCloseReason.Deactivated);
            }
        }
    }

    private static bool IsAnyMouseButtonDown() =>
        (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 ||
        (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0 ||
        (GetAsyncKeyState(VK_MBUTTON) & 0x8000) != 0;

    private void DisarmWheelCommitTimer()
    {
        if (_wheelCommitTimerArmed && _hwnd != IntPtr.Zero)
        {
            KillTimer(_hwnd, TimerWheelCommitId);
        }
        _wheelCommitTimerArmed = false;
    }

    private void DisarmOutsideClickTimer()
    {
        if (_outsideClickTimerArmed && _hwnd != IntPtr.Zero)
        {
            KillTimer(_hwnd, TimerOutsideClickWatchId);
        }
        _outsideClickTimerArmed = false;
    }

    private Func<AppearanceSettings, AppearanceSettings> InstallTransientOpacityMutator(int pct)
    {
        int captured = Math.Clamp(pct, 0, 100);
        Func<AppearanceSettings, AppearanceSettings> mutator = a => a with
        {
            GlassTintArgb = SillTheme.WithGlassOpacityPercent(a.GlassTintArgb, captured)
        };
        _ownedTransientMutator = mutator;
        _coordinator.SetTransientAppearance(mutator);
        return mutator;
    }

    private void ClearOwnedTransientMutator()
    {
        Func<AppearanceSettings, AppearanceSettings>? owned = _ownedTransientMutator;
        _ownedTransientMutator = null;
        if (owned is not null)
        {
            _coordinator.ClearTransientAppearanceIfCurrent(owned);
        }
    }

    private void UpdateSliderDragLive(int pct, bool forceImmediate = false)
    {
        if (_dragSliderPercent == pct && !forceImmediate)
        {
            return;
        }

        _dragSliderPercent = pct;
        _model = _model with
        {
            GlassOpacityPercent = pct,
            GlassOpacityReadout = TrayFlyoutModel.FormatOpacityReadout(pct)
        };
        if (_hwnd != IntPtr.Zero)
        {
            InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        long nowQpc = Stopwatch.GetTimestamp();
        double dtMs = (nowQpc - _lastTransientPublishQpc) * 1000.0 / Stopwatch.Frequency;
        if (forceImmediate || dtMs >= 8.0) // <= 120Hz in-memory preview throttle, zero disk fsync!
        {
            _lastTransientPublishQpc = nowQpc;
            InstallTransientOpacityMutator(pct);
        }
    }

    private void CommitOpacityPercent(int finalPercent)
    {
        int clamped = Math.Clamp(finalPercent, 0, 100);
        _dragSliderPercent = null;
        _pendingWheelPercent = null;
        _model = _model with
        {
            GlassOpacityPercent = clamped,
            GlassOpacityReadout = TrayFlyoutModel.FormatOpacityReadout(clamped)
        };
        if (_hwnd != IntPtr.Zero && !_closing && !_disposed)
        {
            InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        // Keep owner-scoped transient preview pinned at clamped value while async commit writes to disk
        Func<AppearanceSettings, AppearanceSettings> pinnedMutator = InstallTransientOpacityMutator(clamped);

        long commitSeq = Interlocked.Increment(ref _opacityCommitSeq);
        _lastOpacityCommitTask = CommitOpacityAndClearTransientAsync(clamped, commitSeq, pinnedMutator);
    }

    private async System.Threading.Tasks.Task CommitOpacityAndClearTransientAsync(
        int clamped,
        long commitSeq,
        Func<AppearanceSettings, AppearanceSettings> pinnedMutator)
    {
        try
        {
            await _coordinator.UpdateSettingsAsync(s => s with
            {
                Appearance = s.Appearance with
                {
                    GlassTintArgb = SillTheme.WithGlassOpacityPercent(s.Appearance.GlassTintArgb, clamped)
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            // Marshal back to StaMessageWindow thread and verify commit generation + exact owned mutator reference!
            if (commitSeq == Volatile.Read(ref _opacityCommitSeq))
            {
                try
                {
                    _messageWindow.Post(() =>
                    {
                        if (commitSeq == Volatile.Read(ref _opacityCommitSeq) &&
                            _dragSliderPercent is null &&
                            _pendingWheelPercent is null)
                        {
                            if (ReferenceEquals(_ownedTransientMutator, pinnedMutator))
                            {
                                _ownedTransientMutator = null;
                            }
                            _coordinator.ClearTransientAppearanceIfCurrent(pinnedMutator);
                        }
                    });
                }
                catch
                {
                    _coordinator.ClearTransientAppearanceIfCurrent(pinnedMutator);
                }
            }
        }
    }

    private void ExecuteHitAction(TrayFlyoutHitTarget hit)
    {
        switch (hit)
        {
            case TrayFlyoutHitTarget.VisibilityToggle:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ToggleVisible));
                break;

            case TrayFlyoutHitTarget.ThemeSystem:
                _ = _coordinator.UpdateSettingsAsync(s => s with { Appearance = s.Appearance with { Theme = ThemeMode.System } });
                break;

            case TrayFlyoutHitTarget.ThemeLight:
                _ = _coordinator.UpdateSettingsAsync(s => s with { Appearance = s.Appearance with { Theme = ThemeMode.Light } });
                break;

            case TrayFlyoutHitTarget.ThemeDark:
                _ = _coordinator.UpdateSettingsAsync(s => s with { Appearance = s.Appearance with { Theme = ThemeMode.Dark } });
                break;

            case TrayFlyoutHitTarget.NowPlayingSearch:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenLyricSearch));
                Close(TrayFlyoutCloseReason.ActionNavigated);
                break;

            case TrayFlyoutHitTarget.TransportPrevious:
                if (_model.HasActiveSession)
                {
                    _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Previous));
                }
                break;

            case TrayFlyoutHitTarget.TransportPlayPause:
                if (_model.HasActiveSession)
                {
                    _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.PlayPause));
                }
                break;

            case TrayFlyoutHitTarget.TransportNext:
                if (_model.HasActiveSession)
                {
                    _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Next));
                }
                break;

            case TrayFlyoutHitTarget.DockBottom:
                _ = _coordinator.UpdateSettingsAsync(s => s with { Appearance = s.Appearance with { DockMode = IslandDockMode.Bottom } });
                break;

            case TrayFlyoutHitTarget.DockTop:
                _ = _coordinator.UpdateSettingsAsync(s => s with { Appearance = s.Appearance with { DockMode = IslandDockMode.Top } });
                break;

            case TrayFlyoutHitTarget.DockFloating:
                if (_model.DockMode != IslandDockMode.Floating)
                {
                    _floatingActivatedAtTick = Environment.TickCount64;
                }
                _ = _coordinator.UpdateSettingsAsync(s => s with { Appearance = s.Appearance with { DockMode = IslandDockMode.Floating } });
                break;

            case TrayFlyoutHitTarget.ResetFloatingPosition:
                if (Environment.TickCount64 - _floatingActivatedAtTick < 500)
                {
                    break;
                }
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ResetFloatingPosition));
                break;

            case TrayFlyoutHitTarget.ChipTwoLineTranslation:
                _ = _coordinator.UpdateSettingsAsync(s =>
                {
                    bool currentlyActive = s.Appearance.TwoLines && !s.Appearance.HideTranslation && s.Appearance.Secondary == SecondLineMode.Translation;
                    if (currentlyActive)
                    {
                        return s with { Appearance = s.Appearance with { TwoLines = false, Secondary = SecondLineMode.None } };
                    }
                    return s with
                    {
                        Appearance = s.Appearance with
                        {
                            TwoLines = true,
                            HideTranslation = false,
                            Secondary = SecondLineMode.Translation
                        }
                    };
                });
                break;

            case TrayFlyoutHitTarget.ChipGlassBlur:
                _ = _coordinator.UpdateSettingsAsync(s => s with
                {
                    Appearance = s.Appearance with { GlassBlurEnabled = !s.Appearance.GlassBlurEnabled }
                });
                break;

            case TrayFlyoutHitTarget.ChipRefreshLyrics:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.RefreshLyrics));
                break;

            case TrayFlyoutHitTarget.OffsetMinus100:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetMinus100));
                break;

            case TrayFlyoutHitTarget.OffsetReset:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetReset));
                break;

            case TrayFlyoutHitTarget.OffsetPlus100:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus100));
                break;

            case TrayFlyoutHitTarget.FooterOpenSettings:
                _ = _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OpenSettings));
                Close(TrayFlyoutCloseReason.ActionNavigated);
                break;

            case TrayFlyoutHitTarget.FooterQuit:
            {
                int? pendingWheelBeforeQuit = _pendingWheelPercent;
                _pendingWheelPercent = null;
                System.Threading.Tasks.Task? inFlightCommit = _lastOpacityCommitTask;
                Close(TrayFlyoutCloseReason.ActionNavigated);
                _ = FlushPendingOpacityThenQuitAsync(pendingWheelBeforeQuit, _lastOpacityCommitTask ?? inFlightCommit);
                break;
            }
        }
    }

    private async System.Threading.Tasks.Task FlushPendingOpacityThenQuitAsync(
        int? pendingWheelPercent,
        System.Threading.Tasks.Task? inFlightCommit)
    {
        if (inFlightCommit is not null)
        {
            try
            {
                await inFlightCommit.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (pendingWheelPercent is int pct)
        {
            int clamped = Math.Clamp(pct, 0, 100);
            try
            {
                await _coordinator.UpdateSettingsAsync(s => s with
                {
                    Appearance = s.Appearance with
                    {
                        GlassTintArgb = SillTheme.WithGlassOpacityPercent(s.Appearance.GlassTintArgb, clamped)
                    }
                }).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await _coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Quit)).ConfigureAwait(false);
    }

    private void RenderFrame()
    {
        if (_d2dFactory is null || _dwriteFactory is null)
        {
            return;
        }

        if (_renderTarget is null || _resources is null)
        {
            RecreateRenderTargetAndCover();
            if (_renderTarget is null || _resources is null) return;
        }

        _renderTarget.BeginDraw();
        TrayFlyoutRenderer.DrawWithCachedResources(
            _d2dFactory,
            _dwriteFactory,
            _renderTarget,
            _resources,
            _model,
            _hover,
            _coverBitmap,
            (float)_dpiScale);
        SharpGen.Runtime.Result hr = _renderTarget.EndDraw();
        if (hr.Failure)
        {
            // D2DERR_RECREATE_TARGET (0x8899000C) recovery + immediate repaint scheduling
            try
            {
                RecreateRenderTargetAndCover();
                if (_hwnd != IntPtr.Zero && !_disposed && !_closing)
                {
                    InvalidateRect(_hwnd, IntPtr.Zero, false);
                }
            }
            catch
            {
            }
        }
    }

    private void EnsureMouseLeaveTracking(IntPtr hwnd)
    {
        if (_mouseTrackingActive)
        {
            return;
        }

        var tme = new TRACKMOUSEEVENT
        {
            cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
            dwFlags = TME_LEAVE,
            hwndTrack = hwnd,
            dwHoverTime = 0
        };
        if (TrackMouseEvent(ref tme))
        {
            _mouseTrackingActive = true;
        }
    }

    private (float XDip, float YDip) UnpackDipPoint(IntPtr lParam)
    {
        long raw = lParam.ToInt64();
        int pxX = unchecked((short)(raw & 0xFFFF));
        int pxY = unchecked((short)((raw >> 16) & 0xFFFF));
        return ((float)(pxX / _dpiScale), (float)(pxY / _dpiScale));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _closing = true;

        _coordinator.ScenePublished -= OnCoordinatorScenePublished;
        _hotkeyManager.StatusChanged -= OnHotkeyStatusChanged;
        _messageWindow.TaskbarCreated -= OnExternalEnvironmentReset;
        _messageWindow.DisplayMetricsChanged -= OnExternalEnvironmentReset;

        DisarmWheelCommitTimer();
        DisarmOutsideClickTimer();

        if (_dragSliderPercent.HasValue || _pendingWheelPercent.HasValue)
        {
            _dragSliderPercent = null;
            _pendingWheelPercent = null;
            try { ClearOwnedTransientMutator(); } catch { }
        }

        _coverBitmap?.Dispose();
        _coverBitmap = null;
        _resources?.Dispose();
        _resources = null;
        _renderTarget?.Dispose();
        _renderTarget = null;
        _wicFactory?.Dispose();
        _wicFactory = null;
        _dwriteFactory?.Dispose();
        _dwriteFactory = null;
        _d2dFactory?.Dispose();
        _d2dFactory = null;

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_classRegistered)
        {
            UnregisterClassW(_className, _hInstance);
            _classRegistered = false;
        }

        GC.KeepAlive(_wndProcDelegate);
    }
}
