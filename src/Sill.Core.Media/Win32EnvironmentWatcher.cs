#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Sill.Contracts;

namespace Sill.Core.Media;

/// <summary>
/// Win32 per-monitor DPI &amp; bounds watcher, display power / session lock listener, and StartAllBack-safe
/// foreground fullscreen detector running on a dedicated unshown STA message window thread.
/// </summary>
public sealed class Win32EnvironmentWatcher : IEnvironmentWatcher
{
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_POWERBROADCAST = 0x0218;
    private const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint WM_THEMECHANGED = 0x031A;
    private const uint WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;
    private const uint WM_APP_REEVALUATE = 0x8001;
    private const uint WM_APP_SHUTDOWN = 0x8002;

    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private const int WTS_SESSION_LOCK = 0x7;
    private const int WTS_SESSION_UNLOCK = 0x8;
    private const int NOTIFY_FOR_THIS_SESSION = 0;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int DWMWA_CLOAKED = 14;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint MONITORINFOF_PRIMARY = 1;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const nuint COALESCE_TIMER_ID = 1;
    private const nuint THEME_RECHECK_TIMER_ID = 2;

    private static readonly Guid GUID_CONSOLE_DISPLAY_STATE = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private readonly object _stateLock = new();
    private readonly uint _currentPid = (uint)Environment.ProcessId;
    private readonly ManualResetEventSlim _startedSignal = new(false);

    private EnvironmentSnapshot _current = EnvironmentSnapshot.Default;
    private long _revision;
    private string? _requestedMonitorId;
    private bool _displayOn = true;
    private bool _sessionLocked;

    private Thread? _staThread;
    private nint _messageHwnd;
    private bool _started;
    private volatile bool _disposed;

    // Root delegates for the full lifetime of the STA message loop to prevent GC collection!
    private WndProcDelegate? _wndProcDelegate;
    private WinEventDelegate? _winEventDelegate;

    public Win32EnvironmentWatcher()
    {
        // Populate synchronous real monitor baseline immediately even before Start() is called
        RefreshSnapshotInternal(emitEvent: false);
    }

    public EnvironmentSnapshot Current
    {
        get
        {
            lock (_stateLock)
            {
                return _current;
            }
        }
    }

    public event Action<EnvironmentSnapshot>? Changed;

    public void Start(string? targetMonitorId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateLock)
        {
            _requestedMonitorId = targetMonitorId;
            if (_started)
            {
                PostReevaluate();
                return;
            }

            _started = true;
        }

        RefreshSnapshotInternal(emitEvent: true);

        _staThread = new Thread(RunMessagePump)
        {
            Name = "Sill.EnvironmentWatcher",
            IsBackground = true
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
        _startedSignal.Wait(millisecondsTimeout: 1000);
    }

