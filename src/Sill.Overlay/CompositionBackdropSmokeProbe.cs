#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.UI.Composition;
using WinRT;

namespace Sill.Overlay;

/// <summary>
/// Non-intrusive, zero-focus-steal STA probe verifying that Windows.UI.Composition
/// (DesktopWindowTarget + CreateHostBackdropBrush) and Vortice Direct3D11/Direct2D1
/// initialize cleanly on this Windows 11 host under portable .NET SDK.
/// </summary>
public static unsafe class CompositionBackdropSmokeProbe
{
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    private const int DWMWA_USE_HOSTBACKDROPBRUSH = 17;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;
    private const uint LWA_ALPHA = 0x00000002;

    private static readonly Guid IID_ICompositorDesktopInterop = new("29E691FA-4567-4DCA-B319-D0F207EB6807");

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        out IntPtr dispatcherQueueController);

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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPropW(IntPtr hWnd, string lpString, IntPtr hData);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    public sealed record SmokeProbeReport(
        bool Success,
        bool D3D11AndD2D1Created,
        bool HostBackdropBrushCreated,
        bool DesktopWindowTargetBound,
        bool ZeroLatencyExStylesVerified,
        string? ErrorMessage);

    public static SmokeProbeReport VerifyHostCapabilities()
    {
        SmokeProbeReport? result = null;
        var staThread = new Thread(() =>
        {
            IntPtr hwnd = IntPtr.Zero;
            IntPtr dqController = IntPtr.Zero;
            IntPtr desktopInteropPtr = IntPtr.Zero;
            IntPtr desktopTargetPtr = IntPtr.Zero;

            try
            {
                // 1. Verify Vortice D3D11 + DXGI + D2D1 device creation
                using ID3D11Device d3dDevice = D3D11.D3D11CreateDevice(
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport);
                using IDXGIDevice dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
                using ID2D1Factory1 d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
                using ID2D1Device d2dDevice = d2dFactory.CreateDevice(dxgiDevice);

                // 2. Initialize thread-local WinRT DispatcherQueue for Windows.UI.Composition
                var dqOptions = new DispatcherQueueOptions
                {
                    dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                    threadType = 2, // DQTYPE_THREAD_CURRENT
                    apartmentType = 2 // DQTAT_COM_STA
                };
                int hrDq = CreateDispatcherQueueController(dqOptions, out dqController);
                Marshal.ThrowExceptionForHR(hrDq);

                // 3. Create hidden, never-shown, zero-activate Dual-HWND visual host candidate
                uint requiredExStyle =
                    WS_EX_TOOLWINDOW |
                    WS_EX_NOACTIVATE |
                    WS_EX_TOPMOST |
                    WS_EX_TRANSPARENT |
                    WS_EX_LAYERED |
                    WS_EX_NOREDIRECTIONBITMAP;

                hwnd = CreateWindowExW(
                    requiredExStyle,
                    "STATIC",
                    "SillSmokeProbe",
                    WS_POPUP,
                    -32000, -32000, 64, 32,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (hwnd == IntPtr.Zero)
                {
                    throw new InvalidOperationException($"CreateWindowExW failed: {Marshal.GetLastWin32Error()}");
                }

                SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
                SetPropW(hwnd, "NonRudeHWND", (IntPtr)1);
                int cornerPref = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
                int useHostBackdrop = 1;
                int hrBackdropAttr = DwmSetWindowAttribute(hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, ref useHostBackdrop, sizeof(int));
                Marshal.ThrowExceptionForHR(hrBackdropAttr);

                const int GWL_EXSTYLE = -20;
                uint actualExStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
                bool stylesOk = (actualExStyle & requiredExStyle) == requiredExStyle;

                // 4. Verify Windows.UI.Composition Compositor + CreateHostBackdropBrush + ICompositorDesktopInterop
                using var compositor = new Compositor();
                using CompositionBackdropBrush hostBrush = compositor.CreateHostBackdropBrush();
                using ContainerVisual rootVisual = compositor.CreateContainerVisual();

                IntPtr compositorNative = ((IWinRTObject)compositor).NativeObject.ThisPtr;
                Guid iid = IID_ICompositorDesktopInterop;
                int hrQi = Marshal.QueryInterface(compositorNative, in iid, out desktopInteropPtr);
                Marshal.ThrowExceptionForHR(hrQi);

                // ICompositorDesktopInterop::CreateDesktopWindowTarget is slot 3 (after IUnknown 0,1,2)
                void** vtbl = *(void***)desktopInteropPtr;
                var createTarget = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)vtbl[3];
                IntPtr targetAbi = IntPtr.Zero;
                int hrTarget = createTarget(desktopInteropPtr, hwnd, 0, &targetAbi);
                Marshal.ThrowExceptionForHR(hrTarget);
                desktopTargetPtr = targetAbi;

                using var target = MarshalInspectable<Windows.UI.Composition.Desktop.DesktopWindowTarget>.FromAbi(desktopTargetPtr);
                target.Root = rootVisual;

                result = new SmokeProbeReport(
                    Success: stylesOk && hostBrush is not null,
                    D3D11AndD2D1Created: d2dDevice.NativePointer != IntPtr.Zero,
                    HostBackdropBrushCreated: hostBrush is not null,
                    DesktopWindowTargetBound: target.Root == rootVisual,
                    ZeroLatencyExStylesVerified: stylesOk,
                    ErrorMessage: null);
            }
            catch (Exception ex)
            {
                result = new SmokeProbeReport(false, false, false, false, false, ex.ToString());
            }
            finally
            {
                if (desktopTargetPtr != IntPtr.Zero) Marshal.Release(desktopTargetPtr);
                if (desktopInteropPtr != IntPtr.Zero) Marshal.Release(desktopInteropPtr);
                if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
                if (dqController != IntPtr.Zero) Marshal.Release(dqController);
            }
        });

        staThread.IsBackground = true;
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join(TimeSpan.FromSeconds(10));

        return result ?? new SmokeProbeReport(false, false, false, false, false, "STA smoke probe timed out.");
    }
}
