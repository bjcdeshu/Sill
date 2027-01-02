using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sill.Contracts;
using Sill.Core.Lyrics.Matching;
using Sill.Core.Lyrics.Parsers;
using Sill.Core.Lyrics.Providers;
using Sill.Core.Lyrics.Storage;
using Xunit;
using static Sill.Core.Lyrics.Tests.AlignmentFixtures;

namespace Sill.Core.Lyrics.Tests;

public sealed class NativeLyricsEngineTests : IDisposable
{
    private static readonly TrackMetadata Track = new(new("raw"), "Sample", ["Singer"], "Album", 180_000, NativeRecordingSource: Native);
    private static readonly LyricSettings Settings = new([LyricProvider.NetEase, LyricProvider.QQMusic, LyricProvider.Kugou], [], PreferSimplifiedChinese: false);
    private static readonly TrackPreference Auto = new(null, 0);
    private static readonly CancellationToken Token = CancellationToken.None;
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "align-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_directory, "cache.db");
    private const int Version = CrossSourceLyricAligner.AlignmentAlgorithmVersion;

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task NativeWordOrLinePreference_SkipsSearchAndForeignFetch(bool words, bool preferWords)
    {
        var native = new Provider(Document(Native, words: words));
        var foreign = new Provider(Document(Foreign, 520, true));
        using var engine = Engine(new SqliteLyricsCache(Database), native, foreign);
        var settings = Settings with { PreferWordSynced = preferWords };
        var result = await engine.ResolveAsync(Track, Auto, settings, false, Token);
        Assert.Equal("NativeExact:NetEase", result.DiagnosticStatus);
        Assert.Equal(Native, result.Document!.Source);
        var cached = await engine.ResolveAsync(Track, Auto, settings, false, Token);
        Assert.Equal(Native, cached.Document!.Source);
        Assert.Equal(1, native.FetchCount);
        Assert.Equal(0, native.SearchCount + foreign.SearchCount + foreign.FetchCount);
    }

    [Fact]
    public async Task NativeLine_AlignsAndReopensWithoutNetwork_ManualAndExactReadRawTimestamps()
    {
        var native = new Provider(Document(Native));
        var foreign = new Provider(Document(Foreign, 1430, true));
        using (var engine = Engine(new SqliteLyricsCache(Database), native, foreign))
        {
            var result = await engine.ResolveAsync(Track, Auto, Settings, false, Token);
            Assert.Equal("NativeAligned:Kugou<-NetEase(shift=-1430ms,mad=0ms)", result.DiagnosticStatus);
            Assert.Equal(Foreign, result.Document!.Source);
            Assert.Equal(10_000, result.Document.Lines[0].Syllables[0].StartMs);
            Assert.Equal(0, native.SearchCount);
            Assert.Equal(1, native.FetchCount);
            Assert.Equal(1, foreign.SearchCount);
            Assert.Equal(1, foreign.FetchCount);
        }

        using var cache = new SqliteLyricsCache(Database);
        using var offline = Engine(cache);
        var hit = await offline.ResolveAsync(Track, Auto, Settings, false, Token);
        Assert.Equal("CacheHit:NativeAligned:Kugou", hit.DiagnosticStatus);
        Assert.Equal(10_000, hit.Document!.Lines[0].StartMs);
        Assert.Equal(10_000, (await cache.TryGetAlignedByNativeAsync(Native, Version, Token))!.Lines[0].StartMs);
        foreach (string key in new[] { "native:1:123|w:1", Track.Key.Value, TrackMatcher.BuildNormalizedTrackLookupKey(Track) })
            Assert.Equal(10_000, (await cache.TryGetByTrackKeysAsync(new[] { key }, Token))!.Lines[0].StartMs);

        var line = await offline.ResolveAsync(Track, Auto, Settings with { PreferWordSynced = false }, false, Token);
        Assert.Equal(Native, line.Document!.Source);
        var manual = await offline.ResolveAsync(Track with { ExactSource = Native }, new(Foreign, 0), Settings, false, Token);
        var exact = await offline.ResolveAsync(Track with { ExactSource = Foreign }, Auto, Settings, false, Token);
        Assert.Equal(11_430, manual.Document!.Lines[0].StartMs);
        Assert.Equal(11_430, exact.Document!.Lines[0].StartMs);
    }

