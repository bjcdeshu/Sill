#nullable enable
using System;
using Sill.Contracts;
using Sill.Overlay.Platform;

namespace Sill.Overlay;

/// <summary>
/// Thread-safe Phase 2 Liquid Glass IOverlayController coordinating the Dual-HWND STA visual host.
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
