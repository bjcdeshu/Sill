#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Sill.Overlay.Geometry;
using Vortice.Direct2D1;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Effects;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;

namespace Sill.Overlay.Rendering;

/// <summary>
/// Pure C# zero-Win2D COM vtable implementation of IGraphicsEffect + IGraphicsEffectSource +
/// IGraphicsEffectD2D1Interop, plus ICompositorDesktopInterop / ICompositorInterop /
/// ICompositionDrawingSurfaceInterop bindings for Windows.UI.Composition.
/// </summary>
public static unsafe class CompositionEffectsInterop
{
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IInspectable = new("AF86E2E0-B12D-4C6A-9C5A-D7AA65101E90");
    private static readonly Guid IID_IAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    private static readonly Guid IID_IGraphicsEffect = new("CB51C0CE-8FE6-4636-B202-861FAA07D8F3");
    private static readonly Guid IID_IGraphicsEffectSource = new("2D8F9DDC-4339-4EB9-9216-F9DEB75658A2");
    private static readonly Guid IID_IGraphicsEffectD2D1Interop = new("2FC57384-A068-44D7-A331-30982FCF7177");
    private static readonly Guid IID_IPropertyValue = new("4BD682DD-7554-40E9-9A9B-82654EDE7E62");
    private static readonly Guid IID_IPropertyValueStatics = new("629BDBC8-D932-4FF4-96B9-8D96C5C1E858");

    private static readonly Guid IID_ICompositorDesktopInterop = new("29E691FA-4567-4DCA-B319-D0F207EB6807");
    private static readonly Guid IID_ICompositorInterop = new("25297D5C-3AD4-4C9C-B5CF-E36A38512330");
    private static readonly Guid IID_ICompositionDrawingSurfaceInterop = new("FD04E6E3-FE0C-4C3C-AB19-A07601A576EE");
    private static readonly Guid IID_ID2D1DeviceContext = typeof(ID2D1DeviceContext).GUID;

    // Built-in Direct2D1 Effect CLSIDs supported by Windows.UI.Composition
    public static readonly Guid CLSID_D2D1GaussianBlur = new("1FEB6D69-2FE6-4AC9-8C58-1D7F93E7A6A5");
    public static readonly Guid CLSID_D2D1Saturation = new("5CB2D9CF-327D-459F-A0CE-40C0B2086BF7");
    public static readonly Guid CLSID_D2D1ColorSource = new("61C23C20-AE69-4D8E-94CF-50078DF638F2");
    public static readonly Guid CLSID_D2D1Composite = new("48FC9F51-F6AC-48F1-8B58-3B28AC46F76D");