    [Fact]
    public async Task NativeLine_RejectsStructuralMismatch_CachesFallbackAndRefreshesOnBypass()
    {
        var native = new Provider(Document(Native));
        var foreign = new Provider(Mismatch());
        using var cache = new SqliteLyricsCache(Database);
        using var engine = Engine(cache, native, foreign);
        var result = await engine.ResolveAsync(Track, Auto, Settings, false, Token);
        Assert.Equal("NativeFallback:NetEase", result.DiagnosticStatus);
        Assert.Equal(Native, result.Document!.Source);
        Assert.Equal(SyncLevel.LineSynced, result.Document.Sync);
        Assert.Null(await cache.TryGetAlignedByNativeAsync(Native, Version, Token));
        foreign.Payload = Document(Foreign, 520, true);
        Assert.Equal(Native, (await engine.ResolveAsync(Track, Auto, Settings, false, Token)).Document!.Source);
        Assert.Equal(1, foreign.FetchCount);
        var refresh = await engine.ResolveAsync(Track, Auto, Settings, true, Token);
        Assert.Equal(Foreign, refresh.Document!.Source);
        Assert.Equal(10_000, refresh.Document.Lines[0].StartMs);
        Assert.Equal(2, native.FetchCount);
        Assert.Equal(2, foreign.FetchCount);
        Assert.NotNull(await cache.TryGetAlignedByNativeAsync(Native, Version, Token));

        foreign.Payload = Mismatch();
        var rejected = await engine.ResolveAsync(Track, Auto, Settings, true, Token);
        Assert.Equal(Native, rejected.Document!.Source);
        Assert.Null(await cache.TryGetAlignedByNativeAsync(Native, Version, Token));
        Assert.Equal(Native, (await cache.TryGetByTrackKeysAsync(new[] { Track.Key.Value }, Token))!.Source);
    }

