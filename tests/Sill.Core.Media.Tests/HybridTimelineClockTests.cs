#nullable enable
using System;
using System.Diagnostics;
using Sill.Contracts;
using Sill.Core.Media;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class HybridTimelineClockTests
{
    private static long MsToTicks(double ms) =>
        (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);

    [Fact]
    public void TierC_StockNetEaseZeroTimeline_StopwatchAdvancesPausesResumesAndClamps()
    {
        var clock = new HybridTimelineClock();
        var key = new TrackKey("from the start|laufey");
        long t0 = 1_000_000_000L;

        // Stock cloudmusic.exe v3.1.43: EndTime == 0 => reportedPositionMs: null, reportedDurationMs: null
        ClockAnchor start = clock.OnSmtcUpdate(key, PlayState.Playing, null, null, 1.0, t0);
        Assert.Equal(ClockQuality.StopwatchAnchored, start.Quality);
        Assert.Equal(PlayState.Playing, start.State);
        Assert.Equal(0.0, start.EvaluateMs(t0), precision: 3);

        // Advance 12.5 seconds monotonically via QPC
        long t1 = t0 + MsToTicks(12_500);
        Assert.InRange(start.EvaluateMs(t1), 12_495.0, 12_505.0);

        // Pause at 12.5s
        ClockAnchor paused = clock.OnSmtcUpdate(key, PlayState.Paused, null, null, 1.0, t1);
        Assert.Equal(PlayState.Paused, paused.State);
        Assert.Equal(0.0, paused.Rate);

        // 10 seconds later while paused: remains frozen at 12.5s
        long t2 = t1 + MsToTicks(10_000);
        Assert.InRange(paused.EvaluateMs(t2), 12_495.0, 12_505.0);

        // Resume playing at t2 and advance another 5s -> ~17.5s
        ClockAnchor resumed = clock.OnSmtcUpdate(key, PlayState.Playing, null, null, 1.0, t2);
        long t3 = t2 + MsToTicks(5_000);
        Assert.InRange(resumed.EvaluateMs(t3), 17_490.0, 17_510.0);

        // External lyric duration arrives (e.g., 16_000ms) after clock already passed 17.5s -> clamps immediately!
        bool adjusted = clock.NotifyExternalDuration(key, 16_000, t3, out ClockAnchor clamped);
        Assert.True(adjusted);
        Assert.Equal(16_000.0, clamped.EvaluateMs(t3 + MsToTicks(3_000), clock.EffectiveDurationMs), precision: 2);
    }

    [Fact]
    public void TierA_SmtcPll_DeadbandBoundedSlewAndHardSeekSnap()
    {
        var clock = new HybridTimelineClock();
        var key = new TrackKey("song-a|artist-a");
        long t0 = 2_000_000_000L;

        ClockAnchor initial = clock.OnSmtcUpdate(key, PlayState.Playing, reportedPositionMs: 10_000.0, reportedDurationMs: 200_000L, reportedRate: 1.0, nowQpc: t0);
        Assert.Equal(ClockQuality.Reported, initial.Quality);

        // 1. 1s later, SMTC reports 11_008ms (+8ms inside 15ms deadband) -> zero Revision churn!
        long t1 = t0 + MsToTicks(1_000);
        ClockAnchor withinDeadband = clock.OnSmtcUpdate(key, PlayState.Playing, reportedPositionMs: 11_008.0, reportedDurationMs: 200_000L, reportedRate: 1.0, nowQpc: t1);
        Assert.Equal(initial.Revision, withinDeadband.Revision);

        // 2. 1s later (predicted 12_000ms), SMTC reports 12_040ms (+40ms error) -> bounded <=5% phase slew, zero frame jump at t2!
        long t2 = t1 + MsToTicks(1_000);
        ClockAnchor slewing = clock.OnSmtcUpdate(key, PlayState.Playing, reportedPositionMs: 12_040.0, reportedDurationMs: 200_000L, reportedRate: 1.0, nowQpc: t2);
        Assert.True(slewing.Revision > initial.Revision);
        Assert.InRange(slewing.EvaluateMs(t2), 11_999.0, 12_001.0); // Zero jump at t2!
        Assert.InRange(Math.Abs(slewing.SlewRate), 0.001, HybridTimelineClock.MaxSlewRate + 1e-6);

        // After slew window completes (t2 + 1000ms), position has smoothly converged to 13_040ms!
        long t3 = t2 + MsToTicks(1_000);
        Assert.InRange(slewing.EvaluateMs(t3), 13_039.0, 13_041.0);

        // 3. User drags seek bar to 95_000ms (> 250ms threshold) -> hard snap immediately!
        ClockAnchor snapped = clock.OnSmtcUpdate(key, PlayState.Playing, reportedPositionMs: 95_000.0, reportedDurationMs: 200_000L, reportedRate: 1.0, nowQpc: t3);
        Assert.Equal(0.0, snapped.SlewRate);
        Assert.Equal(95_000.0, snapped.EvaluateMs(t3), precision: 2);

        // 4. Near-unity rate jitter (1.015) clamps to +0.5% (1.005), while intentional 1.5x is preserved
        ClockAnchor clampedRate = clock.OnSmtcUpdate(key, PlayState.Playing, 95_000.0, 200_000L, reportedRate: 1.015, nowQpc: t3);
        Assert.Equal(1.005, clampedRate.Rate, precision: 4);

        ClockAnchor speed15x = clock.OnSmtcUpdate(key, PlayState.Playing, 95_000.0, 200_000L, reportedRate: 1.5, nowQpc: t3);
        Assert.Equal(1.5, speed15x.Rate, precision: 4);
    }

    [Fact]
    public void TierB_ProbedTimeline_CatchesNetEaseMidSongSeekAndSurvivesMinimizePauseResume()
    {
        var clock = new HybridTimelineClock();
        var key = new TrackKey("track|netease");
        long t0 = 5_000_000_000L;

        // Start on Tier C StopwatchAnchored (0ms)
        clock.OnSmtcUpdate(key, PlayState.Playing, null, null, 1.0, t0);

        // User seeks NetEase UI to 02:15 (135_000ms) / 03:45 (225_000ms)
        long tSeek = t0 + MsToTicks(3_000);
        ClockAnchor probed = clock.OnProbedTimeline(key, probedPositionMs: 135_000.0, probedDurationMs: 225_000L, nowQpc: tSeek);
        Assert.Equal(ClockQuality.Probed, probed.Quality);
        Assert.Equal(225_000L, clock.EffectiveDurationMs);
        Assert.Equal(135_000.0, probed.EvaluateMs(tSeek), precision: 2);

        // User minimizes NetEase to tray (no further probes) and pauses 10s later -> freezes at 145_000ms without losing Probed anchor!
        long tPause = tSeek + MsToTicks(10_000);
        ClockAnchor paused = clock.OnSmtcUpdate(key, PlayState.Paused, null, null, 1.0, tPause);
        Assert.Equal(ClockQuality.Probed, paused.Quality);
        Assert.InRange(paused.EvaluateMs(tPause + MsToTicks(5_000)), 144_990.0, 145_010.0);
    }

    [Fact]
    public void TimecodeParser_And_UiaCircuitBreaker_BehaveDeterministically()
    {
        Assert.True(TimecodeParser.TryParseTimePair("01:25 / 03:40", out ProbedProgress p1));
        Assert.Equal(85_000.0, p1.ElapsedMs);
        Assert.Equal(220_000L, p1.TotalDurationMs);

        Assert.True(TimecodeParser.TryParseTimePair("1:02:03/1:05:00", out ProbedProgress p2));
        Assert.Equal(3_723_000.0, p2.ElapsedMs);
        Assert.Equal(3_900_000L, p2.TotalDurationMs);

        Assert.True(TimecodeParser.TryConvertRangeValue(50.0, 0.0, 100.0, knownDurationMs: 200_000L, out ProbedProgress pPct));
        Assert.Equal(100_000.0, pPct.ElapsedMs, precision: 2);

        var breaker = new UiaCircuitBreaker();
        long now = 1_000_000_000L;
        Assert.True(breaker.CanAttempt("song-1", now));

        // 3 consecutive timeouts trip the circuit open even if track changes
        breaker.RecordFailureOrTimeout(now);
        breaker.RecordFailureOrTimeout(now);
        Assert.False(breaker.IsOpen(now));
        breaker.RecordFailureOrTimeout(now);
        Assert.True(breaker.IsOpen(now));
        Assert.False(breaker.CanAttempt("song-2", now + MsToTicks(1_000)));
        Assert.True(breaker.CanAttempt("song-2", now + MsToTicks(61_000)));

        // Recovery resets failure count; 5 empty reads back off on song-2 but reset immediately on song-3
        breaker.RecordSuccess();
        for (int i = 0; i < UiaCircuitBreaker.MaxConsecutiveEmptyReads; i++)
        {
            breaker.RecordEmptyRead(now);
        }

        Assert.False(breaker.CanAttempt("song-2", now + MsToTicks(1_000)));
        Assert.True(breaker.CanAttempt("song-3", now + MsToTicks(1_000)));
    }

    [Fact]
    public void ReportedToZeroTimelineFallback_And_SingleTrackLoopWrap_And_StaleSeekGuard()
    {
        var clock = new HybridTimelineClock();
        var keyA = new TrackKey("loop-song|artist");
        var keyB = new TrackKey("next-song|artist");
        long t0 = 8_000_000_000L;

        // 1. Start with Reported timeline (duration = 180_000ms, pos = 30_000ms), then SMTC drops timeline to zero at t0 + 5s:
        clock.OnSmtcUpdate(keyA, PlayState.Playing, reportedPositionMs: 30_000.0, reportedDurationMs: 180_000L, reportedRate: 1.0, nowQpc: t0);
        Assert.Equal(ClockQuality.Reported, clock.Current.Quality);
        Assert.Equal(180_000L, clock.EffectiveDurationMs);

        long tDrop = t0 + MsToTicks(5_000);
        ClockAnchor fallback = clock.OnSmtcUpdate(keyA, PlayState.Playing, reportedPositionMs: null, reportedDurationMs: null, reportedRate: 1.0, nowQpc: tDrop);
        Assert.Equal(ClockQuality.StopwatchAnchored, fallback.Quality);
        Assert.Null(clock.EffectiveDurationMs); // Stale reported duration cleared so external duration can take over!
        Assert.InRange(fallback.EvaluateMs(tDrop), 34_990.0, 35_010.0);

        // 2. External duration (100_000ms, which may be last lyric timestamp before an instrumental outro) clamps cleanly
        // without falsely wrapping back to 0:00 mid-outro; explicit Stopped -> Playing restart resets cleanly to 0!
        clock.NotifyExternalDuration(keyA, 100_000L, tDrop, out _);
        long tPastEnd = tDrop + MsToTicks(67_000); // 35_000 + 67_000 = 102_000ms
        ClockAnchor outroSteady = clock.OnSmtcUpdate(keyA, PlayState.Playing, reportedPositionMs: null, reportedDurationMs: null, reportedRate: 1.0, nowQpc: tPastEnd);
        Assert.Equal(100_000.0, outroSteady.EvaluateMs(tPastEnd, clock.EffectiveDurationMs), precision: 2);

        clock.OnSmtcUpdate(keyA, PlayState.Stopped, reportedPositionMs: null, reportedDurationMs: null, reportedRate: 1.0, nowQpc: tPastEnd);
        ClockAnchor restarted = clock.OnSmtcUpdate(keyA, PlayState.Playing, reportedPositionMs: null, reportedDurationMs: null, reportedRate: 1.0, nowQpc: tPastEnd);
        Assert.Equal(0.0, restarted.EvaluateMs(tPastEnd, clock.EffectiveDurationMs), precision: 2);

        // 3. Stale seek targeting old keyB is ignored when active track is keyA
        long revBefore = clock.Current.Revision;
        ClockAnchor ignoredSeek = clock.OnExplicitSeek(keyB, targetPositionMs: 50_000.0, nowQpc: tPastEnd);
        Assert.Equal(revBefore, ignoredSeek.Revision);
    }

    [Fact]
    public void ProgressSliderValidator_RejectsVolumeSliders_AcceptsSeekSliders()
    {
        // Volume sliders (0..100 or labeled volume/音量) must NEVER be misinterpreted as 50% song progress!
        Assert.False(NetEaseUiaProgressProbe.IsValidProgressSliderCandidate("volumeSlider", "音量", 0, 100, knownDurationMs: 200_000));
        Assert.False(NetEaseUiaProgressProbe.IsValidProgressSliderCandidate(null, null, 0, 100, knownDurationMs: 200_000));
        Assert.False(NetEaseUiaProgressProbe.IsValidProgressSliderCandidate(null, null, 0, 1.0, knownDurationMs: 200_000));

        // Explicit progress/seek sliders are accepted, even with 0..100 range
        Assert.True(NetEaseUiaProgressProbe.IsValidProgressSliderCandidate("playProgress", "播放进度", 0, 100, knownDurationMs: 200_000));

        // Unlabeled slider whose maximum matches known track duration in seconds (215s) is accepted
        Assert.True(NetEaseUiaProgressProbe.IsValidProgressSliderCandidate(null, null, 0, 215, knownDurationMs: 215_000));
    }
}
