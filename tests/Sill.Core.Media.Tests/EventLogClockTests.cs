using System.Diagnostics;
using Sill.Contracts;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class EventLogClockTests
{
    private readonly HybridTimelineClock _clock = new();
    private readonly TrackKey _key = new("song");
    private static long Second => Stopwatch.Frequency;

    [Fact]
    public void EventLogOverridesProbeAndSurvivesEmptySmtcUntilReported()
    {
        _clock.OnSmtcUpdate(_key, PlayState.Playing, null, null, 1, 0);
        _clock.OnProbedTimeline(_key, 1000, 220000, Second);
        var pending = _clock.OnEventLogTimeline(_key, "1_A", PlayState.Paused, 0, 215573, 1.5, Second);
        Assert.Equal(ClockQuality.EventLog, pending.Quality);
        Assert.Same(pending, _clock.OnSmtcUpdate(_key, PlayState.Playing, null, null, 1, 2 * Second));
        Assert.Equal(0, pending.EvaluateMs(3 * Second));
        var live = _clock.OnEventLogTimeline(_key, "1_A", PlayState.Playing, 0, null, 1.5, 3 * Second);
        Assert.Same(live, _clock.OnSmtcUpdate(_key, PlayState.Paused, null, null, 1, 4 * Second));
        Assert.Same(live, _clock.OnProbedTimeline(_key, 99000, 220000, 4 * Second));
        Assert.Equal(1500, live.EvaluateMs(4 * Second));
        Assert.False(_clock.NotifyExternalDuration(_key, 50, 4 * Second, out _));
        Assert.Equal(215573, _clock.EffectiveDurationMs);
        var reported = _clock.OnSmtcUpdate(_key, PlayState.Playing, 50000, 300000, 1.25, 5 * Second);
        Assert.Equal(ClockQuality.Reported, reported.Quality);
        Assert.Equal(1.25, reported.Rate);
        Assert.Same(reported, _clock.OnEventLogTimeline(_key, "1_B", PlayState.Playing, 0, 1, 1, 6 * Second));
        Assert.Same(reported, _clock.OnProbedTimeline(_key, 123, 1, 6 * Second));
        Assert.False(_clock.NotifyExternalDuration(_key, 10, 6 * Second, out _));
        Assert.Equal(300000, _clock.EffectiveDurationMs);
    }

    [Fact]
    public void BridgePreservesSpeedAndDurationAcrossEmptySmtcStateChanges()
    {
        _clock.OnSmtcUpdate(_key, PlayState.Playing, null, null, 1.5, 0);
        var bridge = _clock.OnProbedTimeline(_key, 5000, 150000, Second, ClockQuality.Bridge);
        Assert.Equal(1.5, bridge.Rate);
        Assert.Same(bridge, _clock.OnEventLogTimeline(_key, "2_A", PlayState.Playing, 0, 900, 1, Second));
        Assert.Same(bridge, _clock.OnProbedTimeline(_key, 100, 10, Second));
        var pause = _clock.OnSmtcUpdate(_key, PlayState.Paused, null, null, 1, 2 * Second);
        Assert.Equal(ClockQuality.Bridge, pause.Quality);
        Assert.Equal(6500, pause.EvaluateMs(3 * Second));
        var resume = _clock.OnSmtcUpdate(_key, PlayState.Playing, null, null, 1, 4 * Second);
        Assert.Equal(1.5, resume.Rate);
        Assert.Equal(150000, _clock.EffectiveDurationMs);
        Assert.Equal(ClockQuality.StopwatchAnchored,
            _clock.OnSmtcUpdate(new("other"), PlayState.Playing, null, null, 1, 5 * Second).Quality);
        Assert.Null(_clock.EffectiveDurationMs);
    }

    [Fact]
    public void RepeatAndForcedSeekSnapInsideDeadband()
    {
        var first = _clock.OnEventLogTimeline(_key, "123_A", PlayState.Playing, 8, 200000, 1, Second);
        var repeat = _clock.OnEventLogTimeline(_key, "123_B", PlayState.Playing, 0, 200000, 1, Second);
        Assert.True(repeat.Revision > first.Revision);
        Assert.Equal(0, repeat.PositionMs);
        var seek = _clock.OnEventLogTimeline(_key, "123_B", PlayState.Playing, 1007, null, 1, 2 * Second, true);
        Assert.Equal(1007, seek.PositionMs);
        Assert.Equal(2 * Second, seek.AtQpc);
        _clock.ReleaseEventLog(3 * Second);
        Assert.Equal(ClockQuality.StopwatchAnchored, _clock.Current.Quality);
        Assert.Equal(2007, _clock.Current.PositionMs);
        Assert.Null(_clock.EffectiveDurationMs);
    }

    [Fact]
    public void ShortLyricDurationIsOnlyASoftClamp()
    {
        _clock.OnSmtcUpdate(_key, PlayState.Playing, null, null, 1, 0);
        Assert.True(_clock.NotifyExternalDuration(_key, 500, Second, out var anchor));
        Assert.Equal(1, anchor.Rate);
        Assert.Equal(500, anchor.EvaluateMs(2 * Second, _clock.EffectiveDurationMs));
        Assert.Equal(2000, anchor.EvaluateMs(2 * Second));
        _clock.OnProbedTimeline(_key, 2000, 150000, 2 * Second);
        Assert.False(_clock.NotifyExternalDuration(_key, 300, 3 * Second, out _));
        Assert.Equal(150000, _clock.EffectiveDurationMs);
        Assert.Equal(3000, _clock.Current.EvaluateMs(3 * Second, _clock.EffectiveDurationMs));
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(101, true)]
    [InlineData(-230, true)]
    [InlineData(1190, true)]
    public void PllCorrectionFitsTwoSecondsOrSnaps(int error, bool snap)
    {
        _clock.OnSmtcUpdate(_key, PlayState.Playing, 5000, 200000, 1, 0);
        var updated = _clock.OnSmtcUpdate(_key, PlayState.Playing, 6000 + error, 200000, 1, Second);
        Assert.InRange(updated.SlewForMs, 0, HybridTimelineClock.MaxSlewWindowMs);
        Assert.Equal(snap ? 6000 + error : 6000, updated.PositionMs);
        Assert.Equal(8000 + error, updated.EvaluateMs(3 * Second), 3);
    }

    [Fact]
    public void UiaLargeCorrectionCannotSlewForTwentySeconds()
    {
        _clock.OnSmtcUpdate(_key, PlayState.Playing, null, null, 1, 0);
        var probe = _clock.OnProbedTimeline(_key, 2199, 200000, Second);
        Assert.Equal(2199, probe.PositionMs);
        Assert.Equal(0, probe.SlewForMs);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(215573L, false)]
    [InlineData(999000L, true)]
    public void ThousandScaleRequiresMatchingKnownDuration(long? duration, bool accepted)
    {
        Assert.Equal(accepted, TimecodeParser.TryConvertRangeValue(200, 0, 1000, duration, out _));
        Assert.Equal(accepted, NetEaseUiaProgressProbe.IsValidProgressSliderCandidate("seek", "进度", 0, 1000, duration));
    }

    [Fact]
    public void InfLinkSessionBeatsStickyStockSession()
    {
        var stock = new SessionCandidate("stock", "cloudmusic.exe", "NetEase", PlayState.Playing, true, false, true);
        var link = stock with { SessionId = "link", HasReportedTimeline = true, IsSystemCurrent = false };
        Assert.Equal(link, SessionSelector.SelectBest([stock, link], MediaSettings.CreateDefault(), stock.SessionId));
    }

    [Fact]
    public void GenreRequiresACompleteNcmIdentifier()
    {
        Assert.Equal(new SourceRef(LyricProvider.NetEase, "29718183"),
            GsmtcMediaSessionService.ParseNetEaseGenre(["pop", "NCM-29718183"]));
        Assert.Null(GsmtcMediaSessionService.ParseNetEaseGenre(["NCM-", "prefixNCM-3", "NCM-4_x", "NCM-１２", "NCM-0"]));
        Assert.Null(GsmtcMediaSessionService.ParseNetEaseGenre(null));
    }
}
