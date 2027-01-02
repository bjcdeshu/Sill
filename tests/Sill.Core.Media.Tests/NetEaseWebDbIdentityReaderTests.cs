using Microsoft.Data.Sqlite;
using Sill.Contracts;
using Xunit;

namespace Sill.Core.Media.Tests;

public sealed class NetEaseWebDbIdentityReaderTests : IDisposable
{
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.dat");
    private static TrackMetadata Track => new(new("song"), "My Song", ["Artist"], "", null);
    private void Seed(params (string Id, string Json)[] rows)
    {
        using var db = new SqliteConnection($"Data Source={_path};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE historyTracks(playtime INTEGER, id TEXT, jsonStr TEXT)";
        command.ExecuteNonQuery();
        int time = 0;
        foreach (var row in rows)
        {
            command.CommandText = "INSERT INTO historyTracks VALUES ($time, $id, $json)";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$time", ++time);
            command.Parameters.AddWithValue("$id", row.Id);
            command.Parameters.AddWithValue("$json", row.Json);
            command.ExecuteNonQuery();
        }
    }

    public void Dispose() => File.Delete(_path);

    [Fact]
    public void ReadOnlyHistoryValidatesTitleArtistAndIdAcrossMalformedRows()
    {
        Seed(("1", """{"id":1,"name":"My Song","duration":226673,"artists":[{"name":"Artist"}],"album":{"name":"The Album"}}"""),
             ("2", """{"name":"My Song","artists":[{"name":"Other"}]}"""),
             ("3", """{"name":"My Song (Live)","artists":[{"name":"Artist"}]}"""),
             ("4", """{"id":"5","name":"My Song","artists":[{"name":"Artist"}]}"""),
             ("5", "{broken"));
        var stamp = File.GetLastWriteTimeUtc(_path);
        var reader = new NetEaseWebDbIdentityReader(_path);
        var row = reader.Find(Track)!;
        Assert.Equal("1", row.SongId);
        Assert.Equal("The Album", row.Album);
        Assert.Equal(226673, row.DurationMs);
        Assert.Null(reader.Find(Track, "3"));
        Assert.Null(reader.Find(Track with { Artists = [] }));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(_path));
    }

    [Fact]
    public void WrappedRowWithAliasesFallsBackWithoutCreatingAnEventClock()
    {
        Seed(("77", """{"track":{"id":"77","name":"My-Song","dt":203000,"ar":[{"name":"ARTIST"}],"al":{"albumName":"Disc"}}}"""));
        var source = new NetEaseSessionSource(new(_path + ".absent"), new(_path));
        var sample = source.Read(Track, 1);
        Assert.Null(sample.Playback);
        var track = sample.Enrich(Track);
        Assert.Equal("77", track.NativeRecordingSource?.Id);
        Assert.Equal("Disc", track.Album);
        Assert.Equal(203000, track.DurationMs);
        Assert.Null(track.PlaybackInstanceId);
    }

    [Fact]
    public void OnlySixMostRecentRowsAreEligible()
    {
        Seed(("1", """{"name":"My Song","artists":[{"name":"Artist"}]}"""),
            ("2", "{}"), ("3", "{}"), ("4", "{}"), ("5", "{}"), ("6", "{}"), ("7", "{}"));
        Assert.Null(new NetEaseWebDbIdentityReader(_path).Find(Track));
    }

    [Fact]
    public void MissingDatabaseIsNeverCreated()
    {
        Assert.Null(new NetEaseWebDbIdentityReader(_path).Find(Track));
        Assert.False(File.Exists(_path));
    }
}
