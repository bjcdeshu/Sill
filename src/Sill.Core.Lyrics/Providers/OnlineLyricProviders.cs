#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Sill.Contracts;
using Sill.Core.Lyrics.Matching;
using Sill.Core.Lyrics.Parsers;

namespace Sill.Core.Lyrics.Providers;

internal interface ILyricProviderClient
{
    LyricProvider Provider { get; }

    Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel);

    Task<LyricDocument?> FetchAsync(
        SourceRef source,
        int timeoutMs,
        CancellationToken cancel);
}

internal static class JsonNodeHelpers
{
    public static JsonNode? Field(JsonNode? node, params string[] path)
    {
        JsonNode? cur = node;
        foreach (string key in path)
        {
            if (cur is JsonObject obj && obj.TryGetPropertyValue(key, out JsonNode? next))
            {
                cur = next;
            }
            else
            {
                return null;
            }
        }

        return cur;
    }

    public static JsonArray EmptyArray { get; } = new();

    public static IEnumerable<JsonNode?> Items(JsonNode? node) =>
        node is JsonArray arr ? arr : Enumerable.Empty<JsonNode?>();

    public static string? Str(JsonNode? node)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue(out string? s)) return s;
            if (val.TryGetValue(out long l)) return l.ToString(CultureInfo.InvariantCulture);
            if (val.TryGetValue(out int n)) return n.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    public static long? Long(JsonNode? node)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue(out long l)) return l;
            if (val.TryGetValue(out int i)) return i;
            if (val.TryGetValue(out double d)) return (long)Math.Round(d);
            if (val.TryGetValue(out string? s) &&
                long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    public static double? Double(JsonNode? node)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue(out double d)) return d;
            if (val.TryGetValue(out long l)) return l;
            if (val.TryGetValue(out int i)) return i;
            if (val.TryGetValue(out string? s) &&
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    public static string BuildQuery(params (string Key, string? Value)[] pairs)
    {
        var sb = new StringBuilder();
        foreach ((string k, string? v) in pairs)
        {
            if (v is null) continue;
            if (sb.Length > 0) sb.Append('&');
            sb.Append(Uri.EscapeDataString(k));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(v));
        }

        return sb.ToString();
    }
}

/// <summary>
/// NetEase Cloud Music provider (<c>t = 0ms</c>): <c>YRC</c> word-synced + <c>LRC</c> + <c>tlyric</c> + <c>romalrc</c>.
/// </summary>
internal sealed class NetEaseProviderClient : ILyricProviderClient
{
    private readonly FlClashHttpClient _http;

    public NetEaseProviderClient(FlClashHttpClient http) => _http = http;

    public LyricProvider Provider => LyricProvider.NetEase;

