#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sill.Core.Media;

public readonly record struct ProbedProgress(double ElapsedMs, long? TotalDurationMs);

public static class TimecodeParser
{
    /// <summary>
    /// Parses "01:23 / 03:45", "01:23/03:45", "1:02:03 / 1:05:00", or standalone "01:23" timecode strings.
    /// </summary>
    public static bool TryParseTimePair(string? text, out ProbedProgress progress)
    {
        progress = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        int slash = span.IndexOf('/');
        if (slash > 0 && slash + 1 < span.Length)
        {
            ReadOnlySpan<char> left = span[..slash].Trim();
            ReadOnlySpan<char> right = span[(slash + 1)..].Trim();
            if (TryParseSingleTimecodeMs(left, out long elapsedMs) &&
                TryParseSingleTimecodeMs(right, out long totalMs) &&
                totalMs > 0 &&
                elapsedMs >= 0 &&
                elapsedMs <= totalMs + 2000)
            {
                progress = new ProbedProgress(Math.Min(elapsedMs, totalMs), totalMs);
                return true;
            }
        }

        return false;
    }

    public static bool TryParseSingleTimecodeMs(ReadOnlySpan<char> token, out long milliseconds)
    {
        milliseconds = 0;
        token = token.Trim();
        if (token.Length is < 4 or > 10)
        {
            return false;
        }

        int firstColon = token.IndexOf(':');
        if (firstColon <= 0 || firstColon + 1 >= token.Length)
        {
            return false;
        }

        ReadOnlySpan<char> rest = token[(firstColon + 1)..];
        int secondColon = rest.IndexOf(':');
        if (secondColon < 0)
        {
            if (!int.TryParse(token[..firstColon], NumberStyles.None, CultureInfo.InvariantCulture, out int mm) ||
                !int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int ss) ||
                ss >= 60 || mm > 999)
            {
                return false;
            }

            milliseconds = ((long)mm * 60L + ss) * 1000L;
            return true;
        }

        if (secondColon == 0 || secondColon + 1 >= rest.Length)
        {
            return false;
        }