    public void SelectMonitor(string? targetMonitorId)
    {
        if (_disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            _requestedMonitorId = targetMonitorId;
        }

        if (_messageHwnd != 0)
        {
            PostReevaluate();
        }
        else
        {
            RefreshSnapshotInternal(emitEvent: true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        nint hwnd = Interlocked.Exchange(ref _messageHwnd, 0);
        if (hwnd != 0)
        {
            PostMessageW(hwnd, WM_APP_SHUTDOWN, 0, 0);
        }

        if (_staThread is not null && Thread.CurrentThread != _staThread)
        {
            _staThread.Join(millisecondsTimeout: 500);
        }

        _startedSignal.Dispose();
    }

    private void PostReevaluate()
    {
        nint hwnd = Volatile.Read(ref _messageHwnd);
        if (hwnd != 0)
        {
            PostMessageW(hwnd, WM_APP_REEVALUATE, 0, 0);
        }
    }

    private void RunMessagePump()
    {
        string className = $"Sill.EnvWatcher.{Guid.NewGuid():N}";
        nint hInstance = GetModuleHandleW(null);
        _wndProcDelegate = WndProc;
        _winEventDelegate = OnWinEvent;

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hInstance,
            lpszClassName = className
        };

        ushort atom = RegisterClassExW(ref wc);
        nint hwnd = 0;
        nint powerHandle = 0;
        nint hookForeground = 0;
        nint hookMinimize = 0;
        nint hookLocation = 0;
        bool wtsRegistered = false;

        try
        {
            // Unshown top-level tool window (parent = 0, ShowWindow NEVER called) so broadcast WM_DISPLAYCHANGE,
            // WM_SETTINGCHANGE, WM_WTSSESSION_CHANGE, and WM_POWERBROADCAST all arrive reliably with zero UI footprint!
            hwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                className,
                "SillEnvSink",
                WS_POPUP,
                0, 0, 0, 0,
                0, 0, hInstance, 0);

            Volatile.Write(ref _messageHwnd, hwnd);

            if (hwnd != 0)
            {
                Guid displayGuid = GUID_CONSOLE_DISPLAY_STATE;
                powerHandle = RegisterPowerSettingNotification(hwnd, ref displayGuid, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */);
                wtsRegistered = WTSRegisterSessionNotification(hwnd, NOTIFY_FOR_THIS_SESSION);

                uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
                hookForeground = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _winEventDelegate, 0, 0, flags);
                hookMinimize = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, 0, _winEventDelegate, 0, 0, flags);
                hookLocation = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, 0, _winEventDelegate, 0, 0, flags);
            }

            _startedSignal.Set();

            if (hwnd == 0)
            {
                return;
            }

            while (!_disposed && GetMessageW(out MSG msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch
        {
            _startedSignal.Set();
        }
        finally
        {
            Volatile.Write(ref _messageHwnd, 0);

            if (hookLocation != 0) UnhookWinEvent(hookLocation);
            if (hookMinimize != 0) UnhookWinEvent(hookMinimize);
            if (hookForeground != 0) UnhookWinEvent(hookForeground);
            if (wtsRegistered && hwnd != 0) WTSUnRegisterSessionNotification(hwnd);
            if (powerHandle != 0) UnregisterPowerSettingNotification(powerHandle);
            if (hwnd != 0) DestroyWindow(hwnd);
            if (atom != 0) UnregisterClassW(className, hInstance);
        }
    }

    private void OnWinEvent(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed)
        {
            return;
        }

        // Ignore non-window or child-item events immediately; only care about top-level OBJID_WINDOW (0) with CHILDID_SELF (0)
        if (idObject != 0 || idChild != 0)
        {
            return;
        }

        if (eventType == EVENT_OBJECT_LOCATIONCHANGE)
        {
            nint fg = GetForegroundWindow();
            if (hwnd == 0 || hwnd != fg)
            {
                return;
            }

            // Coalesce rapid window drag/resize events via a 60ms one-shot timer on the message window
            nint sink = Volatile.Read(ref _messageHwnd);
            if (sink != 0)
            {
                SetTimer(sink, COALESCE_TIMER_ID, 60, 0);
            }

            return;
        }

        RefreshSnapshotInternal(emitEvent: true);
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_APP_SHUTDOWN:
                KillTimer(hwnd, COALESCE_TIMER_ID);
                KillTimer(hwnd, THEME_RECHECK_TIMER_ID);
                PostQuitMessage(0);
                return 0;

            case WM_APP_REEVALUATE:
                RefreshSnapshotInternal(emitEvent: true);
                return 0;

            case WM_TIMER:
            {
                nuint timerId = (nuint)wParam;
                if (timerId is COALESCE_TIMER_ID or THEME_RECHECK_TIMER_ID)
                {
                    KillTimer(hwnd, timerId);
                    RefreshSnapshotInternal(emitEvent: true);
                    return 0;
                }
                break;
            }

            case WM_SETTINGCHANGE:
            {
                if (lParam != 0 && IsThemeSettingChange(Marshal.PtrToStringUni(lParam)))
                {
                    // Schedule a short follow-up poll so late Personalize registry flushes are never missed
                    SetTimer(hwnd, THEME_RECHECK_TIMER_ID, 250, 0);
                }
                RefreshSnapshotInternal(emitEvent: true);
                break;
            }

            case WM_DISPLAYCHANGE:
            case WM_DPICHANGED:
            case WM_THEMECHANGED:
            case WM_DWMCOLORIZATIONCOLORCHANGED:
                RefreshSnapshotInternal(emitEvent: true);
                break;

            case WM_WTSSESSION_CHANGE:
            {
                int code = (int)wParam;
                if (code == WTS_SESSION_LOCK)
                {
                    _sessionLocked = true;
                    RefreshSnapshotInternal(emitEvent: true);
                }
                else if (code == WTS_SESSION_UNLOCK)
                {
                    _sessionLocked = false;
                    RefreshSnapshotInternal(emitEvent: true);
                }
                break;
            }

            case WM_POWERBROADCAST:
            {
                if ((int)wParam == PBT_POWERSETTINGCHANGE && lParam != 0)
                {
                    POWERBROADCAST_SETTING header = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                    if (header.PowerSetting == GUID_CONSOLE_DISPLAY_STATE && header.DataLength >= 1)
                    {
                        byte state = Marshal.ReadByte(lParam, Marshal.OffsetOf<POWERBROADCAST_SETTING>(nameof(POWERBROADCAST_SETTING.Data)).ToInt32());
                        // 0 = Off, 1 = On, 2 = Dimmed
                        _displayOn = state != 0;
                        RefreshSnapshotInternal(emitEvent: true);
                    }
                }
                break;
            }
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void RefreshSnapshotInternal(bool emitEvent)
    {
        IReadOnlyList<MonitorDescriptor> monitors = QueryMonitors();
        string? requestedId;
        lock (_stateLock)
        {
            requestedId = _requestedMonitorId;
        }

        MonitorDescriptor? targetMonitor = ResolveTargetMonitor(monitors, requestedId);
        ForegroundWindowObservation fgObs = ObserveForegroundWindow(monitors);
        ShellNotificationState shellState = QueryShellNotificationState();

        bool isFullscreen = FullscreenClassifier.IsTargetMonitorFullscreen(
            in fgObs,
            targetMonitor,
            _currentPid,
            shellState);

        string? foregroundAppId = !string.IsNullOrWhiteSpace(fgObs.ProcessName)
            ? fgObs.ProcessName
            : (!string.IsNullOrWhiteSpace(fgObs.ClassName) ? fgObs.ClassName : null);

        PersonalizeFlags personalize = QueryPersonalizeFlags();

        Action<EnvironmentSnapshot>? handler = null;
        EnvironmentSnapshot? published = null;

        lock (_stateLock)
        {
            if (!IsSnapshotEquivalent(
                    _current,
                    monitors,
                    targetMonitor,
                    foregroundAppId,
                    isFullscreen,
                    _displayOn,
                    _sessionLocked,
                    personalize))
            {
                _revision++;
                _current = new EnvironmentSnapshot(
                    Revision: _revision,
                    Monitors: monitors,
                    TargetMonitor: targetMonitor,
                    ForegroundAppId: foregroundAppId,
                    IsTargetFullscreen: isFullscreen,
                    IsDisplayOn: _displayOn,
                    IsSessionLocked: _sessionLocked,
                    TransparencyEffectsAllowed: personalize.TransparencyEffectsAllowed,
                    AppsUseLightTheme: personalize.AppsUseLightTheme,
                    SystemUsesLightTheme: personalize.SystemUsesLightTheme);

                if (emitEvent)
                {
                    handler = Changed;
                    published = _current;
                }
            }
        }

        if (handler is not null && published is not null)
        {
            try
            {
                handler(published);
            }
            catch
            {
                // Isolate subscriber callback faults
            }
        }
    }

    private static MonitorDescriptor? ResolveTargetMonitor(IReadOnlyList<MonitorDescriptor> monitors, string? requestedId)
    {
        if (monitors.Count == 0)
        {
            return EnvironmentSnapshot.Default.TargetMonitor;
        }

        if (!string.IsNullOrWhiteSpace(requestedId) &&
            !string.Equals(requestedId, "PRIMARY", StringComparison.OrdinalIgnoreCase))
        {
            foreach (MonitorDescriptor m in monitors)
            {
                if (string.Equals(m.Id, requestedId, StringComparison.OrdinalIgnoreCase))
                {
                    return m;
                }
            }
        }

        foreach (MonitorDescriptor m in monitors)
        {
            if (m.IsPrimary)
            {
                return m;
            }
        }

        return monitors[0];
    }

    private static IReadOnlyList<MonitorDescriptor> QueryMonitors()
    {
        var list = new List<MonitorDescriptor>(4);
        EnumDisplayMonitors(0, 0, (nint hMonitor, nint hdc, ref RECT clip, nint data) =>
        {
            var info = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
            if (!GetMonitorInfoW(hMonitor, ref info))
            {
                return true;
            }

            uint dpiX = 96;
            try
            {
                if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
                {
                    dpiX = dx;
                }
            }
            catch
            {
                dpiX = 96;
            }

            string id = string.IsNullOrWhiteSpace(info.szDevice) ? $"DISPLAY_{list.Count + 1}" : info.szDevice.Trim();
            bool isPrimary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
            string label = ResolveMonitorFriendlyName(id, isPrimary);

            list.Add(new MonitorDescriptor(
                Id: id,
                Label: label,
                MonitorBoundsPx: new RectPx(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom),
                WorkBoundsPx: new RectPx(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom),
                Dpi: dpiX,
                IsPrimary: isPrimary));

            return true;
        }, 0);

        if (list.Count == 0)
        {
            return EnvironmentSnapshot.Default.Monitors;
        }

        return list;
    }

    private static string ResolveMonitorFriendlyName(string deviceName, bool isPrimary)
    {
        try
        {
            var dd = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
            if (EnumDisplayDevicesW(deviceName, 0, ref dd, 0) && !string.IsNullOrWhiteSpace(dd.DeviceString))
            {
                return dd.DeviceString.Trim();
            }
        }
        catch
        {
            // Ignore display device name lookup failures
        }

        return isPrimary ? "Primary Display" : deviceName;
    }

    private static ForegroundWindowObservation ObserveForegroundWindow(IReadOnlyList<MonitorDescriptor> monitors)
    {
        nint hwnd = GetForegroundWindow();
        if (hwnd == 0)
        {
            return default;
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        bool visible = IsWindowVisible(hwnd);
        bool iconic = IsIconic(hwnd);
        bool cloaked = false;
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloakedVal, sizeof(int)) == 0)
        {
            cloaked = cloakedVal != 0;
        }

        bool nonRude = GetPropW(hwnd, "NonRudeHWND") != 0;
        uint style = unchecked((uint)(long)GetWindowLongPtrW(hwnd, GWL_STYLE));
        uint exStyle = unchecked((uint)(long)GetWindowLongPtrW(hwnd, GWL_EXSTYLE));

        GetWindowRect(hwnd, out RECT winRect);
        RectPx winBounds = new(winRect.Left, winRect.Top, winRect.Right, winRect.Bottom);

        RectPx clientBounds = winBounds;
        if (GetClientRect(hwnd, out RECT cr))
        {
            POINT topLeft = new() { X = cr.Left, Y = cr.Top };
            POINT bottomRight = new() { X = cr.Right, Y = cr.Bottom };
            if (ClientToScreen(hwnd, ref topLeft) && ClientToScreen(hwnd, ref bottomRight))
            {
                clientBounds = new RectPx(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
            }
        }

        var classBuilder = new StringBuilder(128);
        GetClassNameW(hwnd, classBuilder, classBuilder.Capacity);
        string className = classBuilder.ToString();

        string procName = TryGetProcessExecutableName(pid);

        string? monitorId = null;
        nint hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hMon != 0)
        {
            var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
            if (GetMonitorInfoW(hMon, ref mi) && !string.IsNullOrWhiteSpace(mi.szDevice))
            {
                monitorId = mi.szDevice.Trim();
            }
        }

        return new ForegroundWindowObservation(
            Hwnd: hwnd,
            ProcessId: pid,
            ClassName: className,
            ProcessName: procName,
            IsVisible: visible,
            IsMinimized: iconic,
            IsCloaked: cloaked,
            HasNonRudeProperty: nonRude,
            WindowStyle: style,
            WindowExStyle: exStyle,
            WindowBoundsPx: winBounds,
            ClientBoundsPx: clientBounds,
            MonitorId: monitorId);
    }

    private static string TryGetProcessExecutableName(uint pid)
    {
        if (pid == 0)
        {
            return string.Empty;
        }

        // Fast, zero-exception QueryFullProcessImageNameW with PROCESS_QUERY_LIMITED_INFORMATION (0x1000)
        nint hProc = OpenProcess(0x1000, false, pid);
        if (hProc == 0)
        {
            return string.Empty;
        }

        try
        {
            var sb = new StringBuilder(260);
            uint size = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(hProc, 0, sb, ref size) && size > 0)
            {
                string fullPath = sb.ToString(0, (int)size);
                return System.IO.Path.GetFileName(fullPath);
            }

            return string.Empty;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static ShellNotificationState QueryShellNotificationState()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0 && state is >= 1 and <= 7)
            {
                return (ShellNotificationState)state;
            }
        }
        catch
        {
            // Ignore shell query errors
        }

        return ShellNotificationState.Unknown;
    }

    internal readonly record struct PersonalizeFlags(
        bool TransparencyEffectsAllowed,
        bool AppsUseLightTheme,
        bool SystemUsesLightTheme);

    internal static PersonalizeFlags ParsePersonalizeFlags(Func<string, object?> readValue)
    {
        static bool? ReadBool(object? raw) => raw switch
        {
            int i => i != 0,
            uint u => u != 0u,
            long l => l != 0L,
            _ => null
        };

        return new PersonalizeFlags(
            TransparencyEffectsAllowed: ReadBool(readValue("EnableTransparency")) ?? true,
            AppsUseLightTheme: ReadBool(readValue("AppsUseLightTheme")) ?? true,
            SystemUsesLightTheme: ReadBool(readValue("SystemUsesLightTheme")) ?? false);
    }

    internal static bool IsThemeSettingChange(string? settingName) =>
        string.Equals(settingName, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(settingName, "WindowsThemeElement", StringComparison.OrdinalIgnoreCase);

    private static PersonalizeFlags QueryPersonalizeFlags()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            return ParsePersonalizeFlags(name => key?.GetValue(name));
        }
        catch
        {
            return new PersonalizeFlags(TransparencyEffectsAllowed: true, AppsUseLightTheme: true, SystemUsesLightTheme: false);
        }
    }

    private static bool IsSnapshotEquivalent(
        EnvironmentSnapshot prev,
        IReadOnlyList<MonitorDescriptor> monitors,
        MonitorDescriptor? targetMonitor,
        string? foregroundAppId,
        bool isFullscreen,
        bool isDisplayOn,
        bool isSessionLocked,
        PersonalizeFlags personalize)
    {
        if (prev.IsTargetFullscreen != isFullscreen ||
            prev.IsDisplayOn != isDisplayOn ||
            prev.IsSessionLocked != isSessionLocked ||
            prev.TransparencyEffectsAllowed != personalize.TransparencyEffectsAllowed ||
            prev.AppsUseLightTheme != personalize.AppsUseLightTheme ||
            prev.SystemUsesLightTheme != personalize.SystemUsesLightTheme ||
            !string.Equals(prev.ForegroundAppId, foregroundAppId, StringComparison.Ordinal) ||
            prev.TargetMonitor != targetMonitor ||
            prev.Monitors.Count != monitors.Count)
        {
            return false;
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            if (prev.Monitors[i] != monitors[i])
            {
                return false;
            }
        }

        return true;
    }

    // --- Win32 P/Invoke Definitions ---

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);
    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, ref RECT lprcMonitor, nint dwData);
    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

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
    private static extern nuint SetTimer(nint hWnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(nint hWnd, nuint uIDEvent);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint RegisterPowerSettingNotification(nint hRecipient, ref Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(nint handle);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(nint hWnd, int dwFlags);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetPropW(nint hWnd, string lpString);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