    public async Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel)
    {
        string url = "https://music.163.com/api/cloudsearch/pc?" +
                     JsonNodeHelpers.BuildQuery(("s", query), ("type", "1"), ("limit", "20"));

        JsonNode? json = await _http.SendForJsonAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Referrer = new Uri("https://music.163.com/");
                req.Headers.TryAddWithoutValidation("Cookie", "os=pc");
                return req;
            },
            timeoutMs,
            cancel).ConfigureAwait(false);

        var candidates = new List<LyricCandidate>();
        foreach (JsonNode? song in JsonNodeHelpers.Items(JsonNodeHelpers.Field(json, "result", "songs")))
        {
            if (JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "id")) is not { } id ||
                JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "name")) is not { Length: > 0 } name)
            {
                continue;
            }

            var titles = new List<string> { name };
            foreach (JsonNode? alia in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "alia")))
            {
                if (JsonNodeHelpers.Str(alia) is { Length: > 0 } a) titles.Add(a);
            }

            foreach (JsonNode? tns in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "tns")))
            {
                if (JsonNodeHelpers.Str(tns) is { Length: > 0 } t) titles.Add(t);
            }

            var primaryArtists = new List<string>();
            var allArtistTokens = new List<string>();
            foreach (JsonNode? ar in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "ar")))
            {
                if (JsonNodeHelpers.Str(JsonNodeHelpers.Field(ar, "name")) is { Length: > 0 } arName)
                {
                    primaryArtists.Add(arName);
                    allArtistTokens.Add(arName);
                }

                foreach (JsonNode? alias in JsonNodeHelpers.Items(JsonNodeHelpers.Field(ar, "alias")))
                {
                    if (JsonNodeHelpers.Str(alias) is { Length: > 0 } alStr) allArtistTokens.Add(alStr);
                }

                foreach (JsonNode? tns in JsonNodeHelpers.Items(JsonNodeHelpers.Field(ar, "tns")))
                {
                    if (JsonNodeHelpers.Str(tns) is { Length: > 0 } tnStr) allArtistTokens.Add(tnStr);
                }
            }

            string album = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "al", "name")) ?? string.Empty;
            long? durationMs = JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "dt"));

            TrackMatcher.MatchEvaluation eval = TrackMatcher.Evaluate(track, titles, allArtistTokens, album, durationMs);
            candidates.Add(new LyricCandidate(
                Source: new SourceRef(LyricProvider.NetEase, id.ToString(CultureInfo.InvariantCulture)),
                Title: name,
                Artist: string.Join(" / ", primaryArtists),
                Album: album,
                DurationMs: durationMs is > 0 ? durationMs : null,
                Sync: SyncLevel.SyllableSynced,
                MatchScore: eval.Score,
                EditionTag: eval.EditionTag));
        }

        candidates.Sort((a, b) => b.MatchScore.CompareTo(a.MatchScore));
        return candidates;
    }

    public async Task<LyricDocument?> FetchAsync(
        SourceRef source,
        int timeoutMs,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(source.Id))
        {
            return null;
        }

        string url = "https://interface3.music.163.com/api/song/lyric/v1?" +
                     JsonNodeHelpers.BuildQuery(
                         ("id", source.Id.Trim()),
                         ("lv", "1"),
                         ("tv", "1"),
                         ("yv", "1"),
                         ("rv", "1"));

        JsonNode? json = await _http.SendForJsonAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Referrer = new Uri("https://music.163.com/");
                req.Headers.TryAddWithoutValidation("Cookie", "os=pc");
                return req;
            },
            timeoutMs,
            cancel).ConfigureAwait(false);

        if (json is null)
        {
            return null;
        }

        string? yrc = JsonNodeHelpers.Str(JsonNodeHelpers.Field(json, "yrc", "lyric"));
        string? lrc = JsonNodeHelpers.Str(JsonNodeHelpers.Field(json, "lrc", "lyric"));
        string? tlyric = JsonNodeHelpers.Str(JsonNodeHelpers.Field(json, "tlyric", "lyric"));
        string? romalrc = JsonNodeHelpers.Str(JsonNodeHelpers.Field(json, "romalrc", "lyric"));

        // Pure music flag from NetEase API
        bool pureMusic = JsonNodeHelpers.Field(json, "pureMusic") is JsonValue pm &&
                         pm.TryGetValue(out bool isPure) && isPure;
        if (pureMusic && string.IsNullOrWhiteSpace(yrc) && string.IsNullOrWhiteSpace(lrc))
        {
            return new LyricDocument(
                source,
                SyncLevel.Instrumental,
                null,
                new[] { new LyricLine("纯音乐，请欣赏", 0, null, Array.Empty<LyricSyllable>()) });
        }

        if (!string.IsNullOrWhiteSpace(yrc) &&
            YrcParser.Parse(yrc, source, tlyric, romalrc) is { Lines.Count: > 0 } yrcDoc)
        {
            return yrcDoc;
        }

        if (!string.IsNullOrWhiteSpace(lrc) &&
            LrcParser.Parse(lrc, source, tlyric, romalrc) is { Lines.Count: > 0 } lrcDoc)
        {
            return lrcDoc;
        }

        return null;
    }
}

/// <summary>
/// QQ Music provider (<c>t = 120ms</c>): encrypted <c>QRC</c> 3DES+zlib word-synced + <c>ts</c> + <c>roma</c> + LRC fallback.
/// </summary>
internal sealed class QqMusicProviderClient : ILyricProviderClient
{
    private readonly FlClashHttpClient _http;

    public QqMusicProviderClient(FlClashHttpClient http) => _http = http;

    public LyricProvider Provider => LyricProvider.QQMusic;