    [Fact]
    public async Task NativeLine_TriesNextHighestScoredWordDocumentAfterRejectedFirstChoice()
    {
        var native = new Provider(Document(Native));
        var qq = new Provider(Mismatch() with { Source = new(LyricProvider.QQMusic, "qq") });
        var foreign = new Provider(Document(Foreign, -600, true));
        using var engine = Engine(new SqliteLyricsCache(Database), native, qq, foreign);
        var result = await engine.ResolveAsync(Track, Auto, Settings, true, Token);
        Assert.Equal(1, qq.FetchCount);
        Assert.Equal(Foreign, result.Document!.Source);
        Assert.Equal("NativeAligned:Kugou<-NetEase(shift=+600ms,mad=0ms)", result.DiagnosticStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenericRace_WaitsForSlowerTopProvider_AndCachesOnlyCompatibleUpgrade(bool compatible)
    {
        var foreign = new Provider(compatible ? Document(Foreign, 520, true) : Mismatch());
        var native = new Provider(Document(Native)) { WaitFor = foreign.Fetched.Task };
        using var cache = new SqliteLyricsCache(Database);
        using var engine = Engine(cache, native, foreign);
        var track = Track with { NativeRecordingSource = null };
        var result = await engine.ResolveAsync(track, Auto, Settings, false, Token);
        Assert.True(native.Fetched.Task.IsCompletedSuccessfully);
        Assert.Equal(compatible ? Foreign : Native, result.Document!.Source);
        Assert.Equal(10_000, result.Document.Lines[0].StartMs);
        var cached = await engine.ResolveAsync(track, Auto, Settings, false, Token);
        Assert.StartsWith("CacheHit:", cached.DiagnosticStatus);
        Assert.Equal(10_000, cached.Document!.Lines[0].StartMs);
        Assert.Equal(1, foreign.FetchCount);
        Assert.Equal(1, native.FetchCount);
        if (compatible) Assert.Equal(10_520, (await cache.TryGetBySourceAsync(Foreign, Token))!.Lines[0].StartMs);
    }

    [Fact]
    public async Task UpgradeV3_PreservesRawSourcesAndNativeBinding_PurgesUnalignedForeignBindings()
    {
        Directory.CreateDirectory(_directory);
        string cs = new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString();
        SourceRef qq = new(LyricProvider.QQMusic, "qq");
        using (var conn = new SqliteConnection(cs))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA user_version=3;
                CREATE TABLE source_lyrics (provider INTEGER NOT NULL, source_id TEXT NOT NULL, doc_json TEXT NOT NULL,
                    updated_utc_ms INTEGER NOT NULL, PRIMARY KEY(provider,source_id));
                CREATE TABLE track_bindings (lookup_key TEXT PRIMARY KEY, provider INTEGER NOT NULL, source_id TEXT NOT NULL,
                    match_score REAL NOT NULL, updated_utc_ms INTEGER NOT NULL);
                INSERT INTO source_lyrics VALUES (1,'123',$n,0),(2,'qq',$q,0),(3,'456:entry',$k,0);
                INSERT INTO track_bindings VALUES ('n',1,'123',1,0),('q',2,'qq',1,0),('k',3,'456:entry',1,0);
                """;
            cmd.Parameters.AddWithValue("$n", JsonSerializer.Serialize(Document(Native), JsonSerializerOptions.Web));
            cmd.Parameters.AddWithValue("$q", JsonSerializer.Serialize(Document(qq), JsonSerializerOptions.Web));
            cmd.Parameters.AddWithValue("$k", JsonSerializer.Serialize(Document(Foreign), JsonSerializerOptions.Web));
            cmd.ExecuteNonQuery();
        }
        using var cache = new SqliteLyricsCache(Database);
        foreach (var source in new[] { Native, qq, Foreign })
            Assert.Equal(source, (await cache.TryGetBySourceAsync(source, Token))!.Source);
        Assert.Equal(Native, (await cache.TryGetByTrackKeysAsync(new[] { "n" }, Token))!.Source);
        Assert.Null(await cache.TryGetByTrackKeysAsync(new[] { "q", "k" }, Token));
        using var check = new SqliteConnection(cs);
        check.Open();
        using var version = check.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal(4L, version.ExecuteScalar());
        var native = Document(Native);
        var foreign = Document(Foreign, 520, true);
        var result = CrossSourceLyricAligner.TryAlign(native, foreign);
        await cache.PutAlignedAsync(native, foreign, result, Token);
        Assert.Equal(10_000, (await cache.TryGetAlignedPairAsync(Native, Foreign, Version, Token))!.Lines[0].StartMs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlignedPair_ValidatesAlgorithmAndBothRawHashes_EvenForTrackHits(bool changeNative)
    {
        using var cache = new SqliteLyricsCache(Database);
        var native = Document(Native);
        var foreign = Document(Foreign, -600, true);
        var result = CrossSourceLyricAligner.TryAlign(native, foreign);
        string[] keys = ["bound"];
        await cache.PutAlignedAsync(native, foreign, result, Token, keys);
        Assert.NotNull(await cache.TryGetAlignedPairAsync(Native, Foreign, Version, Token));
        Assert.Null(await cache.TryGetAlignedPairAsync(Native, Foreign, Version + 1, Token));
        Assert.Null(await cache.TryGetAlignedPairAsync(Native, Foreign with { Id = "different" }, Version, Token));
        Assert.NotNull(await cache.TryGetByTrackKeysAsync(keys, Token));
        var source = changeNative ? native : foreign;
        var edited = source with { Lines = [source.Lines[0] with { Text = "edited" }, .. source.Lines.Skip(1)] };
        await cache.PutAsync(ReadOnlyMemory<string>.Empty, edited, 1, Token);
        Assert.Null(await cache.TryGetAlignedByNativeAsync(Native, Version, Token));
        Assert.Null(await cache.TryGetAlignedPairAsync(Native, Foreign, Version, Token));
        Assert.Null(await cache.TryGetByTrackKeysAsync(keys, Token));
    }

    [Fact]
    public async Task SameForeignId_CanServeDifferentNativeMastersWithoutOverwritingRawOrOtherBindings()
    {
        using var cache = new SqliteLyricsCache(Database);
        var one = Document(Native);
        var two = Document(Native with { Id = "other" }, 2_000);
        var foreign = Document(Foreign, 520, true);
        await cache.PutAlignedAsync(one, foreign, CrossSourceLyricAligner.TryAlign(one, foreign), Token, new[] { "one" });
        await cache.PutAlignedAsync(two, foreign, CrossSourceLyricAligner.TryAlign(two, foreign), Token, new[] { "two" });
        Assert.Equal(10_000, (await cache.TryGetByTrackKeysAsync(new[] { "one" }, Token))!.Lines[0].StartMs);
        Assert.Equal(12_000, (await cache.TryGetByTrackKeysAsync(new[] { "two" }, Token))!.Lines[0].StartMs);
        Assert.Equal(10_520, (await cache.TryGetBySourceAsync(Foreign, Token))!.Lines[0].StartMs);
        await cache.PutAsync(new[] { "one" }, foreign, 1, Token);
        Assert.Equal(10_520, (await cache.TryGetByTrackKeysAsync(new[] { "one" }, Token))!.Lines[0].StartMs);
        Assert.Equal(12_000, (await cache.TryGetByTrackKeysAsync(new[] { "two" }, Token))!.Lines[0].StartMs);
    }

    private static LyricDocument Mismatch()
    {
        var doc = Document(Foreign, -3160, true);
        return doc with { Lines = doc.Lines.Skip(5).ToArray() };
    }

    private static LyricsEngine Engine(SqliteLyricsCache cache, params Provider[] clients) =>
        new(cache, clients.ToDictionary(p => p.Payload.Source.Provider, p => (ILyricProviderClient)p));

    private sealed class Provider(LyricDocument document) : ILyricProviderClient
    {
        public LyricDocument Payload { get; set; } = document;
        public int FetchCount { get; private set; }
        public int SearchCount { get; private set; }
        public Task? WaitFor { get; init; }
        public TaskCompletionSource Fetched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LyricProvider ILyricProviderClient.Provider => Payload.Source.Provider;

        public async Task<LyricDocument?> FetchAsync(SourceRef source, int timeoutMs, CancellationToken cancel)
        {
            FetchCount++;
            if (WaitFor is not null)
            {
                await WaitFor.WaitAsync(cancel);
                await Task.Delay(50, cancel);
            }
            Fetched.TrySetResult();
            return Payload;
        }

        public Task<IReadOnlyList<LyricCandidate>> SearchAsync(TrackMetadata track, string query, int timeoutMs, CancellationToken cancel) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ProviderCandidateDetail>> SearchDetailedAsync(
            TrackMetadata track, string query, CatalogSearchContext? context, int timeoutMs, CancellationToken cancel)
        {
            SearchCount++;
            var eval = TrackMatcher.Evaluate(track, track.Title, track.Artists[0], track.Album, track.DurationMs);
            var candidate = new LyricCandidate(Payload.Source, track.Title, track.Artists[0], track.Album,
                track.DurationMs, Payload.Sync, eval.Score, eval.EditionTag);
            return Task.FromResult<IReadOnlyList<ProviderCandidateDetail>>(
                [new(candidate, [track.Title], track.Artists, true, true, 0, TrackMatcher.EditionFlags.None, eval)]);
        }
    }
}
