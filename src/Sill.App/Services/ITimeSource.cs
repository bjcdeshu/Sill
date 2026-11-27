#nullable enable
using System;
using System.Diagnostics;
using System.Threading;

namespace Sill.App.Services;

public interface ITimeSource
{
    long Frequency { get; }
    long GetTimestamp();
    IDisposable ScheduleOnce(TimeSpan delay, Action callback);
}

public sealed class SystemTimeSource : ITimeSource
{
    public long Frequency => Stopwatch.Frequency;

    public long GetTimestamp() => Stopwatch.GetTimestamp();

    public IDisposable ScheduleOnce(TimeSpan delay, Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        TimeSpan clamped = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        var handle = new OneShotTimerHandle(callback);
        handle.Start(clamped);
        return handle;
    }

    private sealed class OneShotTimerHandle : IDisposable
    {
        private Action? _callback;
        private System.Threading.Timer? _timer;
        private int _disposed;

        public OneShotTimerHandle(Action callback)
        {
            _callback = callback;
        }

        public void Start(TimeSpan dueTime)
        {
            _timer = new System.Threading.Timer(OnTick, null, dueTime, Timeout.InfiniteTimeSpan);
        }

        private void OnTick(object? _)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Action? cb = Interlocked.Exchange(ref _callback, null);
            _timer?.Dispose();
            _timer = null;

            try
            {
                cb?.Invoke();
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _callback = null;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
