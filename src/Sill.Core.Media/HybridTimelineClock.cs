#nullable enable
using System;
using System.Diagnostics;
using Sill.Contracts;

namespace Sill.Core.Media;

/// <summary>
/// QPC playback clock. Reported and bridge samples take priority over native events,
/// followed by coarse UIA probes and finally stopwatch extrapolation.
/// </summary>
public sealed class HybridTimelineClock
{
    public const double DeadbandMs = 15.0;
    public const double DefaultSlewWindowMs = 500.0;
    public const double MaxSlewWindowMs = 2000.0;
    public const double MaxSlewRate = 0.05;
    public const double HardSeekSnapThresholdMs = 250.0;
    public const double NearUnityDriftClamp = 0.005;

    private readonly object _gate = new();

    private TrackKey _trackKey = new(string.Empty);
    private ClockAnchor _anchor = ClockAnchor.Empty;
    private long _revision;
    private long? _reportedDurationMs;
    private long? _eventLogDurationMs;
    private string? _playbackInstanceId;
    private double _playbackRate = 1;
    private long? _probedDurationMs;
    private long? _externalDurationMs;

    public ClockAnchor Current
    {
        get
        {
            lock (_gate)
            {
                return _anchor;
            }
        }
    }

    public long? EffectiveDurationMs
    {
        get
        {
            lock (_gate)
            {
                return GetEffectiveDurationUnsafe();
            }
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            ChangeTrackUnsafe(new TrackKey(string.Empty));
            _revision++;
            _anchor = new ClockAnchor(_revision, Stopwatch.GetTimestamp(), 0, 0, 0, 0, PlayState.Unknown, ClockQuality.Unknown);
        }
    }

    /// <summary>
    /// Updates clock state from SMTC session metadata, playback state, and optional reported timeline.
    /// Automatically engages Tier A when <paramref name="reportedDurationMs"/> &gt; 0, or Tier C Stopwatch fallback when omitted (stock cloudmusic.exe v3.1.43).
    /// </summary>
    public ClockAnchor OnSmtcUpdate(
        TrackKey trackKey,
        PlayState state,
        double? reportedPositionMs,
        long? reportedDurationMs,
        double reportedRate,
        long nowQpc)
    {
        lock (_gate)
        {
            bool hasValidKey = !string.IsNullOrEmpty(trackKey.Value);
            if (!hasValidKey)
            {
                ResetUnsafe(nowQpc);
                return _anchor;
            }

            bool trackChanged = !string.Equals(_trackKey.Value, trackKey.Value, StringComparison.Ordinal);
            if (trackChanged)
            {
                ChangeTrackUnsafe(trackKey);
            }
            else if (!reportedPositionMs.HasValue || reportedDurationMs is not > 0)
            {
                // SMTC state can precede both audio start and the end of the pause fade.
                if (_anchor.Quality == ClockQuality.EventLog) return _anchor;
                if (_anchor.Quality == ClockQuality.Bridge)
                {
                    if (state != PlayState.Unknown && state != _anchor.State)
                    {
                        ApplyPllUpdateUnsafe(_anchor.EvaluateMs(nowQpc), state == PlayState.Playing ? _playbackRate : 0,
                            state, ClockQuality.Bridge, true, HardSeekSnapThresholdMs, nowQpc);
                    }
                    return _anchor;
                }
            }

            bool hasReportedTimeline = reportedDurationMs.HasValue && reportedDurationMs.Value > 0 && reportedPositionMs.HasValue;
            if (hasReportedTimeline)
            {
                _reportedDurationMs = reportedDurationMs;
                double clampedTarget = ClampPosition(reportedPositionMs!.Value, GetEffectiveDurationUnsafe());
                double effectiveRate = RememberRate(state, reportedRate);
                ApplyPllUpdateUnsafe(
                    targetPositionMs: clampedTarget,
                    effectiveRate: effectiveRate,
                    state: state,
                    quality: ClockQuality.Reported,
                    forceSnap: trackChanged || _anchor.Quality != ClockQuality.Reported,
                    hardSeekThresholdMs: HardSeekSnapThresholdMs,
                    nowQpc: nowQpc);
                return _anchor;
            }

            // Stock NetEase v3.1.43 path: SMTC omits timeline (EndTime == 0, Position == 0).
            // Clear any stale reported duration so UIA probed or external lyric duration takes over cleanly.
            _reportedDurationMs = null;
            double stopwatchRate = RememberRate(state, reportedRate);

            if (trackChanged || _anchor.Quality == ClockQuality.Unknown)
            {
                _revision++;
                _anchor = new ClockAnchor(
                    Revision: _revision,
                    AtQpc: nowQpc,
                    PositionMs: 0.0,
                    Rate: stopwatchRate,
                    SlewRate: 0.0,
                    SlewForMs: 0.0,
                    State: state,
                    Quality: ClockQuality.StopwatchAnchored);
                return _anchor;
            }

            // Preserve Tier B (Probed) quality across pause/resume on the same song so mid-song seeks aren't lost!
            ClockQuality preservedQuality = _anchor.Quality == ClockQuality.Probed
                ? ClockQuality.Probed
                : ClockQuality.StopwatchAnchored;

            if (_anchor.State != state || _anchor.Quality != preservedQuality || _anchor.Rate != stopwatchRate)
            {
                double currentPos = _anchor.EvaluateMs(nowQpc, AuthoritativeDurationMs);
                // If Stopped -> Playing on same track, restart from 0
                if (_anchor.State == PlayState.Stopped && state == PlayState.Playing)
                {
                    currentPos = 0.0;
                }

                _revision++;
                _anchor = new ClockAnchor(
                    Revision: _revision,
                    AtQpc: nowQpc,
                    PositionMs: currentPos,
                    Rate: stopwatchRate,
                    SlewRate: 0.0,
                    SlewForMs: 0.0,
                    State: state,
                    Quality: preservedQuality);
                return _anchor;
            }

            return _anchor;
        }
    }