    public const uint GRAPHICS_EFFECT_PROPERTY_MAPPING_DIRECT = 1;
    public const uint GRAPHICS_EFFECT_PROPERTY_MAPPING_COLOR_TO_VECTOR4 = 10;

    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_INVALIDARG = unchecked((int)0x80070057);
    private const int E_POINTER = unchecked((int)0x80004003);

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
        uint length,
        out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId,
        in Guid iid,
        out IntPtr factory);

    private static readonly IntPtr s_propertyValueStatics = InitPropertyValueStatics();

    private static IntPtr InitPropertyValueStatics()
    {
        const string className = "Windows.Foundation.PropertyValue";
        Marshal.ThrowExceptionForHR(WindowsCreateString(className, (uint)className.Length, out IntPtr hstr));
        try
        {
            Guid iid = IID_IPropertyValueStatics;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hstr, in iid, out IntPtr factory));
            return factory;
        }
        finally
        {
            WindowsDeleteString(hstr);
        }
    }

    private static IntPtr BoxNativeSingle(float v)
    {
        void** vtbl = *(void***)s_propertyValueStatics;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, float, IntPtr*, int>)vtbl[14];
        IntPtr insp = IntPtr.Zero;
        Marshal.ThrowExceptionForHR(fn(s_propertyValueStatics, v, &insp));
        return QueryAndConsumePropertyValue(insp);
    }

    private static IntPtr BoxNativeUInt32(uint v)
    {
        void** vtbl = *(void***)s_propertyValueStatics;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtbl[11];
        IntPtr insp = IntPtr.Zero;
        Marshal.ThrowExceptionForHR(fn(s_propertyValueStatics, v, &insp));
        return QueryAndConsumePropertyValue(insp);
    }

    private static IntPtr BoxNativeBoolean(bool v)
    {
        void** vtbl = *(void***)s_propertyValueStatics;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte, IntPtr*, int>)vtbl[17];
        IntPtr insp = IntPtr.Zero;
        Marshal.ThrowExceptionForHR(fn(s_propertyValueStatics, v ? (byte)1 : (byte)0, &insp));
        return QueryAndConsumePropertyValue(insp);
    }

    private static IntPtr BoxNativeVector4(Vector4 v)
    {
        float* arr = stackalloc float[4] { v.X, v.Y, v.Z, v.W };
        void** vtbl = *(void***)s_propertyValueStatics;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, IntPtr*, int>)vtbl[33];
        IntPtr insp = IntPtr.Zero;
        Marshal.ThrowExceptionForHR(fn(s_propertyValueStatics, 4u, arr, &insp));
        return QueryAndConsumePropertyValue(insp);
    }

    private static IntPtr QueryAndConsumePropertyValue(IntPtr inspectable)
    {
        try
        {
            Guid iid = IID_IPropertyValue;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(inspectable, in iid, out IntPtr pv));
            return pv;
        }
        finally
        {
            if (inspectable != IntPtr.Zero) Marshal.Release(inspectable);
        }
    }

    public sealed record LiquidGlassBrushBundle(
        CompositionBrush Brush,
        CompositionBackdropBrush? HostBackdrop,
        bool HasLiveHostBackdrop,
        bool HasGaussianBlurStage,
        string? DiagnosticError = null) : IDisposable
    {
        public void Dispose()
        {
            Brush.Dispose();
            HostBackdrop?.Dispose();
        }
    }

    /// <summary>
    /// Creates the WinShun × Lyricify Liquid Glass brush:
    /// - When <paramref name="glassBlurEnabled"/> is false or tint alpha is 255 (100% solid black), skips HostBackdropBrush
    ///   and Gaussian blur completely for zero GPU blur cost (or pure invisible backdrop at 0% alpha).
    /// - Otherwise builds HostBackdropBrush -&gt; GaussianBlur(18 DIP, Hard) -&gt; Saturation(1.35x) -&gt; SourceOver Smoky Tint.
    /// </summary>
    public static LiquidGlassBrushBundle CreateLiquidGlassBrush(
        Compositor compositor,
        uint smokyTintArgb,
        bool transparencyAllowed,
        float blurSigmaPx = 22.5f,
        float saturation = IslandGeometryMath.GlassSaturation,
        bool glassBlurEnabled = true)
    {
        ArgumentNullException.ThrowIfNull(compositor);

        byte a = (byte)(smokyTintArgb >> 24);
        byte r = (byte)(smokyTintArgb >> 16);
        byte g = (byte)(smokyTintArgb >> 8);
        byte b = (byte)smokyTintArgb;

        // 1. Explicit Acrylic Blur OFF or >= 98% Solid Classic Black (alpha >= 250 when blurred): zero-cost ColorBrush!
        if (!glassBlurEnabled || a >= 250)
        {
            byte solidOrTintedAlpha = glassBlurEnabled ? (byte)255 : a;
            var directColor = Windows.UI.Color.FromArgb(solidOrTintedAlpha, r, g, b);
            return new LiquidGlassBrushBundle(
                compositor.CreateColorBrush(directColor),
                HostBackdrop: null,
                HasLiveHostBackdrop: false,
                HasGaussianBlurStage: false);
        }

        // 2. OS Transparency Effects disabled fallback
        if (!transparencyAllowed)
        {
            var fallbackColor = Windows.UI.Color.FromArgb(Math.Max(a, (byte)232), r, g, b);
            return new LiquidGlassBrushBundle(
                compositor.CreateColorBrush(fallbackColor),
                HostBackdrop: null,
                HasLiveHostBackdrop: false,
                HasGaussianBlurStage: false);
        }

        Vector4 tintVec = IslandGeometryMath.ArgbToVector4(smokyTintArgb);

        CompositionBackdropBrush? hostBackdrop = null;
        try
        {
            hostBackdrop = compositor.CreateHostBackdropBrush();
            var backdropSourceParam = new CompositionEffectSourceParameter("Backdrop");

            // Attempt Tier 1: HostBackdrop -> GaussianBlur -> Saturation(1.35) -> Composite(ColorSource(smokyTint))
            try
            {
                using var blurEffect = new NativeD2D1Effect(
                    "Blur",
                    CLSID_D2D1GaussianBlur,
                    nativePropertyValues: new[]
                    {
                        BoxNativeSingle(Math.Clamp(blurSigmaPx, 1.0f, 64.0f)), // StandardDeviation (0)
                        BoxNativeUInt32(1u), // Optimization = Balanced (1)
                        BoxNativeUInt32(1u)  // BorderMode = Hard (2)
                    },
                    sources: new object[] { backdropSourceParam });

                using var satEffect = new NativeD2D1Effect(
                    "Sat",
                    CLSID_D2D1Saturation,
                    nativePropertyValues: new[] { BoxNativeSingle(saturation) },
                    sources: new object[] { blurEffect });

                using var tintEffect = new NativeD2D1Effect(
                    "Tint",
                    CLSID_D2D1ColorSource,
                    nativePropertyValues: new[] { BoxNativeVector4(tintVec) },
                    sources: Array.Empty<object>());

                using var compositeEffect = new NativeD2D1Effect(
                    "GlassComposite",
                    CLSID_D2D1Composite,
                    nativePropertyValues: new[] { BoxNativeUInt32(0u) }, // SourceOver
                    sources: new object[] { satEffect, tintEffect });

                IGraphicsEffect winrtGraph = MarshalInterface<IGraphicsEffect>.FromAbi(compositeEffect.InspectablePtr);
                using CompositionEffectFactory factory = compositor.CreateEffectFactory(winrtGraph);
                CompositionEffectBrush effectBrush = factory.CreateBrush();
                effectBrush.SetSourceParameter("Backdrop", hostBackdrop);

                return new LiquidGlassBrushBundle(
                    effectBrush,
                    hostBackdrop,
                    HasLiveHostBackdrop: true,
                    HasGaussianBlurStage: true);
            }
            catch (Exception tier1Ex)
            {
                // Tier 2: Windows DWM HostBackdropBrush already includes native Acrylic Gaussian blur;
                // apply 1.35x saturation boost + smoky tint composite directly over HostBackdropBrush.
                try
                {
                    using var satEffect = new NativeD2D1Effect(
                        "Sat",
                        CLSID_D2D1Saturation,
                        nativePropertyValues: new[] { BoxNativeSingle(saturation) },
                        sources: new object[] { backdropSourceParam });

                    using var tintEffect = new NativeD2D1Effect(
                        "Tint",
                        CLSID_D2D1ColorSource,
                        nativePropertyValues: new[] { BoxNativeVector4(tintVec) },
                        sources: Array.Empty<object>());

                    using var compositeEffect = new NativeD2D1Effect(
                        "GlassComposite",
                        CLSID_D2D1Composite,
                        nativePropertyValues: new[] { BoxNativeUInt32(0u) },
                        sources: new object[] { satEffect, tintEffect });

                    IGraphicsEffect winrtGraph = MarshalInterface<IGraphicsEffect>.FromAbi(compositeEffect.InspectablePtr);
                    using CompositionEffectFactory factory = compositor.CreateEffectFactory(winrtGraph);
                    CompositionEffectBrush effectBrush = factory.CreateBrush();
                    effectBrush.SetSourceParameter("Backdrop", hostBackdrop);

                    return new LiquidGlassBrushBundle(
                        effectBrush,
                        hostBackdrop,
                        HasLiveHostBackdrop: true,
                        HasGaussianBlurStage: false,
                        DiagnosticError: $"Tier1 fallback: {tier1Ex.Message}");
                }
                catch (Exception tier2Ex)
                {
                    throw new InvalidOperationException($"Tier1: {tier1Ex.Message} | Tier2: {tier2Ex.Message}", tier2Ex);
                }
            }
        }
        catch (Exception outerEx)
        {
            hostBackdrop?.Dispose();
            return new LiquidGlassBrushBundle(
                compositor.CreateColorBrush(Windows.UI.Color.FromArgb(Math.Max(a, (byte)228), r, g, b)),
                HostBackdrop: null,
                HasLiveHostBackdrop: false,
                HasGaussianBlurStage: false,
                DiagnosticError: outerEx.ToString());
        }
    }

    public static DesktopWindowTarget BindDesktopWindowTarget(Compositor compositor, IntPtr hwnd, bool isTopmost = true)
    {
        IntPtr compositorPtr = ((IWinRTObject)compositor).NativeObject.ThisPtr;
        Guid iid = IID_ICompositorDesktopInterop;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(compositorPtr, in iid, out IntPtr interopPtr));
        try
        {
            void** vtbl = *(void***)interopPtr;
            var createTarget = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)vtbl[3];
            IntPtr targetAbi = IntPtr.Zero;
            int hr = createTarget(interopPtr, hwnd, isTopmost ? 1 : 0, &targetAbi);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                return MarshalInspectable<DesktopWindowTarget>.FromAbi(targetAbi);
            }
            finally
            {
                if (targetAbi != IntPtr.Zero) Marshal.Release(targetAbi);
            }
        }
        finally
        {
            Marshal.Release(interopPtr);
        }
    }

    public static CompositionGraphicsDevice CreateCompositionGraphicsDevice(Compositor compositor, ID2D1Device d2dDevice)
    {
        IntPtr compositorPtr = ((IWinRTObject)compositor).NativeObject.ThisPtr;
        Guid iid = IID_ICompositorInterop;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(compositorPtr, in iid, out IntPtr interopPtr));
        try
        {
            void** vtbl = *(void***)interopPtr;
            var createGraphicsDevice = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtbl[5];
            IntPtr graphicsDeviceAbi = IntPtr.Zero;
            int hr = createGraphicsDevice(interopPtr, d2dDevice.NativePointer, &graphicsDeviceAbi);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                return MarshalInspectable<CompositionGraphicsDevice>.FromAbi(graphicsDeviceAbi);
            }
            finally
            {
                if (graphicsDeviceAbi != IntPtr.Zero) Marshal.Release(graphicsDeviceAbi);
            }
        }
        finally
        {
            Marshal.Release(interopPtr);
        }
    }

    public static CompositionDrawingSurface CreatePremultipliedSurface(
        CompositionGraphicsDevice graphicsDevice,
        int widthPx,
        int heightPx)
    {
        int w = Math.Max(1, widthPx);
        int h = Math.Max(1, heightPx);
        return graphicsDevice.CreateDrawingSurface(
            new Size(w, h),
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            DirectXAlphaMode.Premultiplied);
    }

    public static void ResizeDrawingSurface(CompositionDrawingSurface surface, int widthPx, int heightPx)
    {
        IntPtr surfacePtr = ((IWinRTObject)surface).NativeObject.ThisPtr;
        Guid iid = IID_ICompositionDrawingSurfaceInterop;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surfacePtr, in iid, out IntPtr interopPtr));
        try
        {
            void** vtbl = *(void***)interopPtr;
            var resizeFn = (delegate* unmanaged[Stdcall]<IntPtr, NativeSize, int>)vtbl[5];
            var sz = new NativeSize { Width = Math.Max(1, widthPx), Height = Math.Max(1, heightPx) };
            Marshal.ThrowExceptionForHR(resizeFn(interopPtr, sz));
        }
        finally
        {
            Marshal.Release(interopPtr);
        }
    }

    /// <summary>
    /// Draws onto a CompositionDrawingSurface inside an atlas-safe clip &amp; translation scope.
    /// </summary>
    public static void DrawOnSurface(
        CompositionDrawingSurface surface,
        int widthPx,
        int heightPx,
        Action<ID2D1DeviceContext, Vector2> renderCallback)
    {
        IntPtr surfacePtr = ((IWinRTObject)surface).NativeObject.ThisPtr;
        Guid iid = IID_ICompositionDrawingSurfaceInterop;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surfacePtr, in iid, out IntPtr interopPtr));
        try
        {
            void** vtbl = *(void***)interopPtr;
            var beginDraw = (delegate* unmanaged[Stdcall]<IntPtr, NativeRect*, Guid*, IntPtr*, NativePoint*, int>)vtbl[3];
            var endDraw = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[4];

            var updateRect = new NativeRect
            {
                Left = 0,
                Top = 0,
                Right = Math.Max(1, widthPx),
                Bottom = Math.Max(1, heightPx)
            };
            Guid dcIid = IID_ID2D1DeviceContext;
            IntPtr dcPtr = IntPtr.Zero;
            NativePoint offset = default;

            Marshal.ThrowExceptionForHR(beginDraw(interopPtr, &updateRect, &dcIid, &dcPtr, &offset));
            Exception? drawFault = null;
            try
            {
                using var dc = new ID2D1DeviceContext(dcPtr);
                dc.SetDpi(96.0f, 96.0f);
                var origin = new Vector2(offset.X, offset.Y);
                dc.Transform = Matrix3x2.CreateTranslation(origin);
                dc.PushAxisAlignedClip(
                    new Vortice.Mathematics.Rect(0f, 0f, updateRect.Right, updateRect.Bottom),
                    AntialiasMode.Aliased);
                try
                {
                    dc.Clear(new Vortice.Mathematics.Color4(0f, 0f, 0f, 0f));
                    renderCallback(dc, origin);
                }
                finally
                {
                    dc.PopAxisAlignedClip();
                }
            }
            catch (Exception ex)
            {
                drawFault = ex;
                throw;
            }
            finally
            {
                int hrEnd = endDraw(interopPtr);
                if (drawFault is null && hrEnd < 0)
                {
                    Marshal.ThrowExceptionForHR(hrEnd);
                }
            }
        }
        finally
        {
            Marshal.Release(interopPtr);
        }
    }

    // =========================================================================
    // Unmanaged Stdcall COM VTable for IGraphicsEffect + IGraphicsEffectD2D1Interop
    // =========================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct EffectComNode
    {
        public void** InspectableVtbl;
        public void** D2D1InteropVtbl;
        public int RefCount;
        public IntPtr ManagedStateHandle;
    }

    private static readonly void** s_inspectableVtbl = AllocateInspectableVtbl();
    private static readonly void** s_d2d1InteropVtbl = AllocateD2D1InteropVtbl();

    private static void** AllocateInspectableVtbl()
    {
        void** vtbl = (void**)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(CompositionEffectsInterop), sizeof(void*) * 8);
        vtbl[0] = (delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)&Inspectable_QueryInterface;
        vtbl[1] = (delegate* unmanaged[Stdcall]<void*, uint>)&Inspectable_AddRef;
        vtbl[2] = (delegate* unmanaged[Stdcall]<void*, uint>)&Inspectable_Release;
        vtbl[3] = (delegate* unmanaged[Stdcall]<void*, uint*, Guid**, int>)&Inspectable_GetIids;
        vtbl[4] = (delegate* unmanaged[Stdcall]<void*, IntPtr*, int>)&Inspectable_GetRuntimeClassName;
        vtbl[5] = (delegate* unmanaged[Stdcall]<void*, int*, int>)&Inspectable_GetTrustLevel;
        vtbl[6] = (delegate* unmanaged[Stdcall]<void*, IntPtr*, int>)&GraphicsEffect_GetName;
        vtbl[7] = (delegate* unmanaged[Stdcall]<void*, IntPtr, int>)&GraphicsEffect_PutName;
        return vtbl;
    }

    private static void** AllocateD2D1InteropVtbl()
    {
        void** vtbl = (void**)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(CompositionEffectsInterop), sizeof(void*) * 9);
        vtbl[0] = (delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)&D2D1_QueryInterface;
        vtbl[1] = (delegate* unmanaged[Stdcall]<void*, uint>)&D2D1_AddRef;
        vtbl[2] = (delegate* unmanaged[Stdcall]<void*, uint>)&D2D1_Release;
        vtbl[3] = (delegate* unmanaged[Stdcall]<void*, Guid*, int>)&D2D1_GetEffectId;
        vtbl[4] = (delegate* unmanaged[Stdcall]<void*, ushort*, uint*, uint*, int>)&D2D1_GetNamedPropertyMapping;
        vtbl[5] = (delegate* unmanaged[Stdcall]<void*, uint*, int>)&D2D1_GetPropertyCount;
        vtbl[6] = (delegate* unmanaged[Stdcall]<void*, uint, IntPtr*, int>)&D2D1_GetProperty;
        vtbl[7] = (delegate* unmanaged[Stdcall]<void*, uint, IntPtr*, int>)&D2D1_GetSource;
        vtbl[8] = (delegate* unmanaged[Stdcall]<void*, uint*, int>)&D2D1_GetSourceCount;
        return vtbl;
    }

    private sealed class ManagedEffectState : IDisposable
    {
        public required string Name { get; set; }
        public required Guid EffectId { get; init; }
        public required IntPtr[] NativePropertyValues { get; init; }
        public required int PropertyCount { get; init; }
        public required object[] Sources { get; init; }
        public required Dictionary<string, (uint Index, uint Mapping)>? NamedMappings { get; init; }

        public void Dispose()
        {
            for (int i = 0; i < NativePropertyValues.Length; i++)
            {
                if (NativePropertyValues[i] != IntPtr.Zero)
                {
                    Marshal.Release(NativePropertyValues[i]);
                    NativePropertyValues[i] = IntPtr.Zero;
                }
            }
        }
    }

    private sealed class NativeD2D1Effect : IDisposable
    {
        private EffectComNode* _node;

        public IntPtr InspectablePtr => (IntPtr)_node;

        public NativeD2D1Effect(
            string name,
            Guid effectId,
            IntPtr[] nativePropertyValues,
            object[] sources,
            Dictionary<string, (uint Index, uint Mapping)>? namedMappings = null,
            int? propertyCountOverride = null)
        {
            var state = new ManagedEffectState
            {
                Name = name,
                EffectId = effectId,
                NativePropertyValues = nativePropertyValues,
                PropertyCount = propertyCountOverride ?? nativePropertyValues.Length,
                Sources = sources,
                NamedMappings = namedMappings
            };

            GCHandle gcHandle = GCHandle.Alloc(state);
            _node = (EffectComNode*)NativeMemory.AllocZeroed((nuint)sizeof(EffectComNode));
            _node->InspectableVtbl = s_inspectableVtbl;
            _node->D2D1InteropVtbl = s_d2d1InteropVtbl;
            _node->RefCount = 1;
            _node->ManagedStateHandle = GCHandle.ToIntPtr(gcHandle);
        }

        public void AddRefNative()
        {
            if (_node != null)
            {
                Interlocked.Increment(ref _node->RefCount);
            }
        }

        public void Dispose()
        {
            EffectComNode* n = _node;
            _node = null;
            if (n != null)
            {
                ReleaseCore(n);
            }
        }
    }

    private static EffectComNode* NodeFromD2D1This(void* thisPtr) =>
        (EffectComNode*)((byte*)thisPtr - sizeof(void*));

    private static ManagedEffectState GetState(EffectComNode* node) =>
        (ManagedEffectState)GCHandle.FromIntPtr(node->ManagedStateHandle).Target!;

    private static int QueryInterfaceCore(EffectComNode* node, Guid* riid, void** ppvObject)
    {
        if (ppvObject == null || riid == null) return E_POINTER;
        Guid iid = *riid;

        if (iid == IID_IUnknown
            || iid == IID_IInspectable
            || iid == IID_IAgileObject
            || iid == IID_IGraphicsEffect
            || iid == IID_IGraphicsEffectSource)
        {
            Interlocked.Increment(ref node->RefCount);
            *ppvObject = node;
            return 0;
        }

        if (iid == IID_IGraphicsEffectD2D1Interop)
        {
            Interlocked.Increment(ref node->RefCount);
            *ppvObject = &node->D2D1InteropVtbl;
            return 0;
        }

        *ppvObject = null;
        return E_NOINTERFACE;
    }

    private static uint AddRefCore(EffectComNode* node) =>
        (uint)Interlocked.Increment(ref node->RefCount);

    private static uint ReleaseCore(EffectComNode* node)
    {
        int remaining = Interlocked.Decrement(ref node->RefCount);
        if (remaining == 0)
        {
            if (node->ManagedStateHandle != IntPtr.Zero)
            {
                GCHandle h = GCHandle.FromIntPtr(node->ManagedStateHandle);
                (h.Target as IDisposable)?.Dispose();
                h.Free();
                node->ManagedStateHandle = IntPtr.Zero;
            }
            NativeMemory.Free(node);
        }
        return (uint)Math.Max(0, remaining);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Inspectable_QueryInterface(void* thisPtr, Guid* riid, void** ppvObject) =>
        QueryInterfaceCore((EffectComNode*)thisPtr, riid, ppvObject);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint Inspectable_AddRef(void* thisPtr) =>
        AddRefCore((EffectComNode*)thisPtr);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint Inspectable_Release(void* thisPtr) =>
        ReleaseCore((EffectComNode*)thisPtr);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Inspectable_GetIids(void* thisPtr, uint* iidCount, Guid** iids)
    {
        if (iidCount == null || iids == null) return E_POINTER;
        *iidCount = 0;
        *iids = null;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Inspectable_GetRuntimeClassName(void* thisPtr, IntPtr* className)
    {
        if (className == null) return E_POINTER;
        *className = IntPtr.Zero;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Inspectable_GetTrustLevel(void* thisPtr, int* trustLevel)
    {
        if (trustLevel == null) return E_POINTER;
        *trustLevel = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int GraphicsEffect_GetName(void* thisPtr, IntPtr* name)
    {
        if (name == null) return E_POINTER;
        string effectName = GetState((EffectComNode*)thisPtr).Name;
        if (string.IsNullOrEmpty(effectName))
        {
            *name = IntPtr.Zero;
            return 0;
        }
        return WindowsCreateString(effectName, (uint)effectName.Length, out *name);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int GraphicsEffect_PutName(void* thisPtr, IntPtr name) => 0;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int D2D1_QueryInterface(void* thisPtr, Guid* riid, void** ppvObject) =>
        QueryInterfaceCore(NodeFromD2D1This(thisPtr), riid, ppvObject);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint D2D1_AddRef(void* thisPtr) =>
        AddRefCore(NodeFromD2D1This(thisPtr));

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static uint D2D1_Release(void* thisPtr) =>
        ReleaseCore(NodeFromD2D1This(thisPtr));

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int D2D1_GetEffectId(void* thisPtr, Guid* id)
    {
        if (id == null) return E_POINTER;
        *id = GetState(NodeFromD2D1This(thisPtr)).EffectId;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int D2D1_GetNamedPropertyMapping(void* thisPtr, ushort* name, uint* index, uint* mapping)
    {
        if (name == null || index == null || mapping == null) return E_POINTER;
        var state = GetState(NodeFromD2D1This(thisPtr));
        string? propName = Marshal.PtrToStringUni((IntPtr)name);
        if (propName != null && state.NamedMappings != null && state.NamedMappings.TryGetValue(propName, out var entry))
        {
            *index = entry.Index;
            *mapping = entry.Mapping;
            return 0;
        }
        return E_INVALIDARG;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int D2D1_GetPropertyCount(void* thisPtr, uint* count)
    {
        if (count == null) return E_POINTER;
        *count = (uint)GetState(NodeFromD2D1This(thisPtr)).PropertyCount;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int D2D1_GetProperty(void* thisPtr, uint index, IntPtr* value)
    {
        if (value == null) return E_POINTER;
        *value = IntPtr.Zero;
        var state = GetState(NodeFromD2D1This(thisPtr));
        if (index >= (uint)state.PropertyCount) return E_INVALIDARG;

        IntPtr pv = state.NativePropertyValues[index];
        if (pv == IntPtr.Zero) return E_INVALIDARG;
        Marshal.AddRef(pv);
        *value = pv;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int D2D1_GetSourceCount(void* thisPtr, uint* count)
    {
        if (count == null) return E_POINTER;
        *count = (uint)GetState(NodeFromD2D1This(thisPtr)).Sources.Length;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int D2D1_GetSource(void* thisPtr, uint index, IntPtr* source)
    {
        if (source == null) return E_POINTER;
        *source = IntPtr.Zero;
        var sources = GetState(NodeFromD2D1This(thisPtr)).Sources;
        if (index >= (uint)sources.Length) return E_INVALIDARG;

        object srcObj = sources[index];
        if (srcObj is NativeD2D1Effect childEffect)
        {
            childEffect.AddRefNative();
            *source = childEffect.InspectablePtr;
            return 0;
        }

        if (srcObj is IWinRTObject winrtSrc)
        {
            Guid iid = IID_IGraphicsEffectSource;
            return Marshal.QueryInterface(winrtSrc.NativeObject.ThisPtr, in iid, out *source);
        }

        return E_INVALIDARG;
    }
}
