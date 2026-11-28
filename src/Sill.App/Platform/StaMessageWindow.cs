#nullable enable
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sill.App.Platform;

/// <summary>
/// Zero-visibility Win32 top-level message host on the main STA thread.
/// Receives WM_HOTKEY, Shell_NotifyIconW callbacks, TaskbarCreated (StartAllBack/Explorer restart),
/// and cross-thread STA action marshaling without loading WPF at startup or touching focus.
/// </summary>
public sealed class StaMessageWindow : IDisposable
{
    public const uint WM_NULL = 0x0000;
    public const uint WM_DESTROY = 0x0002;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_QUIT = 0x0012;
    public const uint WM_QUERYENDSESSION = 0x0011;
    public const uint WM_ENDSESSION = 0x0016;
    public const uint WM_SETTINGCHANGE = 0x001A;
    public const uint WM_DISPLAYCHANGE = 0x007E;
    public const uint WM_DPICHANGED = 0x02E0;
    public const uint WM_HOTKEY = 0x0312;
    public const uint WM_THEMECHANGED = 0x031A;
    public const uint WM_APP = 0x8000;
    public const uint WM_TRAYICON = WM_APP + 1;
    public const uint WM_MARSHAL_QUEUE = WM_APP + 2;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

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
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    private readonly int _ownerThreadId;
    private readonly string _className;
    private readonly IntPtr _hInstance;
    private readonly WndProcDelegate _wndProcDelegate; // Rooted against GC
    private readonly uint _taskbarCreatedMsg;
    private readonly ConcurrentQueue<Action> _marshaledActions = new();
    private IntPtr _hwnd;
    private bool _classRegistered;
    private bool _disposed;

    public StaMessageWindow()
    {
        _ownerThreadId = Environment.CurrentManagedThreadId;
        _hInstance = GetModuleHandleW(null);
        _className = $"Sill.StaHost.{Environment.ProcessId}.{Guid.NewGuid():N}";
        _wndProcDelegate = WndProc;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = _hInstance,
            lpszClassName = _className
        };

        ushort atom = RegisterClassExW(ref wc);
        if (atom == 0)
        {
            throw new InvalidOperationException($"RegisterClassExW failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }
        _classRegistered = true;

        _hwnd = CreateWindowExW(
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            _className,
            "SillMessageHost",
            WS_POPUP,
            -32000,
            -32000,
            0,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            _hInstance,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            UnregisterClassW(_className, _hInstance);
            _classRegistered = false;
            throw new InvalidOperationException($"CreateWindowExW for StaMessageWindow failed with Win32 error {err}.");
        }
    }

    public IntPtr Handle => _hwnd;
    public bool IsOnOwnerThread => Environment.CurrentManagedThreadId == _ownerThreadId;

    public event Action<int>? HotkeyPressed;
    public event Action<IntPtr, IntPtr>? TrayMessageReceived;
    public event Action? TaskbarCreated;
    public event Action? DisplayMetricsChanged;
    public event Action? SystemThemeOrSettingChanged;
    public event Action? SessionEnding;

    public bool Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        IntPtr hwnd = _hwnd;
        if (_disposed || hwnd == IntPtr.Zero)
        {
            return false;
        }

        _marshaledActions.Enqueue(action);
        return PostMessageW(hwnd, WM_MARSHAL_QUEUE, IntPtr.Zero, IntPtr.Zero);
    }

    public T Invoke<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (IsOnOwnerThread)
        {
            return func();
        }

        T? result = default;
        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);
        bool posted = Post(() =>
        {
            try
            {
                result = func();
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

        if (!posted)
        {
            throw new ObjectDisposedException(nameof(StaMessageWindow));
        }

        if (!done.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("Timed out marshaling action to STA message window.");
        }
        if (captured is not null)
        {
            throw new InvalidOperationException("Marshaled STA operation failed.", captured);
        }

        return result!;
    }

    public void RequestQuit(int exitCode = 0)
    {
        if (IsOnOwnerThread)
        {
            PostQuitMessage(exitCode);
        }
        else
        {
            Post(() => PostQuitMessage(exitCode));
        }
    }

    public int RunMessageLoop()
    {
        if (!IsOnOwnerThread)
        {
            throw new InvalidOperationException("RunMessageLoop must be called on the STA thread that created StaMessageWindow.");
        }

        while (true)
        {
            int ret = GetMessageW(out MSG msg, IntPtr.Zero, 0, 0);
            if (ret <= 0)
            {
                return ret == 0 ? (int)msg.wParam : 1;
            }

            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_MARSHAL_QUEUE)
        {
            DrainMarshaledActions();
            return IntPtr.Zero;
        }

        if (msg == WM_HOTKEY)
        {
            int hotkeyId = unchecked((int)wParam.ToInt64());
            try { HotkeyPressed?.Invoke(hotkeyId); } catch { }
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            try { TrayMessageReceived?.Invoke(wParam, lParam); } catch { }
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            try { TaskbarCreated?.Invoke(); } catch { }
            return IntPtr.Zero;
        }

        if (msg == WM_DISPLAYCHANGE || msg == WM_DPICHANGED)
        {
            try { DisplayMetricsChanged?.Invoke(); } catch { }
        }

        if (msg == WM_SETTINGCHANGE || msg == WM_THEMECHANGED)
        {
            try { SystemThemeOrSettingChanged?.Invoke(); } catch { }
        }

        if (msg == WM_ENDSESSION && wParam != IntPtr.Zero)
        {
            try { SessionEnding?.Invoke(); } catch { }
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void DrainMarshaledActions()
    {
        while (_marshaledActions.TryDequeue(out Action? action))
        {
            try
            {
                action();
            }
            catch
            {
                // Guard Win32 message pump from unhandled background callback exceptions.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        HotkeyPressed = null;
        TrayMessageReceived = null;
        TaskbarCreated = null;
        DisplayMetricsChanged = null;
        SystemThemeOrSettingChanged = null;
        SessionEnding = null;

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
