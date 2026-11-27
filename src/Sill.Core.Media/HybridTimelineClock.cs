#nullable enable
using System;
using System.Diagnostics;
using Sill.Contracts;

namespace Sill.Core.Media;

/// <summary>
/// 3-Tier QPC-anchored playback clock estimator:
/// - Tier A (Reported / Bridge): PLL phase-slew when SMTC reports EndTime &gt; 0 (15ms deadband, ±5% bounded slew, &gt;250ms hard seek snap, ±0.5% near-unity drift clamp).
/// - Tier B (Probed): Read-only shallow UIA progress updates for stock NetEase v3.1.43 to catch mid-song seeks while preserving monotonic QPC extrapolation when minimized.
/// - Tier C (StopwatchAnchored): Zero-timeline monotonic QPC fallback anchored at track switch / play resume, clamped to NotifyExternalTrackDuration.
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
            _trackKey = new TrackKey(string.Empty);
            _reportedDurationMs = null;
            _probedDurationMs = null;
            _externalDurationMs = null;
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
                _trackKey = trackKey;
                _reportedDurationMs = null;
                _probedDurationMs = null;
                _externalDurationMs = null;
            }

            bool hasReportedTimeline = reportedDurationMs.HasValue && reportedDurationMs.Value > 0 && reportedPositionMs.HasValue;
            if (hasReportedTimeline)
            {
                _reportedDurationMs = reportedDurationMs;
                double clampedTarget = ClampPosition(reportedPositionMs!.Value, GetEffectiveDurationUnsafe());
                double effectiveRate = NormalizeRate(state, reportedRate);
                ApplyPllUpdateUnsafe(
                    targetPositionMs: clampedTarget,
                    effectiveRate: effectiveRate,
                    state: state,
                    quality: ClockQuality.Reported,
                    forceSnap: trackChanged || _anchor.Quality is ClockQuality.Unknown or ClockQuality.StopwatchAnchored,
                    hardSeekThresholdMs: HardSeekSnapThresholdMs,
                    nowQpc: nowQpc);
                return _anchor;
            }

            // Stock NetEase v3.1.43 path: SMTC omits timeline (EndTime == 0, Position == 0).
            // Clear any stale reported duration so UIA probed or external lyric duration takes over cleanly.
            _reportedDurationMs = null;
            double stopwatchRate = state == PlayState.Playing ? 1.0 : 0.0;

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

            long? effectiveDur = GetEffectiveDurationUnsafe();

            if (_anchor.State != state || _anchor.Quality != preservedQuality)
            {
                double currentPos = _anchor.EvaluateMs(nowQpc, effectiveDur);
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
            if (_anchor.Quality == ClockQuality.Reported && quality == ClockQuality.Probed)
            {
                return _anchor;
            }

            if (probedDurationMs.HasValue && probedDurationMs.Value > 0)
            {
                _probedDurationMs = probedDurationMs.Value;
            }

            double clampedTarget = ClampPosition(probedPositionMs, GetEffectiveDurationUnsafe());
            double effectiveRate = _anchor.State == PlayState.Playing ? 1.0 : 0.0;

            // UIA text labels often have 1-second quantization (~500-900ms rounding jitter).
            // Use a wider 1150ms snap threshold for coarse Probed updates unless transitioning from Stopwatch after a real seek,
            // while slewing small sub-second drift gently and snapping immediately on >= 1200ms user seeks!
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

            double clamped = ClampPosition(targetPositionMs, GetEffectiveDurationUnsafe());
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
    /// Returns true if the active ClockAnchor had already exceeded the clamp and was adjusted.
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

            _externalDurationMs = inferredDurationMs;
            long? effectiveDur = GetEffectiveDurationUnsafe();
            double rawCurrent = _anchor.EvaluateMs(nowQpc, clampDurationMs: null);
            if (effectiveDur.HasValue && rawCurrent > effectiveDur.Value)
            {
                _revision++;
                _anchor = new ClockAnchor(
                    Revision: _revision,
                    AtQpc: nowQpc,
                    PositionMs: effectiveDur.Value,
                    Rate: 0.0,
                    SlewRate: 0.0,
                    SlewForMs: 0.0,
                    State: _anchor.State,
                    Quality: _anchor.Quality);
                updatedAnchor = _anchor;
                return true;
            }

            updatedAnchor = _anchor;
            return false;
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
        long? durationClamp = GetEffectiveDurationUnsafe();
        double predictedMs = _anchor.EvaluateMs(nowQpc, durationClamp);
        double errorMs = targetPositionMs - predictedMs;
        double absErrorMs = Math.Abs(errorMs);

        bool stateChanged = _anchor.State != state;
        bool rateChanged = Math.Abs(_anchor.Rate - effectiveRate) > 1e-4;
        bool qualityChanged = _anchor.Quality != quality;

        if (forceSnap || state != PlayState.Playing || absErrorMs > hardSeekThresholdMs)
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

        // If error exceeds even MaxSlewWindowMs * MaxSlewRate (100ms), snap residual or extend up to hardSeekThresholdMs
        if (Math.Abs(clampedSlewRate * slewWindowMs) < absErrorMs)
        {
            slewWindowMs = Math.Abs(errorMs / clampedSlewRate);
        }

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

    private static double NormalizeRate(PlayState state, double reportedRate)
    {
        if (state != PlayState.Playing)
        {
            return 0.0;
        }

        if (double.IsNaN(reportedRate) || double.IsInfinity(reportedRate) || reportedRate <= 0.0)
        {
            return 1.0;
        }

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

    private long? GetEffectiveDurationUnsafe() =>
        _reportedDurationMs ?? _probedDurationMs ?? _externalDurationMs;

    private void ResetUnsafe(long nowQpc)
    {
        if (_anchor.Quality == ClockQuality.Unknown && _anchor.State == PlayState.Unknown)
        {
            return;
        }

        _trackKey = new TrackKey(string.Empty);
        _reportedDurationMs = null;
        _probedDurationMs = null;
        _externalDurationMs = null;
        _revision++;
        _anchor = new ClockAnchor(_revision, nowQpc, 0, 0, 0, 0, PlayState.Unknown, ClockQuality.Unknown);
    }
}
