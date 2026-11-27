#nullable enable
using System;
using System.Collections.Generic;
using System.Windows.Threading;
using Sill.App.Services;
using Sill.Contracts;

namespace Sill.App.UI;

/// <summary>
/// Serializes UI-initiated settings mutations with in-flight suppression and 120ms trailing-throttled
/// slider writes so fast slider drags update the Live Mini-Stage at 60/120fps without snapping back
/// or spamming disk fsyncs.
/// </summary>
public sealed class StudioSettingsWriter : IDisposable
{
    private readonly SceneCoordinator _coordinator;
    private readonly Dispatcher _dispatcher;
    private readonly Action _onReconcileReady;
    private readonly Action<string> _onWriteError;
    private readonly List<IDisposable> _throttlers = new();
    private int _inFlight;
    private bool _disposed;

    public StudioSettingsWriter(
        SceneCoordinator coordinator,
        Dispatcher dispatcher,
        Action onReconcileReady,
        Action<string> onWriteError)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _onReconcileReady = onReconcileReady ?? throw new ArgumentNullException(nameof(onReconcileReady));
        _onWriteError = onWriteError ?? throw new ArgumentNullException(nameof(onWriteError));
    }

    public int InFlight => _inFlight;

    public void Write(Func<AppSettings, AppSettings> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        if (_disposed)
        {
            return;
        }

        _ = ExecuteWriteAsync(mutator);
    }

    public ThrottledSettingChannel<T> CreateThrottledChannel<T>(
        Func<AppSettings, T, AppSettings> applyValue,
        int intervalMs = 120)
    {
        var channel = new ThrottledSettingChannel<T>(this, _dispatcher, applyValue, intervalMs);
        _throttlers.Add(channel);
        return channel;
    }

    private async System.Threading.Tasks.Task ExecuteWriteAsync(Func<AppSettings, AppSettings> mutator)
    {
        _inFlight++;
        try
        {
            await _coordinator.UpdateSettingsAsync(mutator).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_disposed)
            {
                _onWriteError($"保存设置失败：{ex.Message}");
            }
        }
        finally
        {
            _inFlight = Math.Max(0, _inFlight - 1);
            if (_inFlight == 0 && !_disposed)
            {
                _onReconcileReady();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // Flush any pending throttled slider value before closing
        foreach (IDisposable t in _throttlers)
        {
            try { t.Dispose(); } catch { }
        }
        _throttlers.Clear();
        _disposed = true;
    }
}

public sealed class ThrottledSettingChannel<T> : IDisposable
{
    private readonly StudioSettingsWriter _writer;
    private readonly Func<AppSettings, T, AppSettings> _applyValue;
    private readonly DispatcherTimer _timer;
    private bool _hasPending;
    private T _pendingValue = default!;
    private bool _disposed;

    internal ThrottledSettingChannel(
        StudioSettingsWriter writer,
        Dispatcher dispatcher,
        Func<AppSettings, T, AppSettings> applyValue,
        int intervalMs)
    {
        _writer = writer;
        _applyValue = applyValue;
        _timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(Math.Max(40, intervalMs)),
            DispatcherPriority.Normal,
            OnTimerTick,
            dispatcher);
    }

    public void Push(T value)
    {
        if (_disposed)
        {
            return;
        }

        _pendingValue = value;
        _hasPending = true;
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    public void Flush(T finalValue)
    {
        if (_disposed)
        {
            return;
        }

        _timer.Stop();
        _hasPending = false;
        T captured = finalValue;
        _writer.Write(s => _applyValue(s, captured));
    }

    public void FlushPendingIfAny()
    {
        if (_disposed)
        {
            return;
        }

        _timer.Stop();
        if (_hasPending)
        {
            _hasPending = false;
            T captured = _pendingValue;
            _writer.Write(s => _applyValue(s, captured));
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (!_hasPending || _disposed)
        {
            return;
        }

        _hasPending = false;
        T captured = _pendingValue;
        _writer.Write(s => _applyValue(s, captured));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        FlushPendingIfAny();
        _disposed = true;
    }
}
