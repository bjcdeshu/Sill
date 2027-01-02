#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Sill.Contracts;
using Sill.Core.Lyrics.Crypto;
using Sill.Core.Lyrics.Matching;
using Sill.Core.Lyrics.Parsers;
using Sill.Core.Lyrics.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Sill.Core.Lyrics.Tests;

public sealed class V020LyricsAccuracyRegressionTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;

    public V020LyricsAccuracyRegressionTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "Sill_V020LyricsTests_" + Guid.NewGuid().ToString("N"));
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
    public async Task Bug1_Sparkle534sMovieVersion_Rejects59sKugouRingtoneAndBridgesHuohuaAliasToQqStudioQrc()
    {
        // Reproduces exact cache.db crime:
        // - Stock cloudmusic.exe sends DurationMs = null for "スパークル (movie ver.) - RADWIMPS".
        // - NetEase has exact 534,532ms studio track (id=426881503, tns=["火花"], LRC LineSynced only).
        // - Kugou returns a 59,036ms ringtone KRC (SyllableSynced).
        // - QQ Music desktop musicu.fcg throttles (code: 2001), legacy shc.y.qq.com under "火花 RADWIMPS" has exact 534s studio QRC!
        const string qqSparkleQrcXml = "<QrcInfos><LyricInfo LyricCount=\"1\"><Lyric_1 LyricType=\"1\" LyricContent=\"[75240,4200]まだ(75240,900)この(76140,900)世界は(77040,2400)\"/></LyricInfo></QrcInfos>";
        string encryptedQqQrc = QrcDecrypter.EncryptToHex(qqSparkleQrcXml);
        string encrypted59sKugouKrc = KrcDecrypter.EncryptToBase64("[1000,2000]<0,1000,0>59秒<1000,1000,0>铃声片段");

        var seenQqLegacyQueries = new List<string>();

        var handler = new MockHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;

            if (url.Contains("music.163.com/api/cloudsearch/pc", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {
                      "result": {
                        "songs": [
                          {
                            "id": 426881503,
                            "name": "スパークル (movie ver.)",
                            "tns": ["火花"],
                            "alia": ["动画电影《你的名字。》插曲"],
                            "ar": [{ "name": "RADWIMPS" }],
                            "al": { "name": "君の名は。" },
                            "dt": 534532
                          }
                        ]
                      }
                    }
                    """));
            }

            if (url.Contains("interface3.music.163.com/api/song/lyric/v1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {
                      "lrc": { "lyric": "[01:15.24]まだこの世界は\n[08:40.00]愛し方さえも" },
                      "tlyric": { "lyric": "[01:15.24]这个世界依然\n[08:40.00]就连爱的方式" }
                    }
                    """));
            }

            if (url.Contains("u.y.qq.com/cgi-bin/musicu.fcg", StringComparison.Ordinal))
            {
                // Simulate QQ anti-burst throttle code: 2001
                return Task.FromResult(JsonOk("""{"code":0,"req":{"code":2001,"data":{"body":{"song":{"list":[]}}}}}"""));
            }

            if (url.Contains("shc.y.qq.com/soso/fcgi-bin/search_for_qq_cp", StringComparison.Ordinal))
            {
                string decodedQuery = Uri.UnescapeDataString(req.RequestUri.Query);
                lock (seenQqLegacyQueries)
                {
                    seenQqLegacyQueries.Add(decodedQuery);
                }

                if (decodedQuery.Contains("火花", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonOk("""
                        {
                          "code": 0,
                          "data": {
                            "song": {
                              "list": [
                                {
                                  "songid": 107762029,
                                  "songmid": "004a8pzf0b202W",
                                  "songname": "スパークル (Movie ver.)",
                                  "lyric": "《你的名字》动画电影插曲 | 译名:火花",
                                  "singer": [{ "name": "RADWIMPS" }],
                                  "albumname": "君の名は。",
                                  "albummid": "0007oL0R1hDyxV",
                                  "interval": 534
                                }
                              ]
                            }
                          }
                        }
                        """));
                }

                // Initial Japanese query returns only 523s vinyl pressing
                return Task.FromResult(JsonOk("""
                    {
                      "code": 0,
                      "data": {
                        "song": {
                          "list": [
                            {
                              "songid": 399956116,
                              "songmid": "002t02Pr3Bfofl",
                              "songname": "スパークル (movie ver.)",
                              "singer": [{ "name": "RADWIMPS" }],
                              "albumname": "君の名は。（黑胶版）",
                              "albummid": "000AUWRC4XjF5s",
                              "interval": 523
                            }
                          ]
                        }
                      }
                    }
                    """));
            }

            if (url.Contains("c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg", StringComparison.Ordinal) &&
                url.Contains("musicid=107762029", StringComparison.Ordinal))
            {
                string xml = $"<qqlyric><content><![CDATA[{encryptedQqQrc}]]></content><contentts><![CDATA[[01:15.24]这个世界依然]]></contentts></qqlyric>";
                return Task.FromResult(XmlOk(xml));
            }

            if (url.Contains("c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""{"lyric":"[01:15.24]まだこの世界は","trans":"[01:15.24]这个世界依然"}"""));
            }

            // Kugou returns ONLY a 59,036ms ringback snippet
            if (url.Contains("mobilecdn.kugou.com/api/v3/search/song", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"status":1,"data":{"info":[{"hash":"ring59","songname":"スパークル (铃声)","singername":"RADWIMPS","album_name":"","duration":59}]}}
                    """));
            }

            if (url.Contains("lyrics.kugou.com/search", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"status":200,"candidates":[{"id":"kg59","accesskey":"ak59","song":"スパークル","singer":"RADWIMPS","duration":59036}]}
                    """));
            }

            if (url.Contains("lyrics.kugou.com/download", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk($$"""{"status":200,"content":"{{encrypted59sKugouKrc}}"}"""));
            }

            return Task.FromResult(JsonOk("[]"));
        });

        var track = new TrackMetadata(
            new TrackKey("cloudmusic|スパークル (movie ver.)|RADWIMPS"),
            Title: "スパークル (movie ver.)",
            Artists: new[] { "RADWIMPS" },
            Album: string.Empty,
            DurationMs: null);

        // Part A: With QQ enabled -> bridges NetEase tns="火花" to QQ 534s studio QRC!
        using (var engineWithQq = new LyricsEngine(Path.Combine(_tempDir, "WithQq"), handler))
        {
            LyricsResolveResult res = await engineWithQq.ResolveAsync(
                track,
                new TrackPreference(null, 0),
                LyricSettings.CreateDefault(),
                forceBypassCache: true,
                CancellationToken.None);

            Assert.NotNull(res.Document);
            Assert.Equal(LyricProvider.QQMusic, res.Document!.Source.Provider);
            Assert.Equal("004a8pzf0b202W:107762029", res.Document.Source.Id);
            Assert.Equal(SyncLevel.SyllableSynced, res.Document.Sync);
            Assert.Equal(534_000L, res.Document.InferredDurationMs);
            Assert.Contains(seenQqLegacyQueries, q => q.Contains("火花", StringComparison.Ordinal));
        }

        // Part B: Even when QQ is offline/disabled, NetEase 534s studio LRC (score=1.00) strictly beats Kugou 59s SyllableSynced KRC!
        var noQqSettings = LyricSettings.CreateDefault() with
        {
            EnabledProviders = new[] { LyricProvider.NetEase, LyricProvider.Kugou, LyricProvider.LRCLIB }
        };

        // Force Kugou mock to return the 59s KRC candidate directly (bypassing Step-1 filter) to test CompareCandidates & engine duration rejection head-on
        var directRingtoneHandler = new MockHandler((req, ct) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("mobilecdn.kugou.com", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("{}"));
            }

            return handler.InvokeAsync(req, ct);
        });

        using (var engineNoQq = new LyricsEngine(Path.Combine(_tempDir, "NoQq"), directRingtoneHandler))
        {
            LyricsResolveResult res = await engineNoQq.ResolveAsync(
                track,
                new TrackPreference(null, 0),
                noQqSettings,
                forceBypassCache: true,
                CancellationToken.None);

            Assert.NotNull(res.Document);
            Assert.Equal(LyricProvider.NetEase, res.Document!.Source.Provider);
            Assert.Equal("426881503", res.Document.Source.Id);
            Assert.True(res.Document.InferredDurationMs >= 530_000);
        }
    }

    [Fact]
    public async Task Bug2_And_Bug3_KugouTwoStepHashSearch_QqLegacyFallback_FakeCoverAndStubRejection()
    {
        // Simulates "搁浅 - 周杰伦" (DurationMs = null):
        // - NetEase returns 72s fake meme cover (id=2730882632, ar="沈幼楚") + piano cover (ar="孙颖").
        // - QQ musicu.fcg returns code: 2001, shc.y.qq.com fails, c.y.qq.com returns 48s un-albumed clip (id=512874918, placeholder stub) AND 240s studio 七里香 (id=102065750).
        // - Kugou Step 1 returns hash + 240s duration, Step 2 receives hash=<hash>&duration=240000!
        const string geqianQrcXml = "<QrcInfos><LyricInfo LyricCount=\"1\"><Lyric_1 LyricType=\"1\" LyricContent=\"[25100,3200]久未放晴(25100,1600)的天空(26700,1600)\"/></LyricInfo></QrcInfos>";
        string encryptedGeqianQrc = QrcDecrypter.EncryptToHex(geqianQrcXml);
        string encryptedKrc = KrcDecrypter.EncryptToBase64("[25100,3200]<0,1600,0>久未放晴<1600,1600,0>的天空");

        string? capturedKugouStep2Url = null;

        var handler = new MockHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;

            if (url.Contains("music.163.com/api/cloudsearch/pc", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {
                      "result": {
                        "songs": [
                          {
                            "id": 2730882632,
                            "name": "搁浅(我只能永远读着对白)",
                            "ar": [{ "name": "沈幼楚" }],
                            "al": { "name": "心碎了一地" },
                            "dt": 72026
                          },
                          {
                            "id": 2648947831,
                            "name": "搁浅(原唱：周杰伦)",
                            "ar": [{ "name": "孙颖" }],
                            "al": { "name": "钢琴曲" },
                            "dt": 270000
                          }
                        ]
                      }
                    }
                    """));
            }

            if (url.Contains("interface3.music.163.com/api/song/lyric/v1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""{"lrc":{"lyric":"[00:01.00]我是什么很坏的人吗"}}"""));
            }

            if (url.Contains("u.y.qq.com/cgi-bin/musicu.fcg", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""{"code":0,"req":{"code":2001}}"""));
            }

            if (url.Contains("shc.y.qq.com/soso/fcgi-bin/search_for_qq_cp", StringComparison.Ordinal))
            {
                // Force fallback all the way to c.y.qq.com/soso/fcgi-bin/client_search_cp
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            }

            if (url.Contains("c.y.qq.com/soso/fcgi-bin/client_search_cp", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {
                      "code": 0,
                      "data": {
                        "song": {
                          "list": [
                            {
                              "songid": 512874918,
                              "songmid": "001am6Uw2UcUoc",
                              "songname": "搁浅",
                              "singer": [{ "name": "周杰伦" }],
                              "albumname": "",
                              "albummid": "",
                              "interval": 48
                            },
                            {
                              "songid": 999999,
                              "songmid": "002stubMid",
                              "songname": "搁浅",
                              "singer": [{ "name": "周杰伦" }],
                              "albumname": "七里香",
                              "albummid": "003DFRzD192KKD",
                              "interval": 240
                            },
                            {
                              "songid": 102065750,
                              "songmid": "001Bbywq2gicae",
                              "songname": "搁浅",
                              "singer": [{ "name": "周杰伦" }],
                              "albumname": "七里香",
                              "albummid": "003DFRzD192KKD",
                              "interval": 240
                            }
                          ]
                        }
                      }
                    }
                    """));
            }

            if (url.Contains("c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg", StringComparison.Ordinal))
            {
                if (url.Contains("musicid=999999", StringComparison.Ordinal))
                {
                    // Fake "此歌曲为没有填词的纯音乐" stub on a vocal song -> must be rejected!
                    string fakeInst = QrcDecrypter.EncryptToHex("[0,5000]此歌曲为没有填词的纯音乐，请您欣赏(0,5000)");
                    return Task.FromResult(XmlOk($"<qqlyric><content><![CDATA[{fakeInst}]]></content></qqlyric>"));
                }

                if (url.Contains("musicid=102065750", StringComparison.Ordinal))
                {
                    return Task.FromResult(XmlOk($"<qqlyric><content><![CDATA[{encryptedGeqianQrc}]]></content></qqlyric>"));
                }
            }

            if (url.Contains("c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg", StringComparison.Ordinal))
            {
                if (url.Contains("002stubMid", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonOk("""{"lyric":"[00:00.00]该歌曲暂无歌词"}"""));
                }

                return Task.FromResult(JsonOk("""{"lyric":"[00:25.10]久未放晴的天空"}"""));
            }

            if (url.Contains("mobilecdn.kugou.com/api/v3/search/song", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {
                      "status": 1,
                      "data": {
                        "info": [
                          {
                            "hash": "a4a1f85012a9aac4934c4eb5ce282736",
                            "songname": "搁浅 (铃声)",
                            "singername": "周杰伦",
                            "album_name": "",
                            "duration": 45
                          },
                          {
                            "hash": "8141faa45aad5bcff5ff9873b89709e3",
                            "songname": "搁浅",
                            "singername": "周杰伦",
                            "album_name": "七里香",
                            "duration": 240
                          }
                        ]
                      }
                    }
                    """));
            }

            if (url.Contains("lyrics.kugou.com/search", StringComparison.Ordinal))
            {
                capturedKugouStep2Url = url;
                return Task.FromResult(JsonOk("""
                    {"status":200,"candidates":[{"id":"139715269","accesskey":"kgak240","song":"搁浅","singer":"周杰伦","duration":240273}]}
                    """));
            }

            if (url.Contains("lyrics.kugou.com/download", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk($$"""{"status":200,"content":"{{encryptedKrc}}"}"""));
            }

            if (url.Contains("lrclib.net/api/search", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    [{"id":29447438,"trackName":"搁浅(live04)","artistName":"周杰伦","albumName":"无与伦比","duration":261,"syncedLyrics":"[00:25.00]Live 04"}]
                    """));
            }

            return Task.FromResult(JsonOk("{}"));
        });

        var track = new TrackMetadata(
            new TrackKey("cloudmusic|搁浅|周杰伦"),
            Title: "搁浅",
            Artists: new[] { "周杰伦" },
            Album: string.Empty,
            DurationMs: null);

        using var engine = new LyricsEngine(_tempDir, handler);

        // 1. ResolveAsync rejects NetEase 72s cover, falls back through QQ client_search_cp, skips 48s clip & fake-instrumental stub, and lands on 102065750 studio QRC!
        LyricsResolveResult resolved = await engine.ResolveAsync(track, new TrackPreference(null, 0), LyricSettings.CreateDefault(), forceBypassCache: true, CancellationToken.None);
        Assert.NotNull(resolved.Document);
        Assert.Equal(LyricProvider.QQMusic, resolved.Document!.Source.Provider);
        Assert.Equal("001Bbywq2gicae:102065750", resolved.Document.Source.Id);
        Assert.Equal(SyncLevel.SyllableSynced, resolved.Document.Sync);
        Assert.Equal(240_000L, resolved.Document.InferredDurationMs);
        Assert.Equal("久未放晴的天空", resolved.Document.Lines[0].Text);

        // 2. SearchAsync verifies Kugou 2-step search passes exact hash & duration=240000
        IReadOnlyList<LyricCandidate> allCandidates = await engine.SearchAsync(track, "搁浅 周杰伦", LyricSettings.CreateDefault(), CancellationToken.None);
        Assert.NotNull(capturedKugouStep2Url);
        Assert.Contains("hash=8141faa45aad5bcff5ff9873b89709e3", capturedKugouStep2Url!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("duration=240000", capturedKugouStep2Url!, StringComparison.Ordinal);

        LyricCandidate kugouStudio = Assert.Single(allCandidates, c => c.Source.Provider == LyricProvider.Kugou);
        Assert.Equal("七里香", kugouStudio.Album);
        Assert.True(kugouStudio.MatchScore >= 0.98);

        // LRCLIB "搁浅(live04)" is tagged Live and ranked strictly below studio tracks
        LyricCandidate lrclibLive04 = Assert.Single(allCandidates, c => c.Source.Provider == LyricProvider.LRCLIB);
        Assert.Equal("Live", lrclibLive04.EditionTag);
        Assert.True(lrclibLive04.MatchScore < 0.72, $"Expected 搁浅(live04) score < 0.72, got {lrclibLive04.MatchScore}");
    }

    [Fact]
    public void Bug4_TrackMatcher_CatchesGluedEditionsShortSnippetsAndPenalizesUnrequestedVariants()
    {
        var baseTrack = new TrackMetadata(
            new TrackKey("k1"),
            Title: "搁浅",
            Artists: new[] { "周杰伦" },
            Album: string.Empty,
            DurationMs: null);

        // Glued digit/CJK edition tokens that previously escaped \b...\b
        Assert.Equal("Live", TrackMatcher.ExtractEditionTag("搁浅(live04)"));
        Assert.Equal("Live", TrackMatcher.ExtractEditionTag("搁浅live现场"));
        Assert.Equal("Cover", TrackMatcher.ExtractEditionTag("搁浅cover"));
        Assert.Equal("Cover", TrackMatcher.ExtractEditionTag("搁浅 (翻唱版)"));
        Assert.Equal("Cover", TrackMatcher.ExtractEditionTag("搁浅(原唱：周杰伦)"));
        Assert.Equal("Instrumental", TrackMatcher.ExtractEditionTag("搁浅伴奏"));
        Assert.Equal("Short", TrackMatcher.ExtractEditionTag("搁浅 (高潮铃声)"));
        Assert.Equal("Short", TrackMatcher.ExtractEditionTag("搁浅 - 纯享片段"));
        Assert.Equal("DJ", TrackMatcher.ExtractEditionTag("搁浅dj版"));
        Assert.Equal("Remix", TrackMatcher.ExtractEditionTag("搁浅remix"));
        Assert.Equal("Speed", TrackMatcher.ExtractEditionTag("搁浅 (加快0.8x)"));
        Assert.Equal("Speed", TrackMatcher.ExtractEditionTag("搁浅 (慢速1.2x版)"));

        // Ensure English words containing "live"/"cover" substrings do NOT false-positive
        Assert.Equal(string.Empty, TrackMatcher.ExtractEditionTag("Stay Alive"));
        Assert.Equal(string.Empty, TrackMatcher.ExtractEditionTag("Discover"));

        // Suspiciously short (< 85s) candidate gets -0.30 penalty when target DurationMs is null and title doesn't request short
        var fullEval = TrackMatcher.Evaluate(baseTrack, "搁浅", "周杰伦", "七里香", 240_000);
        var shortEval = TrackMatcher.Evaluate(baseTrack, "搁浅", "周杰伦", "", 59_036);
        Assert.Equal(1.00, fullEval.Score, precision: 4);
        Assert.Equal(0.70, shortEval.Score, precision: 4);

        // Explicit short/intro track is NOT penalized for < 85s
        var introTrack = baseTrack with { Title = "Intro (片段)" };
        var introEval = TrackMatcher.Evaluate(introTrack, "Intro (片段)", "周杰伦", "七里香", 48_000);
        Assert.Equal(1.00, introEval.Score, precision: 4);
    }

    [Fact]
    public async Task Bug5_SqliteLyricsCache_SchemaVersion4_WipesPoisonedV2BindingsOnStartup()
    {
        Assert.Equal(4, SqliteLyricsCache.CurrentSchemaVersion);

        string dbPath = Path.Combine(_tempDir, "poisoned_v2_cache.db");
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false };
        using (var v2Conn = new SqliteConnection(csb.ToString()))
        {
            v2Conn.Open();
            using SqliteCommand cmd = v2Conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA user_version = 2;
                CREATE TABLE source_lyrics (
                    provider INTEGER NOT NULL,
                    source_id TEXT NOT NULL,
                    doc_json TEXT NOT NULL,
                    updated_utc_ms INTEGER NOT NULL,
                    PRIMARY KEY (provider, source_id)
                );
                CREATE TABLE track_bindings (
                    lookup_key TEXT PRIMARY KEY,
                    provider INTEGER NOT NULL,
                    source_id TEXT NOT NULL,
                    match_score REAL NOT NULL,
                    updated_utc_ms INTEGER NOT NULL
                );
                INSERT INTO source_lyrics VALUES (3, 'poisoned59s:ak', '{"source":{"provider":3,"id":"poisoned59s:ak"},"sync":2,"inferredDurationMs":59036,"lines":[]}', 100);
                INSERT INTO track_bindings VALUES ('スパークル movie ver|a:radwimps', 3, 'poisoned59s:ak', 0.86, 100);
                INSERT INTO source_lyrics VALUES (4, '29447438', '{"source":{"provider":4,"id":"29447438"},"sync":1,"inferredDurationMs":261000,"lines":[]}', 100);
                INSERT INTO track_bindings VALUES ('搁浅|a:周杰伦', 4, '29447438', 0.95, 100);
                """;
            cmd.ExecuteNonQuery();
        }

        using (var cache = new SqliteLyricsCache(dbPath))
        {
            LyricDocument? sparkle = await cache.TryGetByTrackKeysAsync(new[] { "スパークル movie ver|a:radwimps" }, CancellationToken.None);
            LyricDocument? geqian = await cache.TryGetByTrackKeysAsync(new[] { "搁浅|a:周杰伦" }, CancellationToken.None);
            Assert.Null(sparkle);
            Assert.Null(geqian);
        }

        using (var verifyConn = new SqliteConnection(csb.ToString()))
        {
            verifyConn.Open();
            using SqliteCommand verCmd = verifyConn.CreateCommand();
            verCmd.CommandText = "PRAGMA user_version;";
            int ver = Convert.ToInt32(verCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            Assert.Equal(SqliteLyricsCache.CurrentSchemaVersion, ver);
        }
    }

    [Fact]
    public void P1_CompareCandidates_And_QqSort_SatisfyStrictWeakOrderTransitivityAcrossFuzzedCandidates()
    {
        var settings = LyricSettings.CreateDefault();
        var rng = new Random(20261127);
        SyncLevel[] syncs = { SyncLevel.Plain, SyncLevel.LineSynced, SyncLevel.SyllableSynced, SyncLevel.Instrumental };
        LyricProvider[] providers = { LyricProvider.NetEase, LyricProvider.QQMusic, LyricProvider.Kugou, LyricProvider.LRCLIB };
        long?[] durations = { null, 48_000L, 59_036L, 172_000L, 240_000L, 243_000L, 269_000L, 534_532L };
        double[] trickyScores = { 0.55, 0.62, 0.86, 0.879, 0.88, 0.900, 0.904, 0.908, 0.92, 0.949, 0.950, 0.955, 0.960, 1.00 };

        foreach (long? authDur in new long?[] { null, 240_000L, 534_532L })
        {
            var pool = new List<LyricCandidate>(60);
            for (int i = 0; i < 60; i++)
            {
                double score = i < trickyScores.Length
                    ? trickyScores[i]
                    : Math.Round(0.50 + rng.NextDouble() * 0.50, 4);
                pool.Add(new LyricCandidate(
                    Source: new SourceRef(providers[rng.Next(providers.Length)], $"id-{i}"),
                    Title: $"Song {i}",
                    Artist: "Artist",
                    Album: i % 2 == 0 ? "Album" : string.Empty,
                    DurationMs: durations[rng.Next(durations.Length)],
                    Sync: syncs[rng.Next(syncs.Length)],
                    MatchScore: score,
                    EditionTag: string.Empty));
            }

            int Cmp(LyricCandidate a, LyricCandidate b) => LyricsEngine.CompareCandidates(
                a.Sync, a.MatchScore, a.Source.Provider, a.DurationMs,
                b.Sync, b.MatchScore, b.Source.Provider, b.DurationMs,
                authDur, settings, instrumentalRequested: false);

            // Exhaustive O(N^3) verification of irreflexivity, antisymmetry, and transitivity across all 216,000 triples!
            for (int i = 0; i < pool.Count; i++)
            {
                Assert.Equal(0, Cmp(pool[i], pool[i]));
                for (int j = 0; j < pool.Count; j++)
                {
                    int ij = Math.Sign(Cmp(pool[i], pool[j]));
                    int ji = Math.Sign(Cmp(pool[j], pool[i]));
                    Assert.Equal(-ji, ij);

                    if (ij <= 0)
                    {
                        for (int k = 0; k < pool.Count; k++)
                        {
                            if (Cmp(pool[j], pool[k]) <= 0)
                            {
                                Assert.True(Cmp(pool[i], pool[k]) <= 0, $"Intransitivity detected at ({i}, {j}, {k}) with authDur={authDur}");
                            }
                        }
                    }
                }
            }

            // Stress .NET IntroSort across 25 random shuffles of the 60-element list
            for (int trial = 0; trial < 25; trial++)
            {
                List<LyricCandidate> copy = pool.OrderBy(_ => rng.Next()).ToList();
                copy.Sort(Cmp);
                for (int idx = 0; idx + 1 < copy.Count; idx++)
                {
                    Assert.True(Cmp(copy[idx], copy[idx + 1]) <= 0);
                }
            }
        }
    }

    [Fact]
    public async Task P2_CreditOnlyYrcQrcFallbackToLrc_HashlessKugouDurationIsolation_AndGenuineShortAlbumTrack()
    {
        const string creditOnlyQrc = "<QrcInfos><LyricInfo LyricCount=\"1\"><Lyric_1 LyricType=\"1\" LyricContent=\"[0,1000]作词：方文山(0,1000)\n[1000,1000]作曲：周杰伦(1000,1000)\"/></LyricInfo></QrcInfos>";
        string encryptedCreditQrc = QrcDecrypter.EncryptToHex(creditOnlyQrc);
        string encryptedShortAlbumKrc = KrcDecrypter.EncryptToBase64("[1000,2000]<0,1000,0>Her <1000,1000,0>Majesty\n[4000,2000]<0,2000,0>pretty nice girl");

        // 1. NetEase credit-only YRC + QQ credit-only QRC must both fall back to full timed LRC rather than failing the song!
        var creditFallbackHandler = new MockHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("music.163.com/api/cloudsearch/pc", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"result":{"songs":[{"id":501,"name":"测试曲","ar":[{"name":"测试歌手"}],"al":{"name":"测试专辑"},"dt":210000}]}}
                    """));
            }

            if (url.Contains("interface3.music.163.com/api/song/lyric/v1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {
                      "yrc": { "lyric": "{\"t\":0,\"c\":[{\"tx\":\"作词: 甲\"}]}\n{\"t\":1000,\"c\":[{\"tx\":\"作曲: 乙\"}]}" },
                      "lrc": { "lyric": "[00:00.00]作词: 甲\n[00:12.00]第一句真实歌词\n[00:16.00]第二句真实歌词\n[00:20.00]第三句真实歌词" }
                    }
                    """));
            }

            if (url.Contains("c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg", StringComparison.Ordinal))
            {
                return Task.FromResult(XmlOk($"<qqlyric><content><![CDATA[{encryptedCreditQrc}]]></content></qqlyric>"));
            }

            if (url.Contains("c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"lyric":"[00:00.00]作词：方文山\n[00:15.00]窗外的麻雀\n[00:19.00]在电线杆上多嘴\n[00:23.00]你说这一句"}
                    """));
            }

            return Task.FromResult(JsonOk("{}"));
        });

        using (var engine = new LyricsEngine(Path.Combine(_tempDir, "CreditFallback"), creditFallbackHandler))
        {
            var netEaseOnly = LyricSettings.CreateDefault() with { EnabledProviders = new[] { LyricProvider.NetEase } };
            var t1 = new TrackMetadata(new TrackKey("cf1"), "测试曲", new[] { "测试歌手" }, string.Empty, null);
            LyricsResolveResult neRes = await engine.ResolveAsync(t1, new TrackPreference(null, 0), netEaseOnly, forceBypassCache: true, CancellationToken.None);
            Assert.NotNull(neRes.Document);
            Assert.Equal(SyncLevel.LineSynced, neRes.Document!.Sync);
            Assert.Contains(neRes.Document.Lines, l => l.Text.Contains("第一句真实歌词", StringComparison.Ordinal));

            LyricDocument? qqFetched = await engine.FetchBySourceAsync(new SourceRef(LyricProvider.QQMusic, "001mid:8888"), preferSimplifiedChinese: true, CancellationToken.None);
            Assert.NotNull(qqFetched);
            Assert.Equal(SyncLevel.LineSynced, qqFetched!.Sync);
            Assert.Contains(qqFetched.Lines, l => l.Text.Contains("窗外的麻雀", StringComparison.Ordinal));
        }

        // 2. Hashless Kugou fallback (when Step-2 hash lookup returns empty candidates) must NEVER stamp target's 240,000ms onto a duration-less candidate!
        var kugouHashlessHandler = new MockHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("mobilecdn.kugou.com/api/v3/search/song", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"status":1,"data":{"info":[{"hash":"deadhash123","songname":"Mystery Song","singername":"Artist X","album_name":"LP","duration":240}]}}
                    """));
            }

            if (url.Contains("lyrics.kugou.com/search", StringComparison.Ordinal))
            {
                if (url.Contains("hash=deadhash123", StringComparison.Ordinal))
                {
                    // Step-2 with hash returns 0 candidates -> must fall back to hashless search!
                    return Task.FromResult(JsonOk("""{"status":200,"candidates":[]}"""));
                }

                // Hashless candidate omits "duration" -> DurationMs MUST stay null, NOT inherit 240,000ms!
                return Task.FromResult(JsonOk("""
                    {"status":200,"candidates":[{"id":"hashless1","accesskey":"ak1","song":"Mystery Song","singer":"Artist X"}]}
                    """));
            }

            return Task.FromResult(JsonOk("{}"));
        });

        using (var kgEngine = new LyricsEngine(Path.Combine(_tempDir, "KgIsolation"), kugouHashlessHandler))
        {
            var targetWithDur = new TrackMetadata(new TrackKey("m1"), "Mystery Song", new[] { "Artist X" }, string.Empty, DurationMs: 240_000);
            var kgSettings = LyricSettings.CreateDefault() with { EnabledProviders = new[] { LyricProvider.Kugou } };
            IReadOnlyList<LyricCandidate> cands = await kgEngine.SearchAsync(targetWithDur, "Mystery Song Artist X", kgSettings, CancellationToken.None);
            LyricCandidate single = Assert.Single(cands);
            Assert.Equal("hashless1:ak1", single.Source.Id);
            Assert.Null(single.DurationMs);
        }

        // 3. Genuine < 85s studio track on an official album ("Her Majesty" - 23s) resolves when no >= 85s studio track exists
        var shortStudioHandler = new MockHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("mobilecdn.kugou.com/api/v3/search/song", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"status":1,"data":{"info":[{"hash":"hm23hash","songname":"Her Majesty","singername":"The Beatles","album_name":"Abbey Road","duration":23}]}}
                    """));
            }

            if (url.Contains("lyrics.kugou.com/search", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"status":200,"candidates":[{"id":"hm23","accesskey":"hmak","song":"Her Majesty","singer":"The Beatles","duration":23000}]}
                    """));
            }

            if (url.Contains("lyrics.kugou.com/download", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk($$"""{"status":200,"content":"{{encryptedShortAlbumKrc}}"}"""));
            }

            return Task.FromResult(JsonOk("{}"));
        });

        using (var shortEngine = new LyricsEngine(Path.Combine(_tempDir, "ShortAlbum"), shortStudioHandler))
        {
            var hmTrack = new TrackMetadata(new TrackKey("hm"), "Her Majesty", new[] { "The Beatles" }, string.Empty, DurationMs: null);
            LyricsResolveResult hmRes = await shortEngine.ResolveAsync(hmTrack, new TrackPreference(null, 0), LyricSettings.CreateDefault(), forceBypassCache: true, CancellationToken.None);
            Assert.NotNull(hmRes.Document);
            Assert.Equal(LyricProvider.Kugou, hmRes.Document!.Source.Provider);
            Assert.Equal(23_000L, hmRes.Document.InferredDurationMs);
        }
    }

    [Fact]
    public async Task LiveApiGate_JayChou_MaoBuyi_Sparkle_Huahuo_EndToEndResolution()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SILL_RUN_LIVE_LYRICS_VERIFY"), "1", StringComparison.Ordinal))
        {
            return;
        }

        string liveCacheDir = Path.Combine(_tempDir, "LiveGateCache");
        Directory.CreateDirectory(liveCacheDir);

        using var engine = new LyricsEngine(liveCacheDir);
        var settings = LyricSettings.CreateDefault();
        var pref = new TrackPreference(null, 0);

        // 0. Direct QQ QRC Decrypter verification on real musicid=97773 ("晴天 - 周杰伦")
        using (var rawHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(6) })
        {
            rawHttp.DefaultRequestHeaders.Referrer = new Uri("https://y.qq.com/");
            string qrcXml97773 = await rawHttp.GetStringAsync("https://c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg?version=15&miniversion=82&lrctype=4&musicid=97773");
            LyricDocument? qrcDoc97773 = QrcParser.Parse(qrcXml97773, new SourceRef(LyricProvider.QQMusic, "0039MnYb0qxYhV:97773"));
            Assert.NotNull(qrcDoc97773);
            Assert.Equal(SyncLevel.SyllableSynced, qrcDoc97773!.Sync);
            Assert.True(qrcDoc97773.Lines.Count >= 25, $"Expected full QRC lines for 晴天 (97773), got {qrcDoc97773.Lines.Count}");
            Assert.Contains(qrcDoc97773.Lines, l => l.Text.Contains("小黄花", StringComparison.Ordinal) && l.Syllables.Count > 0);
            _output.WriteLine($"[QRC 97773 Direct] lines={qrcDoc97773.Lines.Count}, sync={qrcDoc97773.Sync}, sample='{qrcDoc97773.Lines.First(l => l.Text.Contains("小黄花", StringComparison.Ordinal)).Text}'");
        }

        var testCases = new (string Title, string Artist, long MinDurMs, long MaxDurMs, bool RequireSyllableSync, string ExpectedKeyword)[]
        {
            ("搁浅", "周杰伦", 230_000, 250_000, true, "风筝"),
            ("晴天", "周杰伦", 260_000, 278_000, true, "小黄花"),
            ("爱情神话", "毛不易", 258_000, 275_000, true, ""),
            ("消愁", "毛不易", 252_000, 270_000, false, "一杯敬"),
            ("每当我看到一只飞鸟停住", "毛不易", 250_000, 270_000, true, "飞鸟"),
            ("スパークル (movie ver.)", "RADWIMPS", 528_000, 542_000, true, "世界"),
            ("花火", "RADWIMPS", 400_000, 542_000, true, "世界"),
            ("花火", "梁咏琪", 185_000, 202_000, true, "原来风雪"),
            ("花火", "汪峰", 374_000, 392_000, true, "现在我")
        };

        foreach (var tc in testCases)
        {
            // Stock cloudmusic.exe SMTC scenario: DurationMs = null, Album = ""!
            var track = new TrackMetadata(
                new TrackKey($"live|{tc.Title}|{tc.Artist}"),
                Title: tc.Title,
                Artists: new[] { tc.Artist },
                Album: string.Empty,
                DurationMs: null);

            LyricsResolveResult res = await engine.ResolveAsync(track, pref, settings, forceBypassCache: true, CancellationToken.None);
            Assert.NotNull(res.Document);

            LyricDocument doc = res.Document!;
            long dur = doc.InferredDurationMs ?? 0;
            LyricLine? sampleTimed = doc.Lines.FirstOrDefault(l => l.StartMs is > 10_000);

            _output.WriteLine(
                $"[LIVE OK] {tc.Title} - {tc.Artist} => Provider={doc.Source.Provider}, Id={doc.Source.Id}, Sync={doc.Sync}, " +
                $"DurMs={dur}, Lines={doc.Lines.Count}, Diag={res.DiagnosticStatus}, Sample=[{sampleTimed?.StartMs}ms] '{sampleTimed?.Text}'");

            Assert.InRange(dur, tc.MinDurMs, tc.MaxDurMs);
            Assert.True(doc.Lines.Count >= 15, $"Expected full studio lyrics (>= 15 lines) for {tc.Title}, got {doc.Lines.Count}");
            if (tc.RequireSyllableSync)
            {
                Assert.Equal(SyncLevel.SyllableSynced, doc.Sync);
                Assert.Contains(doc.Lines, l => l.Syllables.Count >= 2);
            }
            else
            {
                Assert.True(doc.Sync is SyncLevel.SyllableSynced or SyncLevel.LineSynced);
            }

            if (!string.IsNullOrEmpty(tc.ExpectedKeyword))
            {
                Assert.Contains(doc.Lines, l => l.Text.Contains(tc.ExpectedKeyword, StringComparison.Ordinal));
            }
        }

        // Also verify Kugou 2-step standalone resolution on Jay Chou ("晴天 - 周杰伦") when NetEase & QQ are disabled!
        var kugouOnlySettings = settings with { EnabledProviders = new[] { LyricProvider.Kugou } };
        var jayTrack = new TrackMetadata(new TrackKey("kg|晴天|周杰伦"), "晴天", new[] { "周杰伦" }, string.Empty, null);
        LyricsResolveResult kgRes = await engine.ResolveAsync(jayTrack, pref, kugouOnlySettings, forceBypassCache: true, CancellationToken.None);
        Assert.NotNull(kgRes.Document);
        Assert.Equal(LyricProvider.Kugou, kgRes.Document!.Source.Provider);
        Assert.Equal(SyncLevel.SyllableSynced, kgRes.Document.Sync);
        Assert.InRange(kgRes.Document.InferredDurationMs ?? 0, 260_000, 278_000);
        _output.WriteLine($"[LIVE KUGOU 2-STEP OK] 晴天 - 周杰伦 => Id={kgRes.Document.Source.Id}, Sync={kgRes.Document.Sync}, DurMs={kgRes.Document.InferredDurationMs}, Lines={kgRes.Document.Lines.Count}");
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage XmlOk(string xml) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(xml, Encoding.UTF8, "text/xml")
        };

    private sealed class MockHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        public Task<HttpResponseMessage> InvokeAsync(HttpRequestMessage req, CancellationToken ct) => fn(req, ct);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
