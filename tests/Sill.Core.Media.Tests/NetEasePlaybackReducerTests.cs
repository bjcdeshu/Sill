using System.Diagnostics;
using Sill.Contracts;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class NetEasePlaybackReducerTests
{
    private readonly NetEasePlaybackReducer _player = new();
    private NetEasePlayback Active => Assert.IsType<NetEasePlayback>(_player.Current);
    private static long At(int ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);
    private void Send(int ms, string body) => _player.Apply(100, body, At(ms));
    private const string Load = "DoLoad:29718183_AT22KL change_track_type_: 0";
    private const string Play = "Play 29718183_AT22KL|resume|O3LINW";
    private const string State1 = "【playing】,\"native播放state\",1,\"29718183_AT22KL\"";
    private const string State2 = "【playing】,\"native播放state\",2,\"29718183_AT22KL\"";
    private const string Jank = "[audioplayer] NewPlaybackJank seek:0, jank_time:2,cur_progress:0";

    [Fact]
    public void Skip_WaitsForAudioAndIgnoresPreviousCallAndLateStop()
    {
        Send(0, "DoLoad:22652526_6ETVK2 change_track_type_: 0");
        Send(10, """【playing】,"playOneTrackInPlayingList",{"id":"29718183"}""");
        Send(20, """【playing】,"checkPlayPrivilege",{"id":"29718183","duration":215573,"name":"甲","artists":[{"name":"乙"}],"album":{"name":"丙"}}""");
        Send(30, "Stop:22652526_6ETVK2");
        Assert.Equal(PlayState.Stopped, Active.State);
        Send(40, Load);
        Send(50, """【playing】,"onPlayEnd handle reason",{"reason":"call","code":-1,"playedTime":0}""");
        Send(60, "Stop:22652526_6ETVK2");
        Send(2000, """【playing】,"native播放资源load完成，开始播放",{"bitrate":999,"songId":"29718183"}""");
        Assert.True(Active.PendingStart);
        Assert.Equal("29718183_AT22KL", Active.PlaybackInstanceId);
        Assert.Equal(215573, Active.Recording.DurationMs);
        Assert.Equal("丙", Active.Recording.Album);
        Assert.Equal(0, Active.EvaluateMs(At(4300)));
        Send(4303, Play);
        Assert.Equal(PlayState.Playing, Active.State);
        Assert.Equal(At(4303), Active.EventQpc);
        Send(4305, Jank);
        Send(4500, State1);
        Assert.Equal(At(4305), Active.EventQpc);
        Assert.Equal(1000, Active.EvaluateMs(At(5305)), 3);
        Send(5500, """【playing】,"onPlayEnd handle reason",{"reason":"end"}""");
        Assert.Equal(PlayState.Stopped, Active.State);
    }

    [Theory]
    [InlineData(Play)]
    [InlineData(Jank)]
    [InlineData(State1)]
    public void EachStartSignalWorksAlone(string start)
    {
        Send(0, Load);
        Send(4000, start);
        Assert.False(Active.PendingStart);
        Assert.Equal(100, Active.EvaluateMs(At(4100)), 3);
    }

    [Fact]
    public void Seek_RefinesOnActualAudioAndIgnoresBufferingPauses()
    {
        Send(0, Load);
        Send(10, Play);
        Send(30, """【playing】,"setPlayingPosition",192.8""");
        Assert.Equal(192800, Active.PositionMs, 3);
        Send(50, "DoSeek pos:192.8");
        Assert.Equal(At(50), Active.EventQpc);
        Send(60, "Enter buffering!");
        Send(70, "Pause");
        Send(80, """【playing】,"PlayerBuffering",1""");
        Assert.Equal(PlayState.Playing, Active.State);
        Send(366, "[audioplayer] NewPlaybackJank seek:1, jank_time:316,cur_progress:39896");
        Send(400, "Leave buffering!");
        Send(401, "Play");
        Send(403, """【playing】,"seekEnd" """);
        Send(450, """【playing】,"PlayerBufferingEnd",0""");
        Send(455, """【playing】,"PlayerBufferingEnd",0""");
        Assert.Equal(At(366), Active.EventQpc);
        Assert.Equal(40896, Active.EvaluateMs(At(1366)), 3);
    }

    [Theory]
    [InlineData(Play)]
    [InlineData(State1)]
    public void NativePauseFreezesOnceAfterFade_ResumeKeepsPosition(string resume)
    {
        Send(0, Load);
        Send(100, Play);
        Send(600, """【playing】,"pause","29718183_AT22KL","29718183" """);
        Assert.Equal(PlayState.Playing, Active.State);
        Send(1200, "Pause 29718183|pause|424JM2");
        Send(1400, State2);
        Assert.Equal(At(1200), Active.EventQpc);
        Assert.Equal(1100, Active.EvaluateMs(At(5000)), 3);
        Send(5000, resume);
        Assert.Equal(2100, Active.EvaluateMs(At(6000)), 3);
        Send(6000, State2);
        Send(6200, "DoSeek pos:12.34");
        Assert.Equal(12340, Active.EvaluateMs(At(8000)), 3);
        Assert.Equal(PlayState.Paused, Active.State);
    }

    [Fact]
    public void RepeatAndStaleInstanceAndOtherPid()
    {
        Send(0, Load);
        Send(10, Play);
        Send(5000, "DoLoad:29718183_B22 change_track_type_: 0");
        Send(5100, Play);
        Send(5200, State1);
        _player.Apply(101, Jank, At(5300));
        Assert.True(Active.PendingStart);
        Send(5400, "Play 29718183_B22|resume|NEW");
        Send(5500, State2);
        Assert.Equal("29718183_B22", Active.PlaybackInstanceId);
        Assert.Equal(100, Active.EvaluateMs(At(5500)), 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestorePreservesPositionAndState(bool paused)
    {
        Send(0, """【playing】,"appRestore，播放信息恢复",{"id":"1977900460","current":268,"quality":320,"pause":true,"trackId":"1977900460"}"""
            .Replace("true", paused ? "true" : "false"));
        Assert.Equal("1977900460", Active.Recording.SongId);
        Assert.Equal(paused ? 268000 : 269000, Active.EvaluateMs(At(1000)), 3);
        Send(2000, "Play 1977900460_A|resume|ID");
        Assert.Equal("1977900460_A", Active.PlaybackInstanceId);
        Assert.Equal(paused ? 269000 : 271000, Active.EvaluateMs(At(3000)), 3);
    }
}
