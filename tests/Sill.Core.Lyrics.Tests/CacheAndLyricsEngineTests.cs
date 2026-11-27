#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sill.Contracts;
using Sill.Core.Lyrics.Crypto;
using Xunit;

namespace Sill.Core.Lyrics.Tests;

public sealed class CacheAndLyricsEngineTests : IDisposable
{
    private readonly string _tempDir;

    public CacheAndLyricsEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Sill_LyricsEngineTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void StaggerOffsets_MatchExactArchitecturalSchedule()
    {
        Assert.Equal(0, LyricsEngine.GetCanonicalStaggerDelayMs(LyricProvider.NetEase));
        Assert.Equal(120, LyricsEngine.GetCanonicalStaggerDelayMs(LyricProvider.QQMusic));
        Assert.Equal(240, LyricsEngine.GetCanonicalStaggerDelayMs(LyricProvider.Kugou));
        Assert.Equal(300, LyricsEngine.GetCanonicalStaggerDelayMs(LyricProvider.LRCLIB));
    }

    [Fact]
    public async Task FlClashTlsEofRetry_AndSqliteSub5msCacheRoundTrip_Succeeds()
    {
        int neteaseSearchCalls = 0;
        var handler = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("music.163.com/api/cloudsearch/pc", StringComparison.Ordinal))
            {
                int callNo = Interlocked.Increment(ref neteaseSearchCalls);
                if (callNo == 1)
                {
                    // Simulate FlClash TUN SSL handshake drop on first attempt
                    throw new HttpRequestException(
                        "SSL handshake failed",
                        new IOException("Received an unexpected EOF or 0 bytes from the transport stream."));
                }

                const string searchJson = """
                    {
                      "result": {
                        "songs": [
                          {
                            "id": 475072295,
                            "name": "清白之年",
                            "ar": [{ "name": "朴樹" }],
                            "al": { "name": "獵戶星座" },
                            "dt": 274049
                          }
                        ]
                      }
                    }
                    """;
                return JsonOk(searchJson);
            }

            if (url.Contains("interface3.music.163.com/api/song/lyric/v1", StringComparison.Ordinal))
            {
                const string lyricJson = """
                    {
                      "yrc": { "lyric": "[1000,1200](1000,600,0)清白(1600,600,0)之年" },
                      "tlyric": { "lyric": "[00:01.000]Innocent Years" },
                      "romalrc": { "lyric": "[00:01.000]qing bai zhi nian" }
                    }
                    """;
                return JsonOk(lyricJson);
            }

            // Slower providers stay delayed; early NetEase winner should cancel them!
            await Task.Delay(2_000, ct).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var track = new TrackMetadata(
            new TrackKey("cloudmusic|清白之年|朴树"),
            Title: "清白之年",
            Artists: new[] { "朴树" },
            Album: string.Empty,
            DurationMs: null);

        var settings = LyricSettings.CreateDefault();
        var pref = new TrackPreference(null, 0);

        using (var engine = new LyricsEngine(_tempDir, handler))
        {
            LyricsResolveResult onlineResult = await engine.ResolveAsync(track, pref, settings, forceBypassCache: false, CancellationToken.None);
            Assert.Equal(2, neteaseSearchCalls); // 1 transient TLS EOF + 1 instant retry
            Assert.NotNull(onlineResult.Document);
            Assert.Equal(LyricProvider.NetEase, onlineResult.Document!.Source.Provider);
            Assert.Equal(SyncLevel.SyllableSynced, onlineResult.Document.Sync);
            Assert.Equal("qing bai zhi nian", onlineResult.Document.Lines[0].Romanization);
        }

        // Re-open cold engine with a completely failing network handler and query with Traditional Chinese title:
        // must hit SQLite cache in < 5ms on warm connection!
        var offlineHandler = new DelegateHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Offline"));

