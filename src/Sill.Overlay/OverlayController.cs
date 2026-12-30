#nullable enable
using System;
using Sill.Contracts;
using Sill.Overlay.Platform;

namespace Sill.Overlay;

/// <summary>
/// Thread-safe Liquid Glass IOverlayController coordinating the Dual-HWND STA visual &amp; input host
/// across Bottom dock, Top dock, and Draggable Floating Pill modes.
/// </summary>
public sealed class OverlayController : IOverlayController
{
    private readonly bool _offscreenHeadlessMode;
    private readonly object _lifecycleGate = new();
    private DualHwndOverlayHost? _host;
    private OverlayScene? _latestSceneBeforeStart;
    private SpectrumFrame? _latestSpectrumBeforeStart;
    private bool _disposed;

    public event Action<AppCommand>? CommandRequested;
    public event Action<OverlayActivity>? ActivityChanged;

    public OverlayController(bool offscreenHeadlessMode = false)
    {
        _offscreenHeadlessMode = offscreenHeadlessMode;
    }

    internal DualHwndOverlayHost? HostForTesting
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host;
            }
        }
    }

    public IntPtr VisualHwnd
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.VisualHwnd ?? IntPtr.Zero;
            }
        }
    }

    public IntPtr InputHwnd
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.InputHwnd ?? IntPtr.Zero;
            }
        }
    }

    public bool IsInputCaptureActive
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.IsInputCaptureActive ?? false;
            }
        }
    }

    public string? LastBackdropDiagnostic
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.LastBackdropDiagnostic;
            }
        }
    }

    public string? LastRenderedCoverHash
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.LastRenderedCoverHash;
            }
        }
    }

    public uint ActiveSpectrumColorArgb
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.ActiveSpectrumColorArgb ?? 0u;
            }
        }
    }

    public RectPx CurrentIslandScreenBounds
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.CurrentIslandScreenBounds ?? new RectPx(0, 0, 0, 0);
            }
        }
    }

    public long LastRenderedSceneRevision
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.LastRenderedSceneRevision ?? 0L;
            }
        }
    }

    public int CurrentLineSurfacePaddingPx
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _host?.CurrentLineSurfacePaddingPx ?? 0;
            }
        }
    }

    public void SimulateFloatingDrag(int startScreenX, int startScreenY, int endScreenX, int endScreenY)
    {
        DualHwndOverlayHost? host;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            host = _host;
        }
        host?.SimulateFloatingDragOnSta(startScreenX, startScreenY, endScreenX, endScreenY);
    }

    public void BeginFloatingDragStep(int startScreenX, int startScreenY)
    {
        DualHwndOverlayHost? host;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            host = _host;
        }
        host?.BeginFloatingDragStepOnSta(startScreenX, startScreenY);
    }

    public void MoveFloatingDragStep(int screenX, int screenY)
    {
        DualHwndOverlayHost? host;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            host = _host;
        }
        host?.MoveFloatingDragStepOnSta(screenX, screenY);
    }

    public void EndFloatingDragStep()
    {
        DualHwndOverlayHost? host;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            host = _host;
        }
        host?.EndFloatingDragStepOnSta();
    }

    public void Start()
    {
        DualHwndOverlayHost host;
        OverlayScene? queuedScene;
        SpectrumFrame? queuedSpectrum;

        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_host is not null) return;

            host = new DualHwndOverlayHost(
                cmd => CommandRequested?.Invoke(cmd),
                act => ActivityChanged?.Invoke(act),
                _offscreenHeadlessMode);
            _host = host;
            queuedScene = _latestSceneBeforeStart;
            queuedSpectrum = _latestSpectrumBeforeStart;
        }

        host.Start();

        if (queuedSpectrum is not null)
        {
            host.PostSpectrum(queuedSpectrum);
        }
        if (queuedScene is not null)
        {
            host.PostScene(queuedScene);
        }
    }

    public void ApplyScene(OverlayScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        DualHwndOverlayHost? host;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _latestSceneBeforeStart = scene;
            host = _host;
        }

        host?.PostScene(scene);
    }

    public void UpdateSpectrum(SpectrumFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        DualHwndOverlayHost? host;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _latestSpectrumBeforeStart = frame;
            host = _host;
        }

        host?.PostSpectrum(frame);
    }

    public void Dispose()
    {
        DualHwndOverlayHost? host;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            host = _host;
            _host = null;
            _latestSceneBeforeStart = null;
            _latestSpectrumBeforeStart = null;
        }

        host?.Dispose();
        CommandRequested = null;
        ActivityChanged = null;
    }
}