    public async Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel)
    {
        var body = new JsonObject
        {
            ["comm"] = new JsonObject { ["ct"] = "19", ["cv"] = "1873", ["uin"] = "0" },
            ["req"] = new JsonObject
            {
                ["module"] = "music.search.SearchCgiService",
                ["method"] = "DoSearchForQQMusicDesktop",
                ["param"] = new JsonObject
                {
                    ["query"] = query,
                    ["num_per_page"] = 20,
                    ["page_num"] = 1,
                    ["search_type"] = 0
                }
            }
        };

        string payloadStr = body.ToJsonString();
        JsonNode? json = await _http.SendForJsonAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
                req.Headers.Referrer = new Uri("https://y.qq.com/");
                req.Content = new StringContent(payloadStr, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
                return req;
            },
            timeoutMs,
            cancel).ConfigureAwait(false);

        var candidates = new List<LyricCandidate>();
        foreach (JsonNode? song in JsonNodeHelpers.Items(JsonNodeHelpers.Field(json, "req", "data", "body", "song", "list")))
        {
            string? mid = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "mid"));
            long? numericId = JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "id"));
            string? name = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "name"));
            if (string.IsNullOrWhiteSpace(name) || (string.IsNullOrWhiteSpace(mid) && !numericId.HasValue))
            {
                continue;
            }

            var singers = new List<string>();
            foreach (JsonNode? s in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "singer")))
            {
                if (JsonNodeHelpers.Str(JsonNodeHelpers.Field(s, "name")) is { Length: > 0 } sName)
                {
                    singers.Add(sName);
                }
            }

            string album = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "album", "name")) ?? string.Empty;
            long? intervalSec = JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "interval"));
            long? durationMs = intervalSec is > 0 ? intervalSec.Value * 1000L : null;

            string combinedId = !string.IsNullOrEmpty(mid) && numericId.HasValue
                ? $"{mid}:{numericId.Value.ToString(CultureInfo.InvariantCulture)}"
                : (mid ?? numericId!.Value.ToString(CultureInfo.InvariantCulture));

            TrackMatcher.MatchEvaluation eval = TrackMatcher.Evaluate(track, new[] { name }, singers, album, durationMs);
            candidates.Add(new LyricCandidate(
                Source: new SourceRef(LyricProvider.QQMusic, combinedId),
                Title: name,
                Artist: string.Join(" / ", singers),
                Album: album,
                DurationMs: durationMs,
                Sync: numericId.HasValue ? SyncLevel.SyllableSynced : SyncLevel.LineSynced,
                MatchScore: eval.Score,
                EditionTag: eval.EditionTag));
        }

        candidates.Sort((a, b) => b.MatchScore.CompareTo(a.MatchScore));
        return candidates;
    }

    public async Task<LyricDocument?> FetchAsync(
        SourceRef source,
        int timeoutMs,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(source.Id))
        {
            return null;
        }

        ParseQqCompositeId(source.Id, out string? songMid, out long? musicId);

        Task<string?>? qrcXmlTask = null;
        if (musicId.HasValue)
        {
            string qrcUrl = "https://c.y.qq.com/qqmusic/fcgi-bin/lyric_download.fcg?" +
                            JsonNodeHelpers.BuildQuery(
                                ("version", "15"),
                                ("miniversion", "82"),
                                ("lrctype", "4"),
                                ("musicid", musicId.Value.ToString(CultureInfo.InvariantCulture)));

            qrcXmlTask = _http.SendForStringAsync(
                () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, qrcUrl);
                    req.Headers.Referrer = new Uri("https://y.qq.com/");
                    return req;
                },
                timeoutMs,
                cancel);
        }

        Task<JsonNode?>? lrcJsonTask = null;
        if (!string.IsNullOrEmpty(songMid))
        {
            string lrcUrl = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?" +
                            JsonNodeHelpers.BuildQuery(
                                ("songmid", songMid),
                                ("format", "json"),
                                ("nobase64", "1"));

            lrcJsonTask = _http.SendForJsonAsync(
                () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, lrcUrl);
                    req.Headers.Referrer = new Uri("https://y.qq.com/");
                    return req;
                },
                timeoutMs,
                cancel);
        }

        string? qrcXml = qrcXmlTask is not null ? await qrcXmlTask.ConfigureAwait(false) : null;
        JsonNode? lrcJson = lrcJsonTask is not null ? await lrcJsonTask.ConfigureAwait(false) : null;

        string? fallbackTrans = JsonNodeHelpers.Str(JsonNodeHelpers.Field(lrcJson, "trans"));

        if (!string.IsNullOrWhiteSpace(qrcXml) &&
            QrcParser.Parse(qrcXml, source, translationPayload: string.IsNullOrWhiteSpace(fallbackTrans) ? null : fallbackTrans) is { Lines.Count: > 0 } qrcDoc)
        {
            return qrcDoc;
        }

        string? plainLrc = JsonNodeHelpers.Str(JsonNodeHelpers.Field(lrcJson, "lyric"));
        if (!string.IsNullOrWhiteSpace(plainLrc) &&
            LrcParser.Parse(plainLrc, source, fallbackTrans) is { Lines.Count: > 0 } lrcDoc)
        {
            return lrcDoc;
        }

        return null;
    }

    private static void ParseQqCompositeId(string rawId, out string? songMid, out long? musicId)
    {
        songMid = null;
        musicId = null;

        string trimmed = rawId.Trim();
        int colon = trimmed.IndexOf(':');
        if (colon > 0)
        {
            songMid = trimmed[..colon];
            if (long.TryParse(trimmed[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                musicId = parsed;
            }

            return;
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long onlyId))
        {
            musicId = onlyId;
        }
        else
        {
            songMid = trimmed;
        }
    }
}