    public ClockAnchor OnEventLogTimeline(
        TrackKey trackKey, string? playbackInstanceId, PlayState state, double positionMs,
        long? durationMs, double rate, long eventQpc, bool forceSnap = false)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(trackKey.Value)) return _anchor;
            bool changed = _trackKey != trackKey;
            if (!changed && _anchor.Quality is ClockQuality.Reported or ClockQuality.Bridge) return _anchor;
            if (changed) ChangeTrackUnsafe(trackKey);

            if (!string.IsNullOrWhiteSpace(playbackInstanceId) && _playbackInstanceId != playbackInstanceId)
            {
                _playbackInstanceId = playbackInstanceId;
                _eventLogDurationMs = null;
                _probedDurationMs = null;
                forceSnap = true;
            }

            if (durationMs is > 0) _eventLogDurationMs = durationMs;
            ApplyPllUpdateUnsafe(ClampPosition(positionMs, _eventLogDurationMs), RememberRate(state, rate),
                state, ClockQuality.EventLog, changed || forceSnap || _anchor.Quality != ClockQuality.EventLog,
                HardSeekSnapThresholdMs, eventQpc);
            return _anchor;
        }
    }

    internal void UpdateEventLogDuration(TrackKey key, long durationMs)
    {
        lock (_gate)
        {
            if (_trackKey == key && _anchor.Quality == ClockQuality.EventLog) _eventLogDurationMs = durationMs;
        }
    }

    // Only explicit loss of the log (exit, rotation without a seed, opt-out) relinquishes its clock.
    internal void ReleaseEventLog(long nowQpc)
    {
        lock (_gate)
        {
            if (_anchor.Quality != ClockQuality.EventLog) return;
            _anchor = new ClockAnchor(++_revision, nowQpc, _anchor.EvaluateMs(nowQpc, AuthoritativeDurationMs),
                _anchor.Rate, 0, 0, _anchor.State, ClockQuality.StopwatchAnchored);
            _eventLogDurationMs = null;
            _playbackInstanceId = null;
        }
    }

    /// <summary>
    /// Tier B update from the shallow time-boxed NetEase UIA progress probe (or Tier A+ localhost bridge).
    /// </summary>
    public ClockAnchor OnProbedTimeline(
        TrackKey trackKey,
        double probedPositionMs,
        long? probedDurationMs,
        long nowQpc,
        ClockQuality quality = ClockQuality.Probed)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(trackKey.Value) ||
                !string.Equals(_trackKey.Value, trackKey.Value, StringComparison.Ordinal))
            {
                return _anchor;
            }

            // Do not downgrade Tier A Reported timeline with coarse 1s UIA probes
            if (quality is not (ClockQuality.Probed or ClockQuality.Bridge) ||
                (quality == ClockQuality.Probed && _anchor.Quality is ClockQuality.Reported or ClockQuality.Bridge or ClockQuality.EventLog))
            {
                return _anchor;
            }

            if (probedDurationMs.HasValue && probedDurationMs.Value > 0)
            {
                if (quality == ClockQuality.Bridge) _reportedDurationMs = probedDurationMs;
                else _probedDurationMs = probedDurationMs;
            }

            double clampedTarget = ClampPosition(probedPositionMs, AuthoritativeDurationMs);
            double effectiveRate = _anchor.State == PlayState.Playing ? _playbackRate : 0.0;

            // Allow 1-second UIA label quantization inside its deadband.
            double seekSnapThreshold = quality == ClockQuality.Bridge ? HardSeekSnapThresholdMs : 1200.0;
            double deadband = quality == ClockQuality.Bridge ? DeadbandMs : 450.0;

            ApplyPllUpdateUnsafe(
                targetPositionMs: clampedTarget,
                effectiveRate: effectiveRate,
                state: _anchor.State,
                quality: quality,
                forceSnap: _anchor.Quality == ClockQuality.Unknown,
                hardSeekThresholdMs: seekSnapThreshold,
                nowQpc: nowQpc,
                customDeadbandMs: deadband);

            return _anchor;
        }
    }

    /// <summary>
    /// Immediate optimistic seek update when ExecuteAsync(MediaAction.Seek) is dispatched.
    /// </summary>
    public ClockAnchor OnExplicitSeek(double targetPositionMs, long nowQpc) =>
        OnExplicitSeek(expectedTrackKey: null, targetPositionMs, nowQpc);

    public ClockAnchor OnExplicitSeek(TrackKey? expectedTrackKey, double targetPositionMs, long nowQpc)
    {
        lock (_gate)
        {
            if (_anchor.Quality == ClockQuality.Unknown)
            {
                return _anchor;
            }

            if (expectedTrackKey is not null &&
                !string.Equals(_trackKey.Value, expectedTrackKey.Value, StringComparison.Ordinal))
            {
                return _anchor;
            }

            double clamped = ClampPosition(targetPositionMs, AuthoritativeDurationMs);
            double rate = _anchor.State == PlayState.Playing ? (_anchor.Rate > 0 ? _anchor.Rate : 1.0) : 0.0;
            _revision++;
            _anchor = new ClockAnchor(
                Revision: _revision,
                AtQpc: nowQpc,
                PositionMs: clamped,
                Rate: rate,
                SlewRate: 0.0,
                SlewForMs: 0.0,
                State: _anchor.State,
                Quality: _anchor.Quality);
            return _anchor;
        }
    }

    /// <summary>
    /// Records external track duration (e.g. from resolved LyricDocument.InferredDurationMs) to clamp Tier C Stopwatch extrapolation.
    /// Returns true when the new soft limit clips the current reading. The underlying clock keeps running.
    /// </summary>
    public bool NotifyExternalDuration(TrackKey key, long inferredDurationMs, long nowQpc, out ClockAnchor updatedAnchor)
    {
        lock (_gate)
        {
            if (inferredDurationMs <= 0 ||
                string.IsNullOrEmpty(key.Value) ||
                !string.Equals(_trackKey.Value, key.Value, StringComparison.Ordinal))
            {
                updatedAnchor = _anchor;
                return false;
            }

            bool changed = _externalDurationMs != inferredDurationMs;
            _externalDurationMs = inferredDurationMs;
            updatedAnchor = _anchor;
            return changed && AuthoritativeDurationMs is null && _anchor.EvaluateMs(nowQpc) > inferredDurationMs;
        }
    }

    private void ApplyPllUpdateUnsafe(
        double targetPositionMs,
        double effectiveRate,
        PlayState state,
        ClockQuality quality,
        bool forceSnap,
        double hardSeekThresholdMs,
        long nowQpc,
        double customDeadbandMs = DeadbandMs)
    {
        long? durationClamp = AuthoritativeDurationMs;
        double predictedMs = _anchor.EvaluateMs(nowQpc, durationClamp);
        double errorMs = targetPositionMs - predictedMs;
        double absErrorMs = Math.Abs(errorMs);

        bool stateChanged = _anchor.State != state;
        bool rateChanged = Math.Abs(_anchor.Rate - effectiveRate) > 1e-4;
        bool qualityChanged = _anchor.Quality != quality;

        if (forceSnap || state != PlayState.Playing || absErrorMs > hardSeekThresholdMs ||
            (absErrorMs > customDeadbandMs && absErrorMs > MaxSlewWindowMs * MaxSlewRate))
        {
            // Avoid redundant revision bumps if paused at the exact same millisecond
            if (!forceSnap &&
                !stateChanged &&
                !rateChanged &&
                !qualityChanged &&
                absErrorMs <= customDeadbandMs)
            {
                return;
            }

            _revision++;
            _anchor = new ClockAnchor(
                Revision: _revision,
                AtQpc: nowQpc,
                PositionMs: targetPositionMs,
                Rate: state == PlayState.Playing ? effectiveRate : 0.0,
                SlewRate: 0.0,
                SlewForMs: 0.0,
                State: state,
                Quality: quality);
            return;
        }

        // Playing with small error inside deadband: preserve monotonic continuity without bumping revision
        if (absErrorMs <= customDeadbandMs)
        {
            if (stateChanged || rateChanged || qualityChanged)
            {
                _revision++;
                _anchor = new ClockAnchor(
                    Revision: _revision,
                    AtQpc: nowQpc,
                    PositionMs: predictedMs,
                    Rate: effectiveRate,
                    SlewRate: 0.0,
                    SlewForMs: 0.0,
                    State: state,
                    Quality: quality);
            }

            return;
        }

        // Bounded phase slew (|SlewRate| <= 5%) starting seamlessly from predictedMs with zero frame jump
        double desiredSlewRate = errorMs / DefaultSlewWindowMs;
        double clampedSlewRate = Math.Clamp(desiredSlewRate, -MaxSlewRate, MaxSlewRate);
        double slewWindowMs = Math.Min(MaxSlewWindowMs, Math.Abs(errorMs / clampedSlewRate));

        _revision++;
        _anchor = new ClockAnchor(
            Revision: _revision,
            AtQpc: nowQpc,
            PositionMs: predictedMs,
            Rate: effectiveRate,
            SlewRate: clampedSlewRate,
            SlewForMs: slewWindowMs,
            State: state,
            Quality: quality);
    }

    private double RememberRate(PlayState state, double reportedRate)
    {
        if (state != PlayState.Playing) return 0;
        if (double.IsFinite(reportedRate) && reportedRate > 0) _playbackRate = NormalizeRate(reportedRate);
        return _playbackRate;
    }

    private static double NormalizeRate(double reportedRate)
    {
        // Clamp near-unity clock jitter within ±0.5% while allowing deliberate 1.25x/1.5x/2.0x speeds
        if (Math.Abs(reportedRate - 1.0) <= 0.05)
        {
            return Math.Clamp(reportedRate, 1.0 - NearUnityDriftClamp, 1.0 + NearUnityDriftClamp);
        }

        return Math.Clamp(reportedRate, 0.25, 4.0);
    }

    private static double ClampPosition(double positionMs, long? durationMs)
    {
        if (double.IsNaN(positionMs) || double.IsInfinity(positionMs) || positionMs < 0.0)
        {
            return 0.0;
        }

        if (durationMs.HasValue && durationMs.Value > 0 && positionMs > durationMs.Value)
        {
            return durationMs.Value;
        }

        return positionMs;
    }

    private long? AuthoritativeDurationMs => _reportedDurationMs ?? _eventLogDurationMs ?? _probedDurationMs;
    private long? GetEffectiveDurationUnsafe() => AuthoritativeDurationMs ?? _externalDurationMs;

    private void ResetUnsafe(long nowQpc)
    {
        if (_anchor.Quality == ClockQuality.Unknown && _anchor.State == PlayState.Unknown)
        {
            return;
        }

        ChangeTrackUnsafe(new TrackKey(string.Empty));
        _revision++;
        _anchor = new ClockAnchor(_revision, nowQpc, 0, 0, 0, 0, PlayState.Unknown, ClockQuality.Unknown);
    }

    private void ChangeTrackUnsafe(TrackKey key)
    {
        _trackKey = key;
        _playbackInstanceId = null;
        _playbackRate = 1;
        _reportedDurationMs = _eventLogDurationMs = _probedDurationMs = _externalDurationMs = null;
    }
}