        if (!int.TryParse(token[..firstColon], NumberStyles.None, CultureInfo.InvariantCulture, out int hh) ||
            !int.TryParse(rest[..secondColon], NumberStyles.None, CultureInfo.InvariantCulture, out int mins) ||
            !int.TryParse(rest[(secondColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int secs) ||
            mins >= 60 || secs >= 60 || hh > 48)
        {
            return false;
        }

        milliseconds = (((long)hh * 3600L) + ((long)mins * 60L) + secs) * 1000L;
        return true;
    }

    internal static bool IsGenericThousandScale(double span, long? knownDurationMs) =>
        Math.Abs(span - 1000) < 0.5 &&
        (knownDurationMs is null || Math.Abs(knownDurationMs.Value / 1000.0 - span) > 2.5);

    public static bool TryConvertRangeValue(
        double value,
        double minimum,
        double maximum,
        long? knownDurationMs,
        out ProbedProgress progress)
    {
        progress = default;
        if (double.IsNaN(value) || double.IsInfinity(value) ||
            double.IsNaN(maximum) || double.IsInfinity(maximum) ||
            maximum <= minimum)
        {
            return false;
        }

        double span = maximum - minimum;
        if (IsGenericThousandScale(span, knownDurationMs)) return false;
        double normalizedOffset = Math.Clamp(value - minimum, 0.0, span);

        // Case 1: Slider reports milliseconds directly (e.g. max = 215000)
        if (span >= 15_000.0 && span <= 86_400_000.0)
        {
            long totalMs = (long)Math.Round(span);
            progress = new ProbedProgress(normalizedOffset, totalMs);
            return true;
        }

        // Case 2: Slider reports seconds directly (e.g. max = 215.4, when not exact 100.0 percent)
        if (span > 100.5 && span < 15_000.0)
        {
            long totalMs = (long)Math.Round(span * 1000.0);
            progress = new ProbedProgress(normalizedOffset * 1000.0, totalMs);
            return true;
        }

        // Case 3: Normalized [0..1] or [0..100] percentage slider requires knownDurationMs
        if ((Math.Abs(span - 1.0) < 1e-3 || Math.Abs(span - 100.0) < 1e-2) &&
            knownDurationMs.HasValue && knownDurationMs.Value > 0)
        {
            double ratio = normalizedOffset / span;
            progress = new ProbedProgress(ratio * knownDurationMs.Value, knownDurationMs.Value);
            return true;
        }

        // Case 4: Short track in seconds (< 100s) when slider max matches knownDurationMs in seconds within ±2s
        if (span >= 5.0 && span <= 100.5 && knownDurationMs.HasValue && knownDurationMs.Value > 0)
        {
            double knownSec = knownDurationMs.Value / 1000.0;
            if (Math.Abs(span - knownSec) <= 2.5)
            {
                progress = new ProbedProgress(normalizedOffset * 1000.0, (long)Math.Round(span * 1000.0));
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Protects stock NetEase CEF processes from UIA stalls or unproductive polling:
/// - Trips open for 60s..300s after 3 consecutive &gt;15ms timeouts or COM failures.
/// - Cooldowns for 30s after 5 consecutive empty shallow reads on the same HWND/track.
/// </summary>
public sealed class UiaCircuitBreaker
{
    public const int MaxConsecutiveFailures = 3;
    public const int MaxConsecutiveEmptyReads = 5;
    private static readonly double BaseCooldownMs = 60_000.0;
    private static readonly double MaxCooldownMs = 300_000.0;
    private static readonly double EmptyReadBackoffMs = 30_000.0;

    private int _consecutiveFailures;
    private int _tripCount;
    private int _consecutiveEmptyReads;
    private long _openUntilQpc;
    private string _lastTrackToken = string.Empty;

    public int ConsecutiveFailures => _consecutiveFailures;
    public bool IsOpen(long nowQpc) => nowQpc < _openUntilQpc;

    public bool CanAttempt(string trackToken, long nowQpc)
    {
        if (!string.Equals(_lastTrackToken, trackToken, StringComparison.Ordinal))
        {
            _lastTrackToken = trackToken;
            // Reset empty-read backoff on track switch, but NEVER bypass hard timeout/error circuit trips
            if (_consecutiveFailures < MaxConsecutiveFailures)
            {
                _consecutiveEmptyReads = 0;
                _openUntilQpc = 0;
            }
        }

        return nowQpc >= _openUntilQpc;
    }

    public void RecordSuccess()
    {
        _consecutiveFailures = 0;
        _tripCount = 0;
        _consecutiveEmptyReads = 0;
        _openUntilQpc = 0;
    }

    public void RecordEmptyRead(long nowQpc)
    {
        _consecutiveFailures = 0;
        _consecutiveEmptyReads++;
        if (_consecutiveEmptyReads >= MaxConsecutiveEmptyReads)
        {
            _openUntilQpc = nowQpc + MsToQpcTicks(EmptyReadBackoffMs);
        }
    }

    public void RecordFailureOrTimeout(long nowQpc)
    {
        _consecutiveFailures++;
        if (_consecutiveFailures >= MaxConsecutiveFailures)
        {
            _tripCount = Math.Min(_tripCount + 1, 4);
            double cooldownMs = Math.Min(MaxCooldownMs, BaseCooldownMs * (1 << (_tripCount - 1)));
            _openUntilQpc = nowQpc + MsToQpcTicks(cooldownMs);
        }
    }

    private static long MsToQpcTicks(double ms) =>
        (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);
}

/// <summary>
/// Strictly read-only, shallow, &lt;=15ms MTA time-boxed UIA progress probe for stock cloudmusic.exe (OrpheusBrowserHost).
/// Never invokes SetFocus, Invoke, or deep TreeScope_Descendants walks on Chrome_RenderWidgetHostHWND.
/// </summary>
public sealed class NetEaseUiaProgressProbe : IDisposable
{
    public const int TimeBoxMs = 15;
    private const int MaxShallowSiblings = 24;

    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_NamePropertyId = 30005;
    private const int UIA_AutomationIdPropertyId = 30011;
    private const int UIA_ClassNamePropertyId = 30012;
    private const int UIA_NativeWindowHandlePropertyId = 30020;
    private const int UIA_ValueValuePropertyId = 30045;
    private const int UIA_RangeValueValuePropertyId = 30047;
    private const int UIA_RangeValueMinimumPropertyId = 30049;
    private const int UIA_RangeValueMaximumPropertyId = 30050;

    private static readonly Guid CLSID_CUIAutomation8 = new("E22AD333-B25F-460C-83D0-0581107395C9");
    private static readonly Guid CLSID_CUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
    private static readonly Guid IID_IUIAutomation = new("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");

    private readonly UiaCircuitBreaker _breaker = new();
    private readonly BlockingCollection<ProbeWorkItem> _queue = new(boundedCapacity: 2);
    private readonly ManualResetEventSlim _initialized = new(false);
    private readonly Thread _mtaWorker;
    private volatile bool _disposed;

    public NetEaseUiaProgressProbe()
    {
        _mtaWorker = new Thread(RunMtaLoop)
        {
            Name = "Sill.NetEaseUiaProbe",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        _mtaWorker.SetApartmentState(ApartmentState.MTA);
        _mtaWorker.Start();
    }

    public UiaCircuitBreaker CircuitBreaker => _breaker;

    public async Task<ProbedProgress?> TryProbeNetEaseAsync(
        string trackToken,
        long? knownDurationMs,
        CancellationToken cancel)
    {
        if (_disposed)
        {
            return null;
        }

        long nowQpc = Stopwatch.GetTimestamp();
        if (!_breaker.CanAttempt(trackToken, nowQpc))
        {
            return null;
        }

        nint hwnd = FindVisibleNetEaseWindow();
        if (hwnd == 0)
        {
            // Minimized to tray or hidden: zero UIA calls, let Tier C Stopwatch run seamlessly
            return null;
        }

        return await TryProbeWindowHandleAsync(hwnd, trackToken, knownDurationMs, cancel).ConfigureAwait(false);
    }

    internal bool WaitForInitializationForTests(int millisecondsTimeout = 500)
    {
        if (_disposed)
        {
            return false;
        }

        return _initialized.Wait(millisecondsTimeout);
    }

    internal async Task<ProbedProgress?> TryProbeWindowHandleAsync(
        nint hwnd,
        string trackToken,
        long? knownDurationMs,
        CancellationToken cancel)
    {
        if (_disposed || hwnd == 0 || !_initialized.IsSet)
        {
            return null;
        }

        long startQpc = Stopwatch.GetTimestamp();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeoutCts.CancelAfter(TimeBoxMs);

        var tcs = new TaskCompletionSource<ProbeOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new ProbeWorkItem(hwnd, knownDurationMs, startQpc, tcs);

        try
        {
            if (!_queue.TryAdd(item))
            {
                // Previous probe is still wedged on the MTA thread -> count as timeout
                _breaker.RecordFailureOrTimeout(Stopwatch.GetTimestamp());
                return null;
            }

            ProbeOutcome outcome = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            long doneQpc = Stopwatch.GetTimestamp();

            if (outcome.TimedOutOrFailed)
            {
                _breaker.RecordFailureOrTimeout(doneQpc);
                return null;
            }

            if (outcome.Progress.HasValue)
            {
                _breaker.RecordSuccess();
                return outcome.Progress.Value;
            }

            _breaker.RecordEmptyRead(doneQpc);
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            // Exceeded strict 15ms time-box!
            _breaker.RecordFailureOrTimeout(Stopwatch.GetTimestamp());
            return null;
        }
    }

    public static nint FindVisibleNetEaseWindow()
    {
        nint hwnd = FindWindowW("OrpheusBrowserHost", null);
        if (hwnd == 0)
        {
            return 0;
        }

        if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            return 0;
        }

        return hwnd;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _queue.CompleteAdding();
        }
        catch
        {
            // Ignore race if already completed
        }

        bool exited = Thread.CurrentThread != _mtaWorker && _mtaWorker.Join(millisecondsTimeout: 200);
        if (exited)
        {
            _queue.Dispose();
            _initialized.Dispose();
        }
    }

    private unsafe void RunMtaLoop()
    {
        void* automation = null;
        void* controlWalker = null;
        void* rawWalker = null;
        bool initSignaled = false;

        try
        {
            Guid iid = IID_IUIAutomation;
            Guid clsid8 = CLSID_CUIAutomation8;
            int hr = CoCreateInstance(&clsid8, null, 1 /* CLSCTX_INPROC_SERVER */, &iid, &automation);
            if (hr < 0 || automation == null)
            {
                Guid clsid7 = CLSID_CUIAutomation;
                hr = CoCreateInstance(&clsid7, null, 1, &iid, &automation);
            }

            if (hr >= 0 && automation != null)
            {
                // One-time warmup of UIAutomationCore + oleacc HWND provider before any 15ms probe timer starts
                nint desktopHwnd = GetDesktopWindow();
                if (desktopHwnd != 0)
                {
                    void* warmElem = null;
                    var elemFromHwnd = (delegate* unmanaged[Stdcall]<void*, nint, void**, int>)(*(void***)automation)[6];
                    if (elemFromHwnd(automation, desktopHwnd, &warmElem) >= 0 && warmElem != null)
                    {
                        _ = ReadStringProperty(warmElem, UIA_ClassNamePropertyId);
                        ReleaseCom(warmElem);
                    }
                }

                var getControlWalker = (delegate* unmanaged[Stdcall]<void*, void**, int>)(*(void***)automation)[14];
                var getRawWalker = (delegate* unmanaged[Stdcall]<void*, void**, int>)(*(void***)automation)[16];
                getControlWalker(automation, &controlWalker);
                getRawWalker(automation, &rawWalker);
            }

            if (!_disposed)
            {
                _initialized.Set();
            }
            initSignaled = true;

            foreach (ProbeWorkItem work in _queue.GetConsumingEnumerable())
            {
                if (_disposed)
                {
                    work.Completion.TrySetResult(new ProbeOutcome(null, TimedOutOrFailed: false));
                    break;
                }

                // Drop stale queued requests immediately
                double queuedMs = (Stopwatch.GetTimestamp() - work.EnqueuedQpc) * 1000.0 / Stopwatch.Frequency;
                if (queuedMs > TimeBoxMs)
                {
                    work.Completion.TrySetResult(new ProbeOutcome(null, TimedOutOrFailed: true));
                    continue;
                }

                if (automation == null)
                {
                    work.Completion.TrySetResult(new ProbeOutcome(null, TimedOutOrFailed: true));
                    continue;
                }

                ProbeOutcome outcome = ProbeShallowOnMta(automation, controlWalker, rawWalker, work.Hwnd, work.KnownDurationMs);
                work.Completion.TrySetResult(outcome);
            }
        }
        catch
        {
            if (!initSignaled && !_disposed)
            {
                try { _initialized.Set(); } catch { }
            }
        }
        finally
        {
            if (rawWalker != null)
            {
                ReleaseCom(rawWalker);
            }

            if (controlWalker != null)
            {
                ReleaseCom(controlWalker);
            }

            if (automation != null)
            {
                ReleaseCom(automation);
            }
        }
    }

    private static unsafe ProbeOutcome ProbeShallowOnMta(void* automation, void* controlWalker, void* rawWalker, nint hwnd, long? knownDurationMs)
    {
        long startQpc = Stopwatch.GetTimestamp();
        long deadlineQpc = startQpc + (long)(TimeBoxMs * Stopwatch.Frequency / 1000.0);

        void* rootElement = null;
        try
        {
            // IUIAutomation::ElementFromHandle is vtable slot 6
            var elementFromHandle = (delegate* unmanaged[Stdcall]<void*, nint, void**, int>)(*(void***)automation)[6];
            int hr = elementFromHandle(automation, hwnd, &rootElement);
            if (hr < 0 || rootElement == null)
            {
                return new ProbeOutcome(null, TimedOutOrFailed: true);
            }

            // 1. Inspect root element itself (strictly TreeScope_Element)
            if (TryExtractElementProgress(rootElement, knownDurationMs, out ProbedProgress progress, out _))
            {
                return new ProbeOutcome(progress, TimedOutOrFailed: false);
            }

            void* activeWalker = controlWalker != null ? controlWalker : rawWalker;
            if (Stopwatch.GetTimestamp() >= deadlineQpc || activeWalker == null)
            {
                return new ProbeOutcome(null, TimedOutOrFailed: Stopwatch.GetTimestamp() >= deadlineQpc);
            }

            // 2. Shallow immediate-children walk ONLY (depth == 1, NEVER descending into Chrome_RenderWidgetHostHWND!)
            var getFirstChild = (delegate* unmanaged[Stdcall]<void*, void*, void**, int>)(*(void***)activeWalker)[4];
            var getNextSibling = (delegate* unmanaged[Stdcall]<void*, void*, void**, int>)(*(void***)activeWalker)[6];

            long? standaloneElapsedCandidate = null;
            void* child = null;
            try
            {
                hr = getFirstChild(activeWalker, rootElement, &child);
                if ((hr < 0 || child == null) && rawWalker != null && rawWalker != activeWalker)
                {
                    if (child != null)
                    {
                        ReleaseCom(child);
                        child = null;
                    }

                    activeWalker = rawWalker;
                    getFirstChild = (delegate* unmanaged[Stdcall]<void*, void*, void**, int>)(*(void***)activeWalker)[4];
                    getNextSibling = (delegate* unmanaged[Stdcall]<void*, void*, void**, int>)(*(void***)activeWalker)[6];
                    hr = getFirstChild(activeWalker, rootElement, &child);
                }

                if (hr < 0)
                {
                    return new ProbeOutcome(null, TimedOutOrFailed: true);
                }

                int inspected = 0;
                while (child != null && inspected < MaxShallowSiblings)
                {
                    inspected++;
                    if (Stopwatch.GetTimestamp() >= deadlineQpc)
                    {
                        return new ProbeOutcome(null, TimedOutOrFailed: true);
                    }

                    // Skip Chromium renderer HWNDs completely to guarantee 0% renderer accessibility activation
                    string? childClass = ReadStringProperty(child, UIA_ClassNamePropertyId);
                    if (childClass is null ||
                        (!childClass.Contains("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase) &&
                         !childClass.Contains("CefBrowserWindow", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (TryExtractElementProgress(child, knownDurationMs, out ProbedProgress childProgress, out long? singleTimeMs))
                        {
                            return new ProbeOutcome(childProgress, TimedOutOrFailed: false);
                        }

                        if (singleTimeMs.HasValue)
                        {
                            if (!standaloneElapsedCandidate.HasValue)
                            {
                                standaloneElapsedCandidate = singleTimeMs.Value;
                            }
                            else if (singleTimeMs.Value >= standaloneElapsedCandidate.Value && singleTimeMs.Value > 0)
                            {
                                // Pair of adjacent shallow labels ("01:23" and "03:45")
                                return new ProbeOutcome(
                                    new ProbedProgress(standaloneElapsedCandidate.Value, singleTimeMs.Value),
                                    TimedOutOrFailed: false);
                            }
                        }
                    }

                    void* next = null;
                    getNextSibling(activeWalker, child, &next);
                    ReleaseCom(child);
                    child = next;
                }
            }
            finally
            {
                if (child != null)
                {
                    ReleaseCom(child);
                }
            }

            // 3. Direct non-renderer child HWND check (filters class in Win32 BEFORE calling ElementFromHandle!)
            if (Stopwatch.GetTimestamp() < deadlineQpc)
            {
                nint childHwnd = GetWindow(hwnd, 5 /* GW_CHILD */);
                var clsBuf = new StringBuilder(128);
                int hwndCount = 0;

                while (childHwnd != 0 && hwndCount < 16 && Stopwatch.GetTimestamp() < deadlineQpc)
                {
                    hwndCount++;
                    clsBuf.Clear();
                    GetClassNameW(childHwnd, clsBuf, clsBuf.Capacity);
                    string winCls = clsBuf.ToString();

                    if (!winCls.Contains("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase) &&
                        !winCls.Contains("CefBrowserWindow", StringComparison.OrdinalIgnoreCase) &&
                        !winCls.Contains("Intermediate D3D Window", StringComparison.OrdinalIgnoreCase))
                    {
                        void* childElem = null;
                        if (elementFromHandle(automation, childHwnd, &childElem) >= 0 && childElem != null)
                        {
                            try
                            {
                                if (TryExtractElementProgress(childElem, knownDurationMs, out ProbedProgress hwndProg, out long? singleMs))
                                {
                                    return new ProbeOutcome(hwndProg, TimedOutOrFailed: false);
                                }

                                if (singleMs.HasValue)
                                {
                                    if (!standaloneElapsedCandidate.HasValue)
                                    {
                                        standaloneElapsedCandidate = singleMs.Value;
                                    }
                                    else if (singleMs.Value >= standaloneElapsedCandidate.Value && singleMs.Value > 0)
                                    {
                                        return new ProbeOutcome(
                                            new ProbedProgress(standaloneElapsedCandidate.Value, singleMs.Value),
                                            TimedOutOrFailed: false);
                                    }
                                }
                            }
                            finally
                            {
                                ReleaseCom(childElem);
                            }
                        }
                    }

                    childHwnd = GetWindow(childHwnd, 2 /* GW_HWNDNEXT */);
                }
            }

            bool overBudget = Stopwatch.GetTimestamp() > deadlineQpc + (Stopwatch.Frequency / 200); // > +5ms grace
            return new ProbeOutcome(null, TimedOutOrFailed: overBudget);
        }
        catch
        {
            return new ProbeOutcome(null, TimedOutOrFailed: true);
        }
        finally
        {
            if (rootElement != null)
            {
                ReleaseCom(rootElement);
            }
        }
    }

    internal static bool IsValidProgressSliderCandidate(
        string? automationId,
        string? name,
        double minimum,
        double maximum,
        long? knownDurationMs)
    {
        if (double.IsNaN(maximum) || double.IsInfinity(maximum) || maximum <= minimum)
        {
            return false;
        }

        if (TimecodeParser.IsGenericThousandScale(maximum - minimum, knownDurationMs)) return false;

        // Explicitly reject volume / sound / speed / equalizer sliders
        if (ContainsAnyToken(automationId, "vol", "sound", "mute", "audio", "speed", "rate", "pitch", "音量", "声音", "静音", "倍速") ||
            ContainsAnyToken(name, "vol", "sound", "mute", "audio", "speed", "rate", "pitch", "音量", "声音", "静音", "倍速"))
        {
            return false;
        }

        bool hasProgressIdentity =
            ContainsAnyToken(automationId, "progress", "seek", "timeline", "trackbar", "playbar", "position", "time", "进度", "播放进度", "时长") ||
            ContainsAnyToken(name, "progress", "seek", "timeline", "position", "进度", "播放进度", "时长");

        if (hasProgressIdentity)
        {
            return true;
        }

        // Otherwise only accept an unlabeled slider if its span directly matches the known track duration (excluding generic 0..1 / 0..100 scales!)
        if (knownDurationMs.HasValue && knownDurationMs.Value > 0)
        {
            double span = maximum - minimum;
            if (Math.Abs(span - 1.0) < 1e-2 || Math.Abs(span - 100.0) < 0.5)
            {
                return false;
            }

            double knownSec = knownDurationMs.Value / 1000.0;
            if (Math.Abs(span - knownSec) <= 2.5)
            {
                return true;
            }

            if (knownDurationMs.Value >= 15_000 && Math.Abs(span - knownDurationMs.Value) <= 2500.0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAnyToken(string? source, params ReadOnlySpan<string> tokens)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        foreach (string token in tokens)
        {
            if (source.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static unsafe bool TryExtractElementProgress(
        void* element,
        long? knownDurationMs,
        out ProbedProgress progress,
        out long? standaloneTimecodeMs)
    {
        progress = default;
        standaloneTimecodeMs = null;

        string? name = ReadStringProperty(element, UIA_NamePropertyId);

        // Check RangeValue properties ONLY when validated as a genuine track progress slider (never a 50/100 volume slider!)
        if (TryReadDoubleProperty(element, UIA_RangeValueMaximumPropertyId, out double max) &&
            max > 0.0 &&
            TryReadDoubleProperty(element, UIA_RangeValueValuePropertyId, out double val))
        {
            TryReadDoubleProperty(element, UIA_RangeValueMinimumPropertyId, out double min);
            string? automationId = ReadStringProperty(element, UIA_AutomationIdPropertyId);
            if (IsValidProgressSliderCandidate(automationId, name, min, max, knownDurationMs) &&
                TimecodeParser.TryConvertRangeValue(val, min, max, knownDurationMs, out progress))
            {
                return true;
            }
        }

        // Check Name and Value strings for "mm:ss / mm:ss"
        if (TimecodeParser.TryParseTimePair(name, out progress))
        {
            return true;
        }

        string? valStr = ReadStringProperty(element, UIA_ValueValuePropertyId);
        if (TimecodeParser.TryParseTimePair(valStr, out progress))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(name) &&
            TimecodeParser.TryParseSingleTimecodeMs(name.AsSpan(), out long singleMs))
        {
            standaloneTimecodeMs = singleMs;
        }

        return false;
    }

    private static unsafe string? ReadStringProperty(void* element, int propertyId)
    {
        ComVariant v = default;
        try
        {
            // IUIAutomationElement::GetCurrentPropertyValue is vtable slot 10
            var getProp = (delegate* unmanaged[Stdcall]<void*, int, ComVariant*, int>)(*(void***)element)[10];
            int hr = getProp(element, propertyId, &v);
            if (hr < 0 || v.Vt != 8 /* VT_BSTR */ || v.PtrVal == 0)
            {
                return null;
            }

            return Marshal.PtrToStringBSTR(v.PtrVal);
        }
        finally
        {
            VariantClear(ref v);
        }
    }

    private static unsafe bool TryReadDoubleProperty(void* element, int propertyId, out double result)
    {
        result = 0.0;
        ComVariant v = default;
        try
        {
            var getProp = (delegate* unmanaged[Stdcall]<void*, int, ComVariant*, int>)(*(void***)element)[10];
            int hr = getProp(element, propertyId, &v);
            if (hr < 0)
            {
                return false;
            }

            if (v.Vt == 5 /* VT_R8 */)
            {
                result = v.DblVal;
                return true;
            }

            if (v.Vt == 4 /* VT_R4 */)
            {
                result = v.FltVal;
                return true;
            }

            if (v.Vt == 3 /* VT_I4 */)
            {
                result = v.IntVal;
                return true;
            }

            return false;
        }
        finally
        {
            VariantClear(ref v);
        }
    }

    private static unsafe void ReleaseCom(void* ptr)
    {
        if (ptr != null)
        {
            var release = (delegate* unmanaged[Stdcall]<void*, uint>)(*(void***)ptr)[2];
            release(ptr);
        }
    }

    private sealed record ProbeWorkItem(
        nint Hwnd,
        long? KnownDurationMs,
        long EnqueuedQpc,
        TaskCompletionSource<ProbeOutcome> Completion);

    private readonly record struct ProbeOutcome(ProbedProgress? Progress, bool TimedOutOrFailed);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct ComVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(2)] public ushort Reserved1;
        [FieldOffset(4)] public ushort Reserved2;
        [FieldOffset(6)] public ushort Reserved3;
        [FieldOffset(8)] public nint PtrVal;
        [FieldOffset(8)] public double DblVal;
        [FieldOffset(8)] public float FltVal;
        [FieldOffset(8)] public int IntVal;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern unsafe int CoCreateInstance(Guid* rclsid, void* pUnkOuter, uint dwClsContext, Guid* riid, void** ppv);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int VariantClear(ref ComVariant pvarg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetDesktopWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);
}
