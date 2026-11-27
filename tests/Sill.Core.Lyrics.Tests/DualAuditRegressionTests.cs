#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Sill.Contracts;
using Sill.Core.Lyrics.Import;
using Sill.Core.Lyrics.Parsers;
using Sill.Core.Lyrics.Providers;
using Sill.Core.Lyrics.Storage;
using Xunit;

namespace Sill.Core.Lyrics.Tests;

public sealed class DualAuditRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public DualAuditRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Sill_LyricsDualAudit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task OnlineRace_PreservesCandidateDurationMs_UpgradesSchemaV2_AndSurvivesCacheWriteFailure()
    {
        string cacheRoot = Path.Combine(_tempDir, "CacheV2");
        Directory.CreateDirectory(cacheRoot);
        string dbPath = Path.Combine(cacheRoot, "cache.db");

        // Seed a legacy v1 SQLite database with a stale duration-less entry
        var v1Csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false };
        using (var v1Conn = new SqliteConnection(v1Csb.ToString()))
        {
            v1Conn.Open();
            using SqliteCommand cmd = v1Conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA user_version = 1;
                CREATE TABLE source_lyrics (provider INTEGER NOT NULL, source_id TEXT NOT NULL, doc_json TEXT NOT NULL, updated_utc_ms INTEGER NOT NULL, PRIMARY KEY(provider, source_id));
                CREATE TABLE track_bindings (lookup_key TEXT PRIMARY KEY, provider INTEGER NOT NULL, source_id TEXT NOT NULL, match_score REAL NOT NULL, updated_utc_ms INTEGER NOT NULL);
                INSERT INTO source_lyrics VALUES (1, '999', '{"source":{"provider":1,"id":"999"},"sync":2,"inferredDurationMs":1200,"lines":[]}', 1);
                INSERT INTO track_bindings VALUES ('晴天|周杰伦', 1, '999', 1.0, 1);
                """;
            cmd.ExecuteNonQuery();
        }

        // Opening SqliteLyricsCache upgrades schema to v2 and drops stale v1 rows
        using (var upgradedCache = new SqliteLyricsCache(dbPath))
        {
            LyricDocument? stale = await upgradedCache.TryGetBySourceAsync(new SourceRef(LyricProvider.NetEase, "999"), CancellationToken.None);
            Assert.Null(stale);
        }

        // Verify online race propagates candidate.DurationMs (269,000ms) even when last YRC line ends at 2,200ms
        var handler = new DelegateHttpHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("music.163.com/api/cloudsearch/pc", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("""
                    {"result":{"songs":[{"id":186016,"name":"晴天","ar":[{"name":"周杰伦"}],"al":{"name":"叶惠美"},"dt":269000}]}}
                    """));
            }

            if (url.Contains("interface3.music.163.com/api/song/lyric/v1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("""
                    {"yrc":{"lyric":"[1000,1200](1000,600,0)故事(1600,600,0)的小黄花"}}
                    """));
            }

            return Task.FromResult(JsonResponse("{}"));
        });

        var track = new TrackMetadata(
            new TrackKey("晴天|周杰伦"),
            Title: "晴天",
            Artists: new[] { "周杰伦" },
            Album: string.Empty,
            DurationMs: null);

        using (var engine = new LyricsEngine(cacheRoot, handler))
        {
            LyricsResolveResult res = await engine.ResolveAsync(track, new TrackPreference(null, 0), LyricSettings.CreateDefault(), forceBypassCache: false, CancellationToken.None);
            Assert.NotNull(res.Document);
            Assert.Equal(269_000L, res.Document!.InferredDurationMs);
        }

        // Simulate unwritable cache path (directory named "cache.db" blocks SQLite file creation) -> resolved lyrics MUST still return!
        string brokenCacheRoot = Path.Combine(_tempDir, "BrokenCache");
        Directory.CreateDirectory(Path.Combine(brokenCacheRoot, "cache.db"));

        using (var resilientEngine = new LyricsEngine(brokenCacheRoot, handler))
        {
            LyricsResolveResult res = await resilientEngine.ResolveAsync(track, new TrackPreference(null, 0), LyricSettings.CreateDefault(), forceBypassCache: true, CancellationToken.None);
            Assert.NotNull(res.Document);
            Assert.Equal(269_000L, res.Document!.InferredDurationMs);
        }
    }

    [Fact]
    public void TtmlParser_GuardsAgainstPathologicalDeepNestingWithoutStackOverflow()
    {
        var sb = new StringBuilder();
        sb.Append("<tt xmlns=\"http://www.w3.org/ns/ttml\"><body><div><p begin=\"00:01.000\" end=\"00:02.000\">");
        for (int i = 0; i < 200; i++)
        {
            sb.Append("<span>");
        }

        sb.Append("<span begin=\"00:01.000\" end=\"00:02.000\">Deep</span>");
        for (int i = 0; i < 200; i++)
        {
            sb.Append("</span>");
        }

        sb.Append("</p></div></body></tt>");

        LyricDocument? doc = TtmlParser.Parse(sb.ToString(), new SourceRef(LyricProvider.Local, "bomb.ttml"));
        Assert.Null(doc);
    }

    [Fact]
    public void Parsers_SubtractOffsetFromBothStartAndEndIndependently_AndQrcDecodesEntitiesOnce()
    {
        var src = new SourceRef(LyricProvider.Local, "offset-test");

        // 1. YRC: raw [100, 500] (end = 600) with [offset:300] -> [0, 300] (NOT [0, 500]!)
        LyricDocument? yrc = YrcParser.Parse("[offset:300]\n{\"t\":500,\"c\":[{\"tx\":\"作词: A\"}]}\n[100,500](100,500,0)Hi", src);
        Assert.NotNull(yrc);
        Assert.Equal(0, yrc!.Lines[0].StartMs);
        Assert.Equal(300, yrc.Lines[0].Syllables[0].EndMs);
        Assert.Equal(200, yrc.Lines[1].StartMs); // Credit 500 - 300 = 200

        // 2. KRC: raw line [100, 800] (end = 900), word 1 <0,500,0> (raw 100..600), word 2 <500,300,0> (raw 600..900), [offset:300]
        LyricDocument? krc = KrcParser.Parse("[offset:300]\n[100,800]<0,500,0>A<500,300,0>B", src);
        Assert.NotNull(krc);
        Assert.Equal(0, krc!.Lines[0].Syllables[0].StartMs);
        Assert.Equal(300, krc.Lines[0].Syllables[0].EndMs);
        Assert.Equal(300, krc.Lines[0].Syllables[1].StartMs);
        Assert.Equal(600, krc.Lines[0].Syllables[1].EndMs);

        // 3. QRC: single XML attribute entity decode (&amp;lt;3 -> &lt;3, NOT <3) + [offset:300] clamping
        const string qrcXml = "<QrcInfos><LyricInfo LyricCount=\"1\"><Lyric_1 LyricType=\"1\" LyricContent=\"[offset:300]\n[100,500]&amp;lt;3(100,500)\"/></LyricInfo></QrcInfos>";
        LyricDocument? qrc = QrcParser.Parse(qrcXml, src);
        Assert.NotNull(qrc);
        Assert.Equal("&lt;3", qrc!.Lines[0].Text);
        Assert.Equal(0, qrc.Lines[0].Syllables[0].StartMs);
        Assert.Equal(300, qrc.Lines[0].Syllables[0].EndMs);
    }

    [Fact]
    public async Task FlClashHttpClient_EnforcesTotalBudgetAcrossRetry_AndDoesNotRetry5xx()
    {
        int calls5xx = 0;
        using (var client5xx = new FlClashHttpClient(new DelegateHttpHandler((_, _) =>
        {
            Interlocked.Increment(ref calls5xx);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        })))
        {
            string? res = await client5xx.SendForStringAsync(() => new HttpRequestMessage(HttpMethod.Get, "https://example.com/a"), 1000, CancellationToken.None);
            Assert.Null(res);
            Assert.Equal(1, calls5xx);
        }

        int callsBudget = 0;
        using (var clientBudget = new FlClashHttpClient(new DelegateHttpHandler(async (_, ct) =>
        {
            int n = Interlocked.Increment(ref callsBudget);
            if (n == 1)
            {
                await Task.Delay(180, ct).ConfigureAwait(false);
                throw new IOException("Simulated TLS EOF");
            }

            // Second attempt tries to hang for 5s, but remaining outer budget (~170ms) cancels it fast!
            await Task.Delay(5_000, ct).ConfigureAwait(false);
            return JsonResponse("{}");
        })))
        {
            var sw = Stopwatch.StartNew();
            string? res = await clientBudget.SendForStringAsync(() => new HttpRequestMessage(HttpMethod.Get, "https://example.com/b"), timeoutMs: 350, CancellationToken.None);
            sw.Stop();

            Assert.Null(res);
            Assert.Equal(2, callsBudget);
            Assert.True(sw.ElapsedMilliseconds < 700, $"Expected total retry time bounded near 350ms, took {sw.ElapsedMilliseconds}ms");
        }
    }

    [Fact]
    public async Task JsonUserStateStore_MigratesUnknownLegacyEnum_AndQuarantinesCorruptJson()
    {
        string stateDir = Path.Combine(_tempDir, "LenientState");
        Directory.CreateDirectory(stateDir);
        string settingsPath = Path.Combine(stateDir, "settings.json");

        // 1. Legacy enum value "MicroFilletIsland" must fall back to FlushBottomTab (0) without losing ScalePercent = 88!
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "revision": 4,
              "settings": {
                "appearance": {
                  "shape": "MicroFilletIsland",
                  "scalePercent": 88
                }
              },
              "trackOverrides": {},
              "appliedImportFingerprints": []
            }
            """;
        await File.WriteAllTextAsync(settingsPath, legacyJson);

        using (var store = new JsonUserStateStore(settingsPath))
        {
            UserState loaded = await store.ReadAsync(CancellationToken.None);
            Assert.Equal(4, loaded.Revision);
            Assert.Equal(GlassShape.FlushBottomTab, loaded.Settings.Appearance.Shape);
            Assert.Equal(88, loaded.Settings.Appearance.ScalePercent);
        }

        // 2. Corrupt settings.json is quarantined to settings.corrupt-<timestamp>.json instead of silently overwritten
        string corruptDir = Path.Combine(_tempDir, "CorruptState");
        Directory.CreateDirectory(corruptDir);
        string corruptSettingsPath = Path.Combine(corruptDir, "settings.json");
        await File.WriteAllTextAsync(corruptSettingsPath, "{ invalid json !!!");

        using (var corruptStore = new JsonUserStateStore(corruptSettingsPath))
        {
            UserState fallback = await corruptStore.ReadAsync(CancellationToken.None);
            Assert.Equal(0, fallback.Revision);
        }

        string[] quarantined = Directory.GetFiles(corruptDir, "settings.corrupt-*.json");
        Assert.Single(quarantined);
        Assert.Equal("{ invalid json !!!", await File.ReadAllTextAsync(quarantined[0]));
    }

    [Fact]
    public async Task LyricifyHabitImporter_UsesWalSafeBackup_MatchesGsmtcKey_AndPreservesExistingOffset()
    {
        string root = Path.Combine(_tempDir, "WalImport");
        Directory.CreateDirectory(root);
        string settingsPath = Path.Combine(root, "Settings.json");
        string catalogPath = Path.Combine(root, "LyricsCatalog.db");

        await File.WriteAllTextAsync(settingsPath, """{"prefer_simplified_chinese":true}""");

        // Keep an open WAL-mode writer connection holding live WAL frames while importer backs up read-only!
        var csb = new SqliteConnectionStringBuilder { DataSource = catalogPath, Pooling = false };
        using var liveWalConn = new SqliteConnection(csb.ToString());
        liveWalConn.Open();
        using (SqliteCommand cmd = liveWalConn.CreateCommand())
        {
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE catalog_tracks (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    title TEXT NOT NULL,
                    artist TEXT NOT NULL,
                    album TEXT NULL,
                    duration_ms INTEGER NULL,
                    selected_asset_id INTEGER NULL,
                    last_seen_utc TEXT NOT NULL
                );
                CREATE TABLE lyrics_assets (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    track_id INTEGER NOT NULL,
                    origin INTEGER NOT NULL,
                    provider TEXT NULL,
                    payload_json TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                INSERT INTO catalog_tracks (id, title, artist, album, duration_ms, selected_asset_id, last_seen_utc)
                VALUES (1, '千里之外', '周杰倫 / 費玉清', '', NULL, 5, '2026-11-27T12:00:00Z');
                INSERT INTO lyrics_assets (id, track_id, origin, provider, payload_json, created_utc, updated_utc)
                VALUES (5, 1, 0, 'QQMusic', '{"version":2,"providerTrack":{"Identifier":"002abc","SecondaryIdentifier":"102030"}}', '2026-11-27', '2026-11-27');
                """;
            cmd.ExecuteNonQuery();
        }

        // Baseline state already has a user-tuned -350ms offset for GSMTC key "千里之外|周杰伦/费玉清"
        const string expectedGsmtcKey = "千里之外|周杰伦/费玉清";
        UserState baseline = UserState.CreateDefault() with
        {
            TrackOverrides = new Dictionary<string, TrackPreference>(StringComparer.Ordinal)
            {
                [expectedGsmtcKey] = new TrackPreference(ManualBinding: null, OffsetMs: -350)
            }
        };

        var importer = new LyricifyHabitImporter();
        var source = new ImportCandidateSource(root, settingsPath, null, catalogPath, "WAL Test");
        ImportPreview preview = await importer.BuildPreviewAsync(source, baseline, CancellationToken.None);

        Assert.Empty(preview.Warnings);
        Assert.True(preview.ProposedState.TrackOverrides.TryGetValue(expectedGsmtcKey, out TrackPreference? merged));
        Assert.Equal(-350, merged!.OffsetMs); // Existing offset preserved!
        Assert.Equal(new SourceRef(LyricProvider.QQMusic, "002abc:102030"), merged.ManualBinding);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