/// <summary>
/// Kugou Music provider (<c>t = 240ms</c>): <c>krc1</c> XOR+zlib word-synced + embedded Base64 translations/romaji.
/// </summary>
internal sealed class KugouProviderClient : ILyricProviderClient
{
    private readonly FlClashHttpClient _http;

    public KugouProviderClient(FlClashHttpClient http) => _http = http;

    public LyricProvider Provider => LyricProvider.Kugou;

    public async Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel)
    {
        var queryPairs = new List<(string Key, string? Value)>
        {
            ("ver", "1"),
            ("man", "yes"),
            ("client", "pc"),
            ("keyword", query)
        };

        if (track.DurationMs is > 0)
        {
            queryPairs.Add(("duration", track.DurationMs.Value.ToString(CultureInfo.InvariantCulture)));
        }

        string searchUrl = "https://lyrics.kugou.com/search?" + JsonNodeHelpers.BuildQuery(queryPairs.ToArray());
        JsonNode? json = await _http.SendForJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, searchUrl),
            timeoutMs,
            cancel).ConfigureAwait(false);

        var candidates = new List<LyricCandidate>();
        foreach (JsonNode? cand in JsonNodeHelpers.Items(JsonNodeHelpers.Field(json, "candidates")))
        {
            string? id = JsonNodeHelpers.Str(JsonNodeHelpers.Field(cand, "id"));
            string? accessKey = JsonNodeHelpers.Str(JsonNodeHelpers.Field(cand, "accesskey"));
            string? songName = JsonNodeHelpers.Str(JsonNodeHelpers.Field(cand, "song"));
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(songName))
            {
                continue;
            }

            string singer = JsonNodeHelpers.Str(JsonNodeHelpers.Field(cand, "singer")) ?? string.Empty;
            long? durationMs = JsonNodeHelpers.Long(JsonNodeHelpers.Field(cand, "duration"));

            TrackMatcher.MatchEvaluation eval = TrackMatcher.Evaluate(
                track,
                songName,
                singer,
                candidateAlbum: null,
                candidateDurationMs: durationMs is > 0 ? durationMs : null);

            candidates.Add(new LyricCandidate(
                Source: new SourceRef(LyricProvider.Kugou, $"{id}:{accessKey}"),
                Title: songName,
                Artist: singer,
                Album: string.Empty,
                DurationMs: durationMs is > 0 ? durationMs : null,
                Sync: SyncLevel.SyllableSynced,
                MatchScore: eval.Score,
                EditionTag: eval.EditionTag));
        }

        candidates.Sort((a, b) => b.MatchScore.CompareTo(a.MatchScore));
        return candidates;
    }

    public async Task<LyricDocument?> FetchAsync(
        SourceRef source,
        int timeoutMs,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(source.Id))
        {
            return null;
        }

        int colon = source.Id.IndexOf(':');
        if (colon <= 0 || colon >= source.Id.Length - 1)
        {
            return null;
        }

        string id = source.Id[..colon];
        string accessKey = source.Id[(colon + 1)..];

        string downloadUrl = "https://lyrics.kugou.com/download?" +
                             JsonNodeHelpers.BuildQuery(
                                 ("ver", "1"),
                                 ("client", "pc"),
                                 ("id", id),
                                 ("accesskey", accessKey),
                                 ("fmt", "krc"),
                                 ("charset", "utf8"));

        JsonNode? json = await _http.SendForJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, downloadUrl),
            timeoutMs,
            cancel).ConfigureAwait(false);

        string? b64Content = JsonNodeHelpers.Str(JsonNodeHelpers.Field(json, "content"));
        if (string.IsNullOrWhiteSpace(b64Content))
        {
            return null;
        }

        return KrcParser.Parse(b64Content, source);
    }
}

/// <summary>
/// LRCLIB open lyrics provider (<c>t = 300ms</c>): synced LRC / enhanced LRC / plain lyrics.
/// </summary>
internal sealed class LrclibProviderClient : ILyricProviderClient
{
    private readonly FlClashHttpClient _http;
    private readonly ConcurrentDictionary<string, (string? Synced, string? Plain, bool Instrumental)> _recentPayloads = new(StringComparer.Ordinal);

