using System.Diagnostics;
using System.Text;
using Sill.Contracts;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class NetEaseElogTests : IDisposable
{
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.elog");
    private static readonly byte[] EncodeTable = BuildInverse();
    private static byte[] BuildInverse()
    {
        var inverse = new byte[256];
        for (int b = 0; b < 256; b++)
        {
            int high = b >> 4;
            int h = high ^ (((b & 15) + 8) & 15);
            inverse[(h << 4) + ((b >> 6) << 2) + ((~high) & 3)] = (byte)b;
        }
        return inverse;
    }

    private static byte[] Encode(string line) => Encoding.UTF8.GetBytes(line).Select(b => EncodeTable[b]).ToArray();
    private static string Line(string body, int pid = 123) =>
        $"[{pid}:234:{DateTime.Now:MMdd/HHmmss}:{Environment.TickCount64}:INFO:app.cpp(1231)] {body}\r\n";
    private static string Load(string instance) => Line($"DoLoad:{instance} change_track_type_: 0");
    private static DateTime? Live(int pid) => pid == 123 ? DateTime.Now.AddHours(-1) : null;
    public void Dispose() => File.Delete(_path);

    [Fact]
    public void TableDecodesAllBytesAndCarriesSplitUtf8()
    {
        byte[] bytes = EncodeTable.ToArray();
        NetEaseElogDecoder.Decode(bytes);
        Assert.Equal(Enumerable.Range(0, 256).Select(i => (byte)i), bytes);
        var decoder = new NetEaseElogDecoder();
        var lines = new List<string>();
        byte[] raw = Encode("【playing】黄\n乙\n");
        foreach (byte b in raw) decoder.Feed([b], line => lines.Add(Encoding.UTF8.GetString(line)));
        Assert.Equal(["【playing】黄", "乙"], lines);
    }

    [Fact]
    public void IncrementalReadRespectsSharingIncompleteBytesExitAndStalePid()
    {
        bool live = true;
        var watcher = new NetEaseElogWatcher(_path, pid => live ? Live(pid) : null);
        using var writer = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        writer.Write(Encode(Load("1234_TEST") + Line("DoLoad:9_DEAD change_track_type_: 0", 999)));
        byte[] state = Encode(Line($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 【playing】,\"native播放state\",1,\"1234_TEST\""));
        writer.Write(state.AsSpan(0, state.Length - 20));
        writer.Flush();
        Assert.True(watcher.Poll()!.PendingStart);
        writer.Write(state.AsSpan(state.Length - 20));
        writer.Flush();
        var sample = watcher.Poll()!;
        Assert.Equal("1234_TEST", sample.PlaybackInstanceId);
        Assert.Equal(PlayState.Playing, sample.State);
        Assert.Same(sample, watcher.Poll());
        live = false;
        Assert.Null(watcher.Poll());
    }

    [Fact]
    public void TruncateRotateRegrowDeleteAndRecreateResetCarryAndIdentity()
    {
        var watcher = new NetEaseElogWatcher(_path, Live);
        File.WriteAllBytes(_path, Encode(Load("1_A") + "unfinished"));
        Assert.Equal("1_A", watcher.Poll()?.PlaybackInstanceId);
        File.WriteAllBytes(_path, Encode(Load("2_B")));
        Assert.Equal("2_B", watcher.Poll()?.PlaybackInstanceId);
        File.WriteAllBytes(_path, Encode(Load("3_C") + Line("Play 3_C|resume|id")));
        Assert.Equal("3_C", watcher.Poll()?.PlaybackInstanceId);
        string replacement = _path + ".new";
        File.WriteAllBytes(replacement, Encode(Load("4_D") + Line("Play 4_D|resume|id")));
        File.Move(replacement, _path, true);
        Assert.Equal("4_D", watcher.Poll()?.PlaybackInstanceId);
        File.Delete(_path);
        Assert.Null(watcher.Poll());
        File.WriteAllBytes(_path, Encode(Line("""【playing】,"appRestore，播放信息恢复",{"id":123,"pause":true,"current":268}""")));
        Assert.Equal(268000, watcher.Poll()?.PositionMs);
    }

    [Fact]
    public void StartupLooksBehindOneMegabyteAndReplaysInOrder()
    {
        var watcher = new NetEaseElogWatcher(_path, Live);
        string text = Load("1_OLD") + Load("2_NEW") + Line("Play 2_NEW|resume|ID") +
            new string('x', 1024 * 1024) + "\n" + Line("DoSeek pos:192.8") + Line("Pause 2|pause|ID");
        File.WriteAllBytes(_path, Encode(text));
        var p = watcher.Poll()!;
        Assert.Equal("2_NEW", p.PlaybackInstanceId);
        Assert.Equal(PlayState.Paused, p.State);
        Assert.InRange(p.PositionMs, 192800, 192900);
    }

    [Fact]
    public void OldPidOrSeedBeyondSixteenMegabytesIsIgnored()
    {
        File.WriteAllBytes(_path, Encode(Load("123_X")));
        var reused = new NetEaseElogWatcher(_path, _ => DateTime.Now.AddMinutes(1));
        Assert.Null(reused.Poll());
        using (var file = File.OpenWrite(_path)) file.SetLength(17 * 1024 * 1024);
        Assert.Null(new NetEaseElogWatcher(_path, Live).Poll());
    }

    [Fact]
    public void QpcMappingUsesUptimeUntilWallClockDriftsOverFiveSeconds()
    {
        DateTime now = DateTime.Now;
        long qpc = Stopwatch.GetTimestamp();
        Assert.Equal(qpc - Stopwatch.Frequency, NetEaseElogWatcher.MapQpc(9000, now.AddSeconds(-1.6), 10000, now, qpc));
        Assert.Equal(qpc - 12 * Stopwatch.Frequency, NetEaseElogWatcher.MapQpc(9000, now.AddSeconds(-12), 10000, now, qpc));
    }

    [Fact]
    public void SourceEnrichesMatchingTrackAndDoesNotFollowOldInstanceAcrossSongs()
    {
        File.WriteAllBytes(_path, Encode(Line("""【playing】,"checkPlayPrivilege",{"id":"123","name":"甲","artists":[{"name":"乙"}],"album":{"name":"丙"},"duration":215573}""")
            + Load("123_A") + Line("Play 123_A|resume|ID")));
        var source = new NetEaseSessionSource(new(_path, Live), new(_path + ".missing"));
        var track = new TrackMetadata(new("a"), "甲", ["乙"], "", null);
        var enriched = source.Read(track, 1.5).Enrich(track);
        Assert.Equal(new SourceRef(LyricProvider.NetEase, "123"), enriched.NativeRecordingSource);
        Assert.Equal("123_A", enriched.PlaybackInstanceId);
        Assert.Equal(215573, enriched.DurationMs);
        Assert.Equal("丙", enriched.Album);
        Assert.Null(source.Read(track with { Key = new("b"), Title = "丁" }, 1).Playback);
    }
}