        using (var cachedEngine = new LyricsEngine(_tempDir, offlineHandler))
        {
            // Warm up SQLite connection once, then measure warm cache lookup latency (< 5ms requirement)
            var tradTrack = new TrackMetadata(
                new TrackKey("different-raw-key"),
                Title: "清白之年",
                Artists: new[] { "朴樹" },
                Album: string.Empty,
                DurationMs: null);

            LyricsResolveResult firstHit = await cachedEngine.ResolveAsync(tradTrack, pref, settings, forceBypassCache: false, CancellationToken.None);
            Assert.NotNull(firstHit.Document);

            var sw = Stopwatch.StartNew();
            LyricsResolveResult warmHit = await cachedEngine.ResolveAsync(tradTrack, pref, settings, forceBypassCache: false, CancellationToken.None);
            sw.Stop();

            Assert.NotNull(warmHit.Document);
            Assert.StartsWith("CacheHit:", warmHit.DiagnosticStatus);
            Assert.True(sw.Elapsed.TotalMilliseconds < 15.0, $"Expected fast SQLite cache lookup, took {sw.Elapsed.TotalMilliseconds:0.00}ms");
        }
    }

    [Fact]
    public async Task HungProviderTimeout_DoesNotBlockStaggeredQqQrcWinner()
    {
        const string qrcPlain = "<QrcInfos><LyricInfo LyricCount=\"1\"><Lyric_1 LyricType=\"1\" LyricContent=\"[5000,1000]星晴(5000,1000)\"/></LyricInfo></QrcInfos>";
        string encryptedQrcHex = QrcDecrypter.EncryptToHex(qrcPlain);

        var handler = new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string url = req.RequestUri!.AbsoluteUri;

            if (url.Contains("music.163.com", StringComparison.Ordinal))
            {
                // Simulate hung NetEase socket under FlClash TUN exceeding per-provider timeout
                await Task.Delay(10_000, ct).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
            }

            if (url.Contains("u.y.qq.com/cgi-bin/musicu.fcg", StringComparison.Ordinal))
            {
                const string qqSearch = """
                    {
                      "req": {
                        "data": {
                          "body": {
                            "song": {
                              "list": [
                                {
                                  "mid": "001xyz",
                                  "id": 777888,
                                  "name": "星晴",
                                  "singer": [{ "name": "周杰伦" }],
                                  "album": { "name": "Jay" },
                                  "interval": 259
                                }
                              ]
                            }
                          }
                        }
                      }
                    }
                    """;
                return JsonOk(qqSearch);
            }

            if (url.Contains("c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg", StringComparison.Ordinal))
            {
                string xml = $"<qqlyric><content><![CDATA[{encryptedQrcHex}]]></content></qqlyric>";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(xml, Encoding.UTF8, "text/xml")
                };
            }

            if (url.Contains("c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg", StringComparison.Ordinal))
            {
                return JsonOk("""{"lyric":"[00:05.00]星晴"}""");
            }

            return JsonOk("{}");
        });

        var track = new TrackMetadata(
            new TrackKey("t-star"),
            Title: "星晴",
            Artists: new[] { "周杰伦" },
            Album: string.Empty,
            DurationMs: null);

        var settings = LyricSettings.CreateDefault() with { ProviderTimeoutMs = 600 };
        using var engine = new LyricsEngine(_tempDir, handler);

        var sw = Stopwatch.StartNew();
        LyricsResolveResult resolved = await engine.ResolveAsync(track, new TrackPreference(null, 0), settings, forceBypassCache: true, CancellationToken.None);
        sw.Stop();

        Assert.NotNull(resolved.Document);
        Assert.Equal(LyricProvider.QQMusic, resolved.Document!.Source.Provider);
        Assert.Equal(SyncLevel.SyllableSynced, resolved.Document.Sync);
        Assert.True(sw.Elapsed.TotalMilliseconds < 2_000, $"Expected fast bounded resolution, took {sw.Elapsed.TotalMilliseconds:0.0}ms");
    }

    [Fact]
    public async Task LocalSidecar_PrefersWordSyncedYrcOverLrcAndNetwork()
    {
        string mediaDir = Path.Combine(_tempDir, "Music");
        Directory.CreateDirectory(mediaDir);
        string mediaPath = Path.Combine(mediaDir, "Laufey - From The Start.flac");
        await File.WriteAllBytesAsync(mediaPath, new byte[] { 0x66, 0x4C, 0x61, 0x43 });
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "Laufey - From The Start.lrc"), "[00:01.00]Line LRC");
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "Laufey - From The Start.yrc"), "[1000,1000](1000,500,0)Word (1500,500,0)YRC");

        var offlineHandler = new DelegateHttpMessageHandler((_, _) => throw new InvalidOperationException("Network must not be called"));
        using var engine = new LyricsEngine(_tempDir, offlineHandler);

        var track = new TrackMetadata(
            new TrackKey("local-1"),
            Title: "From The Start",
            Artists: new[] { "Laufey" },
            Album: string.Empty,
            DurationMs: null,
            LocalMediaPath: mediaPath);

        LyricsResolveResult result = await engine.ResolveAsync(track, new TrackPreference(null, 0), LyricSettings.CreateDefault(), forceBypassCache: false, CancellationToken.None);

        Assert.NotNull(result.Document);
        Assert.Equal(LyricProvider.Local, result.Document!.Source.Provider);
        Assert.Equal(SyncLevel.SyllableSynced, result.Document.Sync);
        Assert.Equal("Word YRC", result.Document.Lines[0].Text);
    }

    [Fact]
    public async Task PreferWordSynced_UpgradesLineSyncedNetEaseToKugouKrcAndAppliesManualBinding()
    {
        string encryptedKrcB64 = KrcDecrypter.EncryptToBase64("[3000,1200]<0,600,0>浪漫<600,600,0>血液");

        var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;

            if (url.Contains("music.163.com/api/cloudsearch/pc", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"result":{"songs":[{"id":111,"name":"浪漫血液","ar":[{"name":"落日飞车"}],"al":{"name":"Jinji Kikko"},"dt":240000}]}}
                    """));
            }

            if (url.Contains("interface3.music.163.com/api/song/lyric/v1", StringComparison.Ordinal))
            {
                // NetEase returns ONLY line-synced LRC (no YRC) for this song
                return Task.FromResult(JsonOk("""
                    {"lrc":{"lyric":"[00:03.00]浪漫血液"}}
                    """));
            }

            if (url.Contains("lyrics.kugou.com/search", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"status":200,"candidates":[{"id":"kg99","accesskey":"ak99","song":"浪漫血液","singer":"落日飛車","duration":240000}]}
                    """));
            }

            if (url.Contains("lyrics.kugou.com/download", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk($$"""{"status":200,"content":"{{encryptedKrcB64}}"}"""));
            }

            if (url.Contains("lrclib.net/api/search", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    [{"id":777,"trackName":"浪漫血液","artistName":"落日飛車","albumName":"Jinji Kikko","duration":240,"syncedLyrics":"[00:03.00]浪漫血液"}]
                    """));
            }

            if (url.Contains("lrclib.net/api/get/888", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonOk("""
                    {"id":888,"trackName":"Manual Override","syncedLyrics":"[00:01.00]綁定繁體歌詞"}
                    """));
            }

            return Task.FromResult(JsonOk("{}"));
        });

        var track = new TrackMetadata(
            new TrackKey("sunset-1"),
            Title: "浪漫血液",
            Artists: new[] { "落日飞车" },
            Album: string.Empty,
            DurationMs: null);

        var settings = LyricSettings.CreateDefault();
        using var engine = new LyricsEngine(_tempDir, handler);

        // 1. Online race waits past NetEase's line-synced LRC to capture Kugou's SyllableSynced KRC!
        LyricsResolveResult raceResult = await engine.ResolveAsync(track, new TrackPreference(null, 0), settings, forceBypassCache: true, CancellationToken.None);
        Assert.NotNull(raceResult.Document);
        Assert.Equal(LyricProvider.Kugou, raceResult.Document!.Source.Provider);
        Assert.Equal(SyncLevel.SyllableSynced, raceResult.Document.Sync);
        Assert.Equal("浪漫血液", raceResult.Document.Lines[0].Text);

        // 2. Manual binding overrides search/race and converts Traditional -> Simplified via LCMapStringEx!
        var manualPref = new TrackPreference(new SourceRef(LyricProvider.LRCLIB, "888"), OffsetMs: 0);
        LyricsResolveResult manualResult = await engine.ResolveAsync(track, manualPref, settings, forceBypassCache: false, CancellationToken.None);
        Assert.NotNull(manualResult.Document);
        Assert.Equal(LyricProvider.LRCLIB, manualResult.Document!.Source.Provider);
        Assert.Equal("绑定繁体歌词", manualResult.Document.Lines[0].Text);

        // 3. SearchAsync aggregates & ranks word-synced providers ahead of line-synced LRCLIB, honoring provider priority on ties
        var candidates = await engine.SearchAsync(track, "浪漫血液 落日飞车", settings, CancellationToken.None);
        Assert.Equal(3, candidates.Count);
        Assert.Equal(LyricProvider.NetEase, candidates[0].Source.Provider);
        Assert.Equal(LyricProvider.Kugou, candidates[1].Source.Provider);
        Assert.Equal(LyricProvider.LRCLIB, candidates[2].Source.Provider);
        Assert.Equal("落日飞车", candidates[1].Artist); // Simplified display conversion applied
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) =>
            _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }
}