    public LrclibProviderClient(FlClashHttpClient http) => _http = http;

    public LyricProvider Provider => LyricProvider.LRCLIB;

    public async Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel)
    {
        string url = "https://lrclib.net/api/search?" + JsonNodeHelpers.BuildQuery(("q", query));
        JsonNode? json = await _http.SendForJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, url),
            timeoutMs,
            cancel,
            requireSuccessStatus: true).ConfigureAwait(false);

        if (_recentPayloads.Count > 256)
        {
            _recentPayloads.Clear();
        }

        var candidates = new List<LyricCandidate>();
        foreach (JsonNode? item in JsonNodeHelpers.Items(json).Take(20))
        {
            if (JsonNodeHelpers.Long(JsonNodeHelpers.Field(item, "id")) is not { } id ||
                JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "trackName")) is not { Length: > 0 } title)
            {
                continue;
            }

            string? synced = JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "syncedLyrics"));
            string? plain = JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "plainLyrics"));
            bool instrumental = JsonNodeHelpers.Field(item, "instrumental") is JsonValue iv &&
                                iv.TryGetValue(out bool inst) && inst;

            if (!instrumental && string.IsNullOrWhiteSpace(synced) && string.IsNullOrWhiteSpace(plain))
            {
                continue;
            }

            string idKey = id.ToString(CultureInfo.InvariantCulture);
            _recentPayloads[idKey] = (synced, plain, instrumental);

            string artist = JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "artistName")) ?? string.Empty;
            string album = JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "albumName")) ?? string.Empty;
            double? durSec = JsonNodeHelpers.Double(JsonNodeHelpers.Field(item, "duration"));
            long? durationMs = durSec is > 0 ? (long)Math.Round(durSec.Value * 1000.0) : null;

            SyncLevel sync = instrumental
                ? SyncLevel.Instrumental
                : !string.IsNullOrWhiteSpace(synced)
                    ? (synced.Contains('<') ? SyncLevel.SyllableSynced : SyncLevel.LineSynced)
                    : SyncLevel.Plain;

            TrackMatcher.MatchEvaluation eval = TrackMatcher.Evaluate(track, title, artist, album, durationMs);
            candidates.Add(new LyricCandidate(
                Source: new SourceRef(LyricProvider.LRCLIB, idKey),
                Title: title,
                Artist: artist,
                Album: album,
                DurationMs: durationMs,
                Sync: sync,
                MatchScore: eval.Score,
                EditionTag: eval.EditionTag));
        }

        candidates.Sort((a, b) => b.MatchScore.CompareTo(a.MatchScore));
        return candidates;
    }

    public async Task<LyricDocument?> FetchAsync(
        SourceRef source,
        int timeoutMs,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(source.Id))
        {
            return null;
        }

        string id = source.Id.Trim();
        if (_recentPayloads.TryGetValue(id, out var cached))
        {
            return BuildDocumentFromLrclib(source, cached.Synced, cached.Plain, cached.Instrumental);
        }

        string url = "https://lrclib.net/api/get/" + Uri.EscapeDataString(id);
        JsonNode? json = await _http.SendForJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, url),
            timeoutMs,
            cancel,
            requireSuccessStatus: true).ConfigureAwait(false);

        if (json is null)
        {
            return null;
        }

        string? synced = JsonNodeHelpers.Str(JsonNodeHelpers.Field(json, "syncedLyrics"));
        string? plain = JsonNodeHelpers.Str(JsonNodeHelpers.Field(json, "plainLyrics"));
        bool instrumental = JsonNodeHelpers.Field(json, "instrumental") is JsonValue iv &&
                            iv.TryGetValue(out bool inst) && inst;

        return BuildDocumentFromLrclib(source, synced, plain, instrumental);
    }

    private static LyricDocument? BuildDocumentFromLrclib(
        SourceRef source,
        string? synced,
        string? plain,
        bool instrumental)
    {
        if (instrumental && string.IsNullOrWhiteSpace(synced))
        {
            return new LyricDocument(
                source,
                SyncLevel.Instrumental,
                null,
                new[] { new LyricLine("Instrumental", 0, null, Array.Empty<LyricSyllable>()) });
        }

        if (!string.IsNullOrWhiteSpace(synced) && LrcParser.Parse(synced, source) is { } syncedDoc)
        {
            return syncedDoc;
        }

        if (!string.IsNullOrWhiteSpace(plain) && LrcParser.Parse(plain, source) is { } plainDoc)
        {
            return plainDoc;
        }

        return null;
    }
}
