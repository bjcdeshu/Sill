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

/// <summary>
/// Thread-safe per-lookup cross-provider catalog learning context.
/// Captures authoritative studio <c>DurationMs</c> and bilingual title/artist aliases from exact
/// NetEase &amp; QQ Music catalog releases so duration-less SMTC tracks (<c>cloudmusic.exe</c>)
/// crush short ringtones, fake covers, and live cuts across all providers.
/// </summary>
internal sealed class CatalogSearchContext
{
    private readonly object _gate = new();
    private readonly List<string> _learnedTitleAliases = new();
    private readonly List<string> _learnedArtistAliases = new();
    private readonly TaskCompletionSource _netEasePrimaryDoneTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _catalogSeededTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long? _inferredDurationMs;
    private int _durationConfidenceTier;

    public CatalogSearchContext(TrackMetadata originalTrack)
    {
        OriginalTrack = originalTrack ?? throw new ArgumentNullException(nameof(originalTrack));
        if (originalTrack.Artists.Count > 0)
        {
            foreach (string syn in TrackMatcher.ExpandBilingualTitleSynonyms(originalTrack.Title))
            {
                AddTitleAliasInternal(syn);
            }
        }
    }

    public TrackMetadata OriginalTrack { get; }

    public long? InferredCatalogDurationMs
    {
        get
        {
            lock (_gate)
            {
                return _inferredDurationMs;
            }
        }
    }

    public long? AuthoritativeDurationMs => OriginalTrack.DurationMs is > 0
        ? OriginalTrack.DurationMs
        : InferredCatalogDurationMs;

    public bool HasAnyEnrichment =>
        AuthoritativeDurationMs is > 0 ||
        GetTitleAliasesSnapshot().Count > 0 ||
        GetArtistAliasesSnapshot().Count > 0;

    public Task NetEasePrimaryDoneTask => _netEasePrimaryDoneTcs.Task;

    public Task CatalogSeededTask => _catalogSeededTcs.Task;

    public void SignalNetEasePrimaryCompleted()
    {
        _netEasePrimaryDoneTcs.TrySetResult();
    }

    public void SignalCatalogProviderCompleted()
    {
        _netEasePrimaryDoneTcs.TrySetResult();
        _catalogSeededTcs.TrySetResult();
    }

    public TrackMetadata GetEffectiveTrack()
    {
        if (OriginalTrack.DurationMs is > 0)
        {
            return OriginalTrack;
        }

        long? inferred = InferredCatalogDurationMs;
        return inferred is > 0
            ? OriginalTrack with { DurationMs = inferred }
            : OriginalTrack;
    }

    public IReadOnlyList<string> GetTitleAliasesSnapshot()
    {
        lock (_gate)
        {
            return _learnedTitleAliases.Count == 0
                ? Array.Empty<string>()
                : _learnedTitleAliases.ToArray();
        }
    }

    public IReadOnlyList<string> GetArtistAliasesSnapshot()
    {
        lock (_gate)
        {
            return _learnedArtistAliases.Count == 0
                ? Array.Empty<string>()
                : _learnedArtistAliases.ToArray();
        }
    }

    public void ObserveAuthoritativeCatalogRelease(
        long durationMs,
        int confidenceTier,
        IEnumerable<string>? candidateTitleAliases,
        IEnumerable<string>? candidateArtistAliases)
    {
        bool allowShort = TrackMatcher.RequestsShortTrack(OriginalTrack.Title);
        bool validDuration = durationMs >= TrackMatcher.AuthoritativeStudioMinDurationMs ||
                             (allowShort && durationMs > 5_000);

        lock (_gate)
        {
            if (validDuration && confidenceTier > _durationConfidenceTier)
            {
                _inferredDurationMs = durationMs;
                _durationConfidenceTier = confidenceTier;
            }

            if (candidateTitleAliases is not null)
            {
                foreach (string alias in candidateTitleAliases)
                {
                    AddTitleAliasInternal(alias);
                    if (OriginalTrack.Artists.Count > 0)
                    {
                        foreach (string syn in TrackMatcher.ExpandBilingualTitleSynonyms(alias))
                        {
                            AddTitleAliasInternal(syn);
                        }
                    }
                }
            }

            if (candidateArtistAliases is not null)
            {
                foreach (string alias in candidateArtistAliases)
                {
                    AddArtistAliasInternal(alias);
                }
            }
        }

        if (validDuration)
        {
            _netEasePrimaryDoneTcs.TrySetResult();
            _catalogSeededTcs.TrySetResult();
        }
    }

    public void LearnAliasesOnly(
        IEnumerable<string>? candidateTitleAliases,
        IEnumerable<string>? candidateArtistAliases)
    {
        lock (_gate)
        {
            if (candidateTitleAliases is not null)
            {
                foreach (string alias in candidateTitleAliases)
                {
                    AddTitleAliasInternal(alias);
                    if (OriginalTrack.Artists.Count > 0)
                    {
                        foreach (string syn in TrackMatcher.ExpandBilingualTitleSynonyms(alias))
                        {
                            AddTitleAliasInternal(syn);
                        }
                    }
                }
            }

            if (candidateArtistAliases is not null)
            {
                foreach (string alias in candidateArtistAliases)
                {
                    AddArtistAliasInternal(alias);
                }
            }
        }
    }

    private void AddTitleAliasInternal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        string trimmed = raw.Trim();
        string norm = TrackMatcher.NormalizeCoreToken(trimmed);
        if (norm.Length == 0 ||
            norm == TrackMatcher.NormalizeCoreToken(OriginalTrack.Title) ||
            norm == TrackMatcher.NormalizeCoreToken(TrackMatcher.BareTitle(OriginalTrack.Title)))
        {
            return;
        }

        if (!_learnedTitleAliases.Any(existing => TrackMatcher.NormalizeCoreToken(existing) == norm))
        {
            _learnedTitleAliases.Add(trimmed);
        }
    }

    private void AddArtistAliasInternal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        string trimmed = raw.Trim();
        string norm = TrackMatcher.NormalizeCoreToken(trimmed);
        if (norm.Length == 0)
        {
            return;
        }

        foreach (string orig in OriginalTrack.Artists)
        {
            if (TrackMatcher.NormalizeCoreToken(orig) == norm)
            {
                return;
            }
        }

        if (!_learnedArtistAliases.Any(existing => TrackMatcher.NormalizeCoreToken(existing) == norm))
        {
            _learnedArtistAliases.Add(trimmed);
        }
    }
}

internal sealed record ProviderCandidateDetail(
    LyricCandidate Candidate,
    IReadOnlyList<string> AllTitles,
    IReadOnlyList<string> AllArtists,
    bool HasOfficialAlbum,
    bool HasVerifiedAlbumId,
    double ProviderScoreOffset,
    TrackMatcher.EditionFlags ExtraEditions,
    TrackMatcher.MatchEvaluation Evaluation)
{
    public ProviderCandidateDetail Reevaluate(CatalogSearchContext context)
    {
        TrackMetadata effectiveTrack = context.GetEffectiveTrack();
        IReadOnlyList<string> titleAliases = context.GetTitleAliasesSnapshot();
        IReadOnlyList<string> artistAliases = context.GetArtistAliasesSnapshot();

        TrackMatcher.MatchEvaluation eval = TrackMatcher.EvaluateCore(
            effectiveTrack,
            AllTitles,
            AllArtists,
            Candidate.Album,
            Candidate.DurationMs,
            titleAliases,
            artistAliases,
            ExtraEditions);

        double adjustedScore = Math.Clamp(Math.Round(eval.Score + ProviderScoreOffset, 4), 0.0, 1.0);
        if (adjustedScore != eval.Score)
        {
            eval = eval with { Score = adjustedScore };
        }

        return this with
        {
            Candidate = Candidate with
            {
                MatchScore = eval.Score,
                EditionTag = eval.EditionTag
            },
            Evaluation = eval
        };
    }
}

internal interface ILyricProviderClient
{
    LyricProvider Provider { get; }

    Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel);

    Task<IReadOnlyList<ProviderCandidateDetail>> SearchDetailedAsync(
        TrackMetadata track,
        string query,
        CatalogSearchContext? context,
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

    public static string StripHighlightTags(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        return input
            .Replace("<em>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("</em>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    public static bool LooksLikePromotionalSubtitle(string text)
    {
        return text.Contains("主题曲", StringComparison.Ordinal) ||
               text.Contains("插曲", StringComparison.Ordinal) ||
               text.Contains("片尾曲", StringComparison.Ordinal) ||
               text.Contains("片头曲", StringComparison.Ordinal) ||
               text.Contains("推广曲", StringComparison.Ordinal) ||
               text.Contains("宣传曲", StringComparison.Ordinal) ||
               text.Contains("原声", StringComparison.Ordinal);
    }

    public static bool IsMissingLyricStubDocument(LyricDocument? doc)
    {
        if (doc is null || doc.Lines.Count == 0)
        {
            return true;
        }

        if (doc.Lines.Count <= 3)
        {
            bool sawStub = false;
            bool sawRealLyric = false;
            foreach (LyricLine line in doc.Lines)
            {
                string t = line.Text.Trim();
                if (t.Length == 0) continue;
                if (t.Contains("暂无歌词", StringComparison.Ordinal) ||
                    t.Contains("暫無歌詞", StringComparison.Ordinal) ||
                    t.Contains("该歌曲暂无歌词", StringComparison.Ordinal) ||
                    t.Contains("歌词加载失败", StringComparison.Ordinal) ||
                    t.Contains("应版权方要求", StringComparison.Ordinal) ||
                    t.Equals("No lyrics", StringComparison.OrdinalIgnoreCase))
                {
                    sawStub = true;
                }
                else if (!TrackMatcher.IsCreditOnlyLine(t))
                {
                    sawRealLyric = true;
                }
            }

            if (sawStub && !sawRealLyric)
            {
                return true;
            }

            // Reject 1-3 line credit-only YRC/QRC/LRC stubs ("作词: ...", "作曲: ...") so multi-format providers fall back to full LRC!
            if (!sawRealLyric && doc.Sync != SyncLevel.Instrumental)
            {
                return true;
            }
        }

        return false;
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
/// Learns authoritative studio durations and <c>tns</c>/<c>alia</c> bilingual aliases for downstream providers.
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
        IReadOnlyList<ProviderCandidateDetail> details = await SearchDetailedAsync(track, query, null, timeoutMs, cancel)
            .ConfigureAwait(false);
        return details.Select(d => d.Candidate).ToArray();
    }

    public async Task<IReadOnlyList<ProviderCandidateDetail>> SearchDetailedAsync(
        TrackMetadata track,
        string query,
        CatalogSearchContext? context,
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

        TrackMetadata effectiveTrack = context?.GetEffectiveTrack() ?? track;
        IReadOnlyList<string>? titleAliases = context?.GetTitleAliasesSnapshot();
        IReadOnlyList<string>? artistAliases = context?.GetArtistAliasesSnapshot();
        TrackMatcher.EditionFlags targetEditions = TrackMatcher.DetectEditions(track.Title) | TrackMatcher.DetectEditions(track.Album);

        var rawItems = new List<ProviderCandidateDetail>();
        foreach (JsonNode? song in JsonNodeHelpers.Items(JsonNodeHelpers.Field(json, "result", "songs")))
        {
            if (JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "id")) is not { } id ||
                JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "name")) is not { Length: > 0 } name)
            {
                continue;
            }

            var titles = new List<string> { name };
            var learnableTitleAliases = new List<string>();

            foreach (JsonNode? tns in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "tns")))
            {
                if (JsonNodeHelpers.Str(tns) is { Length: > 0 } t)
                {
                    titles.Add(t);
                    learnableTitleAliases.Add(t);
                }
            }

            foreach (JsonNode? alia in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "alia")))
            {
                if (JsonNodeHelpers.Str(alia) is { Length: > 0 } a)
                {
                    titles.Add(a);
                    if (!JsonNodeHelpers.LooksLikePromotionalSubtitle(a))
                    {
                        learnableTitleAliases.Add(a);
                    }
                }
            }

            var primaryArtists = new List<string>();
            var allArtistTokens = new List<string>();
            var matchedTargetArtistAliases = new List<string>();
            foreach (JsonNode? ar in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "ar")))
            {
                var singleArTokens = new List<string>(4);
                if (JsonNodeHelpers.Str(JsonNodeHelpers.Field(ar, "name")) is { Length: > 0 } arName)
                {
                    primaryArtists.Add(arName);
                    allArtistTokens.Add(arName);
                    singleArTokens.Add(arName);
                }

                foreach (JsonNode? alias in JsonNodeHelpers.Items(JsonNodeHelpers.Field(ar, "alias")))
                {
                    if (JsonNodeHelpers.Str(alias) is { Length: > 0 } alStr)
                    {
                        allArtistTokens.Add(alStr);
                        singleArTokens.Add(alStr);
                    }
                }

                foreach (JsonNode? tns in JsonNodeHelpers.Items(JsonNodeHelpers.Field(ar, "tns")))
                {
                    if (JsonNodeHelpers.Str(tns) is { Length: > 0 } tnStr)
                    {
                        allArtistTokens.Add(tnStr);
                        singleArTokens.Add(tnStr);
                    }
                }

                // Isolate learned artist aliases strictly to the ar entry that matched target.Artists (never pollute solo artist A with duet co-artist B!).
                if (TrackMatcher.DoesSingleArtistEntryMatchTarget(singleArTokens, track.Artists))
                {
                    matchedTargetArtistAliases.AddRange(singleArTokens);
                }
            }

            string album = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "al", "name")) ?? string.Empty;
            long? rawDt = JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "dt"));
            long? durationMs = rawDt is > 0 ? rawDt : null;

            TrackMatcher.MatchEvaluation eval = TrackMatcher.EvaluateCore(
                effectiveTrack,
                titles,
                allArtistTokens,
                album,
                durationMs,
                titleAliases,
                artistAliases,
                TrackMatcher.EditionFlags.None);

            // Cross-provider catalog duration & bilingual alias learning from authoritative NetEase releases.
            // Require primary artist name match (not merely an uploader alias like "Jay" with dt=112s) before seeding catalog duration!
            bool primaryArtistMatches = track.Artists.Count == 0 ||
                TrackMatcher.Evaluate(
                    track with { DurationMs = null, Album = string.Empty },
                    new[] { track.Title },
                    primaryArtists,
                    candidateAlbum: null,
                    candidateDurationMs: null).ArtistScore >= 0.95;

            if (context is not null &&
                eval.TitleScore >= 0.96 &&
                primaryArtistMatches)
            {
                // Include the song's own primary/bare title in case user searched via Chinese translation (e.g. "火花" -> "スパークル (movie ver.)")
                learnableTitleAliases.Add(name);
                string bareName = TrackMatcher.BareTitle(name);
                if (!string.IsNullOrWhiteSpace(bareName))
                {
                    learnableTitleAliases.Add(bareName);
                }

                TrackMatcher.EditionFlags candEditions = TrackMatcher.DetectEditions(name) | TrackMatcher.DetectEditions(album);
                bool exactEditionMatch = (candEditions ^ targetEditions) == TrackMatcher.EditionFlags.None;
                bool unrequestedClean = (candEditions & ~targetEditions) == TrackMatcher.EditionFlags.None;
                bool hasOfficialAlbum = !string.IsNullOrWhiteSpace(album);
                bool albumMatchesTarget = !string.IsNullOrWhiteSpace(track.Album) &&
                                          TrackMatcher.ComputeAlbumSimilarity(track.Album, album) >= 0.85;

                if (hasOfficialAlbum && durationMs is > 0 && unrequestedClean)
                {
                    int tier = exactEditionMatch ? (albumMatchesTarget ? 5 : 3) : 1;
                    context.ObserveAuthoritativeCatalogRelease(durationMs.Value, tier, learnableTitleAliases, matchedTargetArtistAliases);
                }
                else
                {
                    context.LearnAliasesOnly(learnableTitleAliases, matchedTargetArtistAliases);
                }
            }

            bool officialAlbum = !string.IsNullOrWhiteSpace(album);
            bool verifiedFullAlbum = officialAlbum && durationMs is >= TrackMatcher.SuspiciousShortDurationThresholdMs;
            var candidate = new LyricCandidate(
                Source: new SourceRef(LyricProvider.NetEase, id.ToString(CultureInfo.InvariantCulture)),
                Title: name,
                Artist: string.Join(" / ", primaryArtists),
                Album: album,
                DurationMs: durationMs,
                Sync: SyncLevel.SyllableSynced,
                MatchScore: eval.Score,
                EditionTag: eval.EditionTag);

            rawItems.Add(new ProviderCandidateDetail(
                Candidate: candidate,
                AllTitles: titles,
                AllArtists: allArtistTokens,
                HasOfficialAlbum: officialAlbum,
                HasVerifiedAlbumId: verifiedFullAlbum,
                ProviderScoreOffset: 0.0,
                ExtraEditions: TrackMatcher.EditionFlags.None,
                Evaluation: eval));
        }

        // Re-score NetEase's own list immediately if an authoritative studio duration or alias was learned mid-loop (crushing 72s fake covers!).
        if (context is { HasAnyEnrichment: true })
        {
            for (int i = 0; i < rawItems.Count; i++)
            {
                rawItems[i] = rawItems[i].Reevaluate(context);
            }
        }

        rawItems.Sort((a, b) => b.Candidate.MatchScore.CompareTo(a.Candidate.MatchScore));
        return rawItems;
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
            YrcParser.Parse(yrc, source, tlyric, romalrc) is { Lines.Count: > 0 } yrcDoc &&
            !JsonNodeHelpers.IsMissingLyricStubDocument(yrcDoc))
        {
            return yrcDoc;
        }

        if (!string.IsNullOrWhiteSpace(lrc) &&
            LrcParser.Parse(lrc, source, tlyric, romalrc) is { Lines.Count: > 0 } lrcDoc &&
            !JsonNodeHelpers.IsMissingLyricStubDocument(lrcDoc))
        {
            return lrcDoc;
        }

        return null;
    }
}

/// <summary>
/// QQ Music provider (<c>t = 120ms</c>): encrypted <c>QRC</c> 3DES+zlib word-synced + <c>ts</c> + <c>roma</c> + LRC fallback,
/// with automatic fallback to <c>shc.y.qq.com</c> &amp; <c>c.y.qq.com</c> when <c>musicu.fcg</c> anti-burst throttles (<c>code: 2001</c>).
/// </summary>
internal sealed class QqMusicProviderClient : ILyricProviderClient
{
    private readonly FlClashHttpClient _http;
    private long _musicuThrottleUntilTick64;

    public QqMusicProviderClient(FlClashHttpClient http) => _http = http;

    public LyricProvider Provider => LyricProvider.QQMusic;

    private sealed record QqRawSong(
        string? Mid,
        long? NumericId,
        string DisplayTitle,
        IReadOnlyList<string> AllTitles,
        IReadOnlyList<string> LearnedTitleAliases,
        IReadOnlyList<string> Singers,
        string AlbumName,
        string AlbumMid,
        long? DurationMs);

    public async Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel)
    {
        IReadOnlyList<ProviderCandidateDetail> details = await SearchDetailedAsync(track, query, null, timeoutMs, cancel)
            .ConfigureAwait(false);
        return details.Select(d => d.Candidate).ToArray();
    }

    public async Task<IReadOnlyList<ProviderCandidateDetail>> SearchDetailedAsync(
        TrackMetadata track,
        string query,
        CatalogSearchContext? context,
        int timeoutMs,
        CancellationToken cancel)
    {
        int musicuHeadStartMs = Math.Clamp(timeoutMs / 2, 600, 1800);
        Task<List<QqRawSong>>? musicuTask = Environment.TickCount64 < Interlocked.Read(ref _musicuThrottleUntilTick64)
            ? null
            : TrySearchDesktopMusicuAsync(query, timeoutMs, cancel);

        List<QqRawSong> songs = new();
        if (musicuTask is not null)
        {
            Task completed = await Task.WhenAny(musicuTask, Task.Delay(musicuHeadStartMs, cancel)).ConfigureAwait(false);
            if (ReferenceEquals(completed, musicuTask))
            {
                songs = await musicuTask.ConfigureAwait(false);
            }
        }

        if (songs.Count == 0)
        {
            songs = await TrySearchLegacyEndpointAsync(
                "https://shc.y.qq.com/soso/fcgi-bin/search_for_qq_cp?",
                query,
                timeoutMs,
                cancel).ConfigureAwait(false);
        }

        if (songs.Count == 0)
        {
            songs = await TrySearchLegacyEndpointAsync(
                "https://c.y.qq.com/soso/fcgi-bin/client_search_cp?",
                query,
                timeoutMs,
                cancel).ConfigureAwait(false);
        }

        if (songs.Count == 0 && musicuTask is not null)
        {
            songs = await musicuTask.ConfigureAwait(false);
        }

        TrackMetadata effectiveTrack = context?.GetEffectiveTrack() ?? track;
        IReadOnlyList<string>? titleAliases = context?.GetTitleAliasesSnapshot();
        IReadOnlyList<string>? artistAliases = context?.GetArtistAliasesSnapshot();
        TrackMatcher.EditionFlags targetEditions = TrackMatcher.DetectEditions(track.Title) | TrackMatcher.DetectEditions(track.Album);

        var details = new List<ProviderCandidateDetail>(songs.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (QqRawSong song in songs)
        {
            string combinedId = !string.IsNullOrEmpty(song.Mid) && song.NumericId.HasValue
                ? $"{song.Mid}:{song.NumericId.Value.ToString(CultureInfo.InvariantCulture)}"
                : (song.Mid ?? song.NumericId!.Value.ToString(CultureInfo.InvariantCulture));

            if (!seenIds.Add(combinedId))
            {
                continue;
            }

            bool hasOfficialAlbum = !string.IsNullOrWhiteSpace(song.AlbumMid) || !string.IsNullOrWhiteSpace(song.AlbumName);
            bool hasVerifiedAlbumMid = !string.IsNullOrWhiteSpace(song.AlbumMid) &&
                                       song.DurationMs is >= TrackMatcher.SuspiciousShortDurationThresholdMs;

            // Penalize stray un-albumed UGC snippets (e.g. 001am6Uw2UcUoc:512874918 48s or un-albumed 172s cuts) so official album releases rank ahead.
            double providerOffset = !hasOfficialAlbum ? -0.04 : 0.0;

            TrackMatcher.MatchEvaluation eval = TrackMatcher.EvaluateCore(
                effectiveTrack,
                song.AllTitles,
                song.Singers,
                song.AlbumName,
                song.DurationMs,
                titleAliases,
                artistAliases,
                TrackMatcher.EditionFlags.None);

            if (providerOffset != 0.0)
            {
                eval = eval with { Score = Math.Clamp(Math.Round(eval.Score + providerOffset, 4), 0.0, 1.0) };
            }

            if (context is not null &&
                eval.TitleScore >= 0.96 &&
                (track.Artists.Count == 0 || eval.ArtistScore >= 0.95))
            {
                var matchedTargetSingers = track.Artists.Count > 0
                    ? song.Singers.Where(s => TrackMatcher.DoesSingleArtistEntryMatchTarget(new[] { s }, track.Artists)).ToList()
                    : new List<string>();

                TrackMatcher.EditionFlags candEditions = TrackMatcher.DetectEditions(song.DisplayTitle) | TrackMatcher.DetectEditions(song.AlbumName);
                bool exactEditionMatch = (candEditions ^ targetEditions) == TrackMatcher.EditionFlags.None;
                bool unrequestedClean = (candEditions & ~targetEditions) == TrackMatcher.EditionFlags.None;
                bool albumMatchesTarget = !string.IsNullOrWhiteSpace(track.Album) &&
                                          TrackMatcher.ComputeAlbumSimilarity(track.Album, song.AlbumName) >= 0.85;

                if (hasOfficialAlbum && song.DurationMs is > 0 && unrequestedClean)
                {
                    int tier = exactEditionMatch
                        ? (albumMatchesTarget ? (hasVerifiedAlbumMid ? 5 : 4) : (hasVerifiedAlbumMid ? 3 : 2))
                        : 1;
                    context.ObserveAuthoritativeCatalogRelease(song.DurationMs.Value, tier, song.LearnedTitleAliases, matchedTargetSingers);
                }
                else
                {
                    context.LearnAliasesOnly(song.LearnedTitleAliases, matchedTargetSingers);
                }
            }

            var candidate = new LyricCandidate(
                Source: new SourceRef(LyricProvider.QQMusic, combinedId),
                Title: song.DisplayTitle,
                Artist: string.Join(" / ", song.Singers),
                Album: song.AlbumName,
                DurationMs: song.DurationMs,
                Sync: song.NumericId.HasValue ? SyncLevel.SyllableSynced : SyncLevel.LineSynced,
                MatchScore: eval.Score,
                EditionTag: eval.EditionTag);

            details.Add(new ProviderCandidateDetail(
                Candidate: candidate,
                AllTitles: song.AllTitles,
                AllArtists: song.Singers,
                HasOfficialAlbum: hasOfficialAlbum,
                HasVerifiedAlbumId: hasVerifiedAlbumMid,
                ProviderScoreOffset: providerOffset,
                ExtraEditions: TrackMatcher.EditionFlags.None,
                Evaluation: eval));
        }

        if (context is { HasAnyEnrichment: true })
        {
            for (int i = 0; i < details.Count; i++)
            {
                details[i] = details[i].Reevaluate(context);
            }
        }

        details.Sort(CompareQqCandidateDetails);
        return details;
    }

    internal static int CompareQqCandidateDetails(ProviderCandidateDetail a, ProviderCandidateDetail b)
    {
        int c = b.Candidate.MatchScore.CompareTo(a.Candidate.MatchScore);
        if (c != 0) return c;

        c = b.HasVerifiedAlbumId.CompareTo(a.HasVerifiedAlbumId);
        if (c != 0) return c;

        return b.HasOfficialAlbum.CompareTo(a.HasOfficialAlbum);
    }

    private async Task<List<QqRawSong>> TrySearchDesktopMusicuAsync(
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

        var songs = new List<QqRawSong>();
        long? reqCode = JsonNodeHelpers.Long(JsonNodeHelpers.Field(json, "req", "code"));
        if (reqCode is not null and not 0)
        {
            // e.g. anti-burst code: 2001 -> cool down desktop musicu.fcg for 60s and immediately trigger legacy soso fallback!
            Interlocked.Exchange(ref _musicuThrottleUntilTick64, Environment.TickCount64 + 60_000);
            return songs;
        }

        foreach (JsonNode? song in JsonNodeHelpers.Items(JsonNodeHelpers.Field(json, "req", "data", "body", "song", "list")))
        {
            AppendMusicuSong(song, songs);
            foreach (JsonNode? grpSong in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "grp")))
            {
                AppendMusicuSong(grpSong, songs);
            }
        }

        return songs;
    }

    private static void AppendMusicuSong(JsonNode? song, List<QqRawSong> dst)
    {
        string? mid = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "mid"));
        long? numericId = JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "id"));
        string fullTitle = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "title")));
        string bareName = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "name")));
        string displayTitle = fullTitle.Length > 0 ? fullTitle : bareName;

        if (string.IsNullOrWhiteSpace(displayTitle) || (string.IsNullOrWhiteSpace(mid) && !numericId.HasValue))
        {
            return;
        }

        string subtitle = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "subtitle")));
        BuildQqTitleSets(displayTitle, bareName, subtitle, out List<string> allTitles, out List<string> learnedAliases);

        var singers = new List<string>();
        foreach (JsonNode? s in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "singer")))
        {
            string sName = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(s, "name")));
            if (sName.Length > 0)
            {
                singers.Add(sName);
            }
        }

        string albumName = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "album", "name")));
        string albumMid = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "album", "mid")) ?? string.Empty;
        long? intervalSec = JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "interval"));
        long? durationMs = intervalSec is > 0 ? intervalSec.Value * 1000L : null;

        dst.Add(new QqRawSong(mid, numericId, displayTitle, allTitles, learnedAliases, singers, albumName, albumMid, durationMs));
    }

    private async Task<List<QqRawSong>> TrySearchLegacyEndpointAsync(
        string baseUrl,
        string query,
        int timeoutMs,
        CancellationToken cancel)
    {
        string url = baseUrl + JsonNodeHelpers.BuildQuery(("w", query), ("format", "json"), ("n", "20"));
        string? raw = await _http.SendForStringAsync(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Referrer = new Uri("https://y.qq.com/");
                return req;
            },
            timeoutMs,
            cancel).ConfigureAwait(false);

        var songs = new List<QqRawSong>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return songs;
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("callback(", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith(')'))
        {
            trimmed = trimmed[9..^1].Trim();
        }

        JsonNode? json;
        try
        {
            json = JsonNode.Parse(trimmed);
        }
        catch (System.Text.Json.JsonException)
        {
            return songs;
        }

        foreach (JsonNode? song in JsonNodeHelpers.Items(JsonNodeHelpers.Field(json, "data", "song", "list")))
        {
            string? mid = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "songmid"));
            long? numericId = JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "songid"));
            string songName = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "songname")));
            if (string.IsNullOrWhiteSpace(songName) || (string.IsNullOrWhiteSpace(mid) && !numericId.HasValue))
            {
                continue;
            }

            string lyricSub = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "lyric")));
            BuildQqTitleSets(songName, songName, lyricSub, out List<string> allTitles, out List<string> learnedAliases);

            var singers = new List<string>();
            foreach (JsonNode? s in JsonNodeHelpers.Items(JsonNodeHelpers.Field(song, "singer")))
            {
                string sName = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(s, "name")));
                if (sName.Length > 0)
                {
                    singers.Add(sName);
                }
            }

            string albumName = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "albumname")));
            string albumMid = JsonNodeHelpers.Str(JsonNodeHelpers.Field(song, "albummid")) ?? string.Empty;
            long? intervalSec = JsonNodeHelpers.Long(JsonNodeHelpers.Field(song, "interval"));
            long? durationMs = intervalSec is > 0 ? intervalSec.Value * 1000L : null;

            songs.Add(new QqRawSong(mid, numericId, songName, allTitles, learnedAliases, singers, albumName, albumMid, durationMs));
        }

        return songs;
    }

    private static void BuildQqTitleSets(
        string displayTitle,
        string bareName,
        string subtitle,
        out List<string> allTitles,
        out List<string> learnedAliases)
    {
        allTitles = new List<string> { displayTitle };
        learnedAliases = new List<string> { displayTitle };

        if (!string.IsNullOrWhiteSpace(bareName) &&
            !string.Equals(bareName, displayTitle, StringComparison.OrdinalIgnoreCase))
        {
            allTitles.Add(bareName);
            learnedAliases.Add(bareName);
        }

        string stripped = TrackMatcher.BareTitle(displayTitle);
        if (!string.IsNullOrWhiteSpace(stripped) && !learnedAliases.Contains(stripped, StringComparer.OrdinalIgnoreCase))
        {
            learnedAliases.Add(stripped);
        }

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            // Extract "译名:火花" or "译名：火花" segments from QQ's subtitle / lyric field
            foreach (string segment in subtitle.Split(new[] { '|', '｜', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string seg = segment.Trim();
                int idx = seg.IndexOf("译名", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    string after = seg[(idx + 2)..].TrimStart(':', '：', ' ');
                    if (after.Length > 0)
                    {
                        allTitles.Add(after);
                        learnedAliases.Add(after);
                    }
                }
            }
        }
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

        LyricDocument? qrcDoc = !string.IsNullOrWhiteSpace(qrcXml)
            ? QrcParser.Parse(qrcXml, source, translationPayload: string.IsNullOrWhiteSpace(fallbackTrans) ? null : fallbackTrans)
            : null;
        if (JsonNodeHelpers.IsMissingLyricStubDocument(qrcDoc))
        {
            qrcDoc = null;
        }

        string? plainLrc = JsonNodeHelpers.Str(JsonNodeHelpers.Field(lrcJson, "lyric"));
        LyricDocument? lrcDoc = !string.IsNullOrWhiteSpace(plainLrc)
            ? LrcParser.Parse(plainLrc, source, fallbackTrans)
            : null;
        if (JsonNodeHelpers.IsMissingLyricStubDocument(lrcDoc))
        {
            lrcDoc = null;
        }

        // If QRC returned a fake "此歌曲为没有填词的纯音乐" stub while plain LRC actually has timed lyrics, prefer real LRC.
        if (qrcDoc is { Sync: SyncLevel.Instrumental } &&
            lrcDoc is { Sync: SyncLevel.LineSynced or SyncLevel.SyllableSynced, Lines.Count: > 0 })
        {
            return lrcDoc;
        }

        if (qrcDoc is { Lines.Count: > 0 })
        {
            return qrcDoc;
        }

        if (lrcDoc is { Lines.Count: > 0 })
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
/// Kugou Music provider (<c>t = 240ms</c>): 2-step Song Hash/Duration search (<c>mobilecdn.kugou.com</c> -&gt; <c>lyrics.kugou.com/search</c>)
/// + <c>krc1</c> XOR+zlib word-synced decryption with embedded Base64 translations/romaji.
/// </summary>
internal sealed class KugouProviderClient : ILyricProviderClient
{
    private readonly FlClashHttpClient _http;

    public KugouProviderClient(FlClashHttpClient http) => _http = http;

    public LyricProvider Provider => LyricProvider.Kugou;

    private sealed record KugouSongEntry(
        string Hash,
        string SongName,
        IReadOnlyList<string> Titles,
        IReadOnlyList<string> Artists,
        string AlbumName,
        long? DurationMs,
        TrackMatcher.EditionFlags SongEditions,
        TrackMatcher.MatchEvaluation Evaluation);

    public async Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel)
    {
        IReadOnlyList<ProviderCandidateDetail> details = await SearchDetailedAsync(track, query, null, timeoutMs, cancel)
            .ConfigureAwait(false);
        return details.Select(d => d.Candidate).ToArray();
    }

    public async Task<IReadOnlyList<ProviderCandidateDetail>> SearchDetailedAsync(
        TrackMetadata track,
        string query,
        CatalogSearchContext? context,
        int timeoutMs,
        CancellationToken cancel)
    {
        TrackMetadata effectiveTrack = context?.GetEffectiveTrack() ?? track;
        IReadOnlyList<string>? titleAliases = context?.GetTitleAliasesSnapshot();
        IReadOnlyList<string>? artistAliases = context?.GetArtistAliasesSnapshot();
        bool allowShortSnippets = (effectiveTrack.DurationMs is > 0 and < TrackMatcher.SuspiciousShortDurationThresholdMs) ||
                                  TrackMatcher.RequestsShortTrack(track.Title);

        // Step 1: Query Kugou Song Search API to obtain official song hashes, albums, and exact durations.
        string songSearchUrl = "http://mobilecdn.kugou.com/api/v3/search/song?" +
                               JsonNodeHelpers.BuildQuery(
                                   ("format", "json"),
                                   ("keyword", query),
                                   ("page", "1"),
                                   ("pagesize", "15"),
                                   ("showtype", "1"));

        JsonNode? songJson = await _http.SendForJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, songSearchUrl),
            timeoutMs,
            cancel).ConfigureAwait(false);

        JsonNode? infoNode = JsonNodeHelpers.Field(songJson, "data", "info");
        bool hasSongCatalogPayload = infoNode is JsonArray;

        var matchedSongs = new List<KugouSongEntry>();
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (hasSongCatalogPayload)
        {
            foreach (JsonNode? item in JsonNodeHelpers.Items(infoNode))
            {
                AppendKugouSongItem(item, effectiveTrack, titleAliases, artistAliases, allowShortSnippets, seenHashes, matchedSongs);
                foreach (JsonNode? subItem in JsonNodeHelpers.Items(JsonNodeHelpers.Field(item, "group")))
                {
                    AppendKugouSongItem(subItem, effectiveTrack, titleAliases, artistAliases, allowShortSnippets, seenHashes, matchedSongs);
                }
            }

            matchedSongs.Sort((a, b) =>
            {
                int cmp = b.Evaluation.Score.CompareTo(a.Evaluation.Score);
                if (cmp != 0) return cmp;
                bool albumA = !string.IsNullOrWhiteSpace(a.AlbumName);
                bool albumB = !string.IsNullOrWhiteSpace(b.AlbumName);
                return albumB.CompareTo(albumA);
            });
        }

        var details = new List<ProviderCandidateDetail>();
        var seenCandidateIds = new HashSet<string>(StringComparer.Ordinal);

        if (matchedSongs.Count > 0)
        {
            // Step 2: Query lyrics.kugou.com/search WITH exact song hash & durationMs for top matching song(s).
            int inspectedSongs = 0;
            foreach (KugouSongEntry song in matchedSongs)
            {
                if (song.Evaluation.Score < 0.55 || inspectedSongs >= 2)
                {
                    break;
                }

                inspectedSongs++;
                await CollectKugouLyricCandidatesAsync(
                    effectiveTrack,
                    query,
                    song.Hash,
                    song.DurationMs,
                    song.AlbumName,
                    song.SongEditions,
                    allowShortSnippets,
                    titleAliases,
                    artistAliases,
                    timeoutMs,
                    cancel,
                    seenCandidateIds,
                    details).ConfigureAwait(false);

                // Fast path: if #1 song already yielded high-confidence KRC candidates, skip extra round-trip.
                if (details.Count > 0 && details.Max(d => d.Candidate.MatchScore) >= TrackMatcher.HighConfidenceScore)
                {
                    break;
                }
            }
        }

        if (details.Count == 0)
        {
            // Resilient fallback when Step-1 song search missed the track, Step-2 hash lookup returned 0 candidates, or Step-1 was mocked out.
            await CollectKugouLyricCandidatesAsync(
                effectiveTrack,
                query,
                hash: null,
                durationMs: effectiveTrack.DurationMs,
                albumName: string.Empty,
                songEditions: TrackMatcher.EditionFlags.None,
                allowShortSnippets: allowShortSnippets,
                titleAliases: titleAliases,
                artistAliases: artistAliases,
                timeoutMs: timeoutMs,
                cancel: cancel,
                seenCandidateIds: seenCandidateIds,
                dst: details).ConfigureAwait(false);
        }

        details.Sort((a, b) => b.Candidate.MatchScore.CompareTo(a.Candidate.MatchScore));
        return details;
    }

    private static void AppendKugouSongItem(
        JsonNode? item,
        TrackMetadata effectiveTrack,
        IReadOnlyList<string>? titleAliases,
        IReadOnlyList<string>? artistAliases,
        bool allowShortSnippets,
        HashSet<string> seenHashes,
        List<KugouSongEntry> dst)
    {
        string? hash = JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "hash"));
        string songName = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "songname")));
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(songName) || !seenHashes.Add(hash))
        {
            return;
        }

        string albumName = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "album_name")));
        TrackMatcher.EditionFlags songEditions = TrackMatcher.DetectEditions(songName) | TrackMatcher.DetectEditions(albumName);

        long? durSec = JsonNodeHelpers.Long(JsonNodeHelpers.Field(item, "duration"));
        long? durationMs = durSec is > 0 ? durSec.Value * 1000L : null;

        // Only hard-reject < 85s in Step 1 when authoritative/target duration is >= 85s, it's a ShortCut (铃声/片段), or it lacks an official album!
        if (!allowShortSnippets &&
            durationMs is > 0 and < TrackMatcher.SuspiciousShortDurationThresholdMs &&
            (effectiveTrack.DurationMs is >= TrackMatcher.SuspiciousShortDurationThresholdMs ||
             songEditions.HasFlag(TrackMatcher.EditionFlags.ShortCut) ||
             string.IsNullOrWhiteSpace(albumName)))
        {
            return;
        }

        var titles = new List<string> { songName };
        string songOrig = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "songname_original")));
        if (songOrig.Length > 0 && !string.Equals(songOrig, songName, StringComparison.OrdinalIgnoreCase))
        {
            titles.Add(songOrig);
        }

        string singerRaw = JsonNodeHelpers.StripHighlightTags(JsonNodeHelpers.Str(JsonNodeHelpers.Field(item, "singername")));
        string[] artists = string.IsNullOrWhiteSpace(singerRaw) ? Array.Empty<string>() : new[] { singerRaw };

        TrackMatcher.MatchEvaluation eval = TrackMatcher.EvaluateCore(
            effectiveTrack,
            titles,
            artists,
            albumName,
            durationMs,
            titleAliases,
            artistAliases,
            songEditions);

        dst.Add(new KugouSongEntry(hash, songName, titles, artists, albumName, durationMs, songEditions, eval));
    }

    private async Task CollectKugouLyricCandidatesAsync(
        TrackMetadata effectiveTrack,
        string keyword,
        string? hash,
        long? durationMs,
        string albumName,
        TrackMatcher.EditionFlags songEditions,
        bool allowShortSnippets,
        IReadOnlyList<string>? titleAliases,
        IReadOnlyList<string>? artistAliases,
        int timeoutMs,
        CancellationToken cancel,
        HashSet<string> seenCandidateIds,
        List<ProviderCandidateDetail> dst)
    {
        var queryPairs = new List<(string Key, string? Value)>
        {
            ("ver", "1"),
            ("man", "yes"),
            ("client", "pc"),
            ("keyword", keyword)
        };

        if (durationMs is > 0)
        {
            queryPairs.Add(("duration", durationMs.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrWhiteSpace(hash))
        {
            queryPairs.Add(("hash", hash));
        }

        string searchUrl = "https://lyrics.kugou.com/search?" + JsonNodeHelpers.BuildQuery(queryPairs.ToArray());
        JsonNode? json = await _http.SendForJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, searchUrl),
            timeoutMs,
            cancel).ConfigureAwait(false);

        bool officialAlbum = !string.IsNullOrWhiteSpace(albumName);
        bool verifiedFullAlbum = officialAlbum && durationMs is >= TrackMatcher.SuspiciousShortDurationThresholdMs;

        foreach (JsonNode? cand in JsonNodeHelpers.Items(JsonNodeHelpers.Field(json, "candidates")).Take(6))
        {
            string? id = JsonNodeHelpers.Str(JsonNodeHelpers.Field(cand, "id"));
            string? accessKey = JsonNodeHelpers.Str(JsonNodeHelpers.Field(cand, "accesskey"));
            string? candSongName = JsonNodeHelpers.Str(JsonNodeHelpers.Field(cand, "song"));
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(candSongName))
            {
                continue;
            }

            string compositeId = $"{id}:{accessKey}";
            if (!seenCandidateIds.Add(compositeId))
            {
                continue;
            }

            string singer = JsonNodeHelpers.Str(JsonNodeHelpers.Field(cand, "singer")) ?? string.Empty;
            long? candDurMs = JsonNodeHelpers.Long(JsonNodeHelpers.Field(cand, "duration"));
            // Only inherit durationMs when querying a specific Kugou Step-1 song hash; never stamp requested target duration onto hashless candidates!
            long? resolvedDurMs = candDurMs is > 0
                ? candDurMs
                : (!string.IsNullOrWhiteSpace(hash) ? durationMs : null);

            TrackMatcher.EditionFlags candEditions = TrackMatcher.DetectEditions(candSongName) | songEditions;
            if (!allowShortSnippets &&
                resolvedDurMs is > 0 and < TrackMatcher.SuspiciousShortDurationThresholdMs &&
                (effectiveTrack.DurationMs is >= TrackMatcher.SuspiciousShortDurationThresholdMs ||
                 candEditions.HasFlag(TrackMatcher.EditionFlags.ShortCut) ||
                 !officialAlbum))
            {
                continue;
            }

            string[] titles = { candSongName };
            string[] artists = string.IsNullOrWhiteSpace(singer) ? Array.Empty<string>() : new[] { singer };

            TrackMatcher.MatchEvaluation eval = TrackMatcher.EvaluateCore(
                effectiveTrack,
                titles,
                artists,
                albumName,
                resolvedDurMs,
                titleAliases,
                artistAliases,
                songEditions);

            var lyricCandidate = new LyricCandidate(
                Source: new SourceRef(LyricProvider.Kugou, compositeId),
                Title: candSongName,
                Artist: singer,
                Album: albumName,
                DurationMs: resolvedDurMs,
                Sync: SyncLevel.SyllableSynced,
                MatchScore: eval.Score,
                EditionTag: eval.EditionTag);

            dst.Add(new ProviderCandidateDetail(
                Candidate: lyricCandidate,
                AllTitles: titles,
                AllArtists: artists,
                HasOfficialAlbum: officialAlbum,
                HasVerifiedAlbumId: verifiedFullAlbum,
                ProviderScoreOffset: 0.0,
                ExtraEditions: songEditions,
                Evaluation: eval));
        }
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

        LyricDocument? doc = KrcParser.Parse(b64Content, source);
        return JsonNodeHelpers.IsMissingLyricStubDocument(doc) ? null : doc;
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
        IReadOnlyList<ProviderCandidateDetail> details = await SearchDetailedAsync(track, query, null, timeoutMs, cancel)
            .ConfigureAwait(false);
        return details.Select(d => d.Candidate).ToArray();
    }

    public async Task<IReadOnlyList<ProviderCandidateDetail>> SearchDetailedAsync(
        TrackMetadata track,
        string query,
        CatalogSearchContext? context,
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

        TrackMetadata effectiveTrack = context?.GetEffectiveTrack() ?? track;
        IReadOnlyList<string>? titleAliases = context?.GetTitleAliasesSnapshot();
        IReadOnlyList<string>? artistAliases = context?.GetArtistAliasesSnapshot();

        var details = new List<ProviderCandidateDetail>();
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

            string[] titles = { title };
            string[] artists = string.IsNullOrWhiteSpace(artist) ? Array.Empty<string>() : new[] { artist };

            TrackMatcher.MatchEvaluation eval = TrackMatcher.EvaluateCore(
                effectiveTrack,
                titles,
                artists,
                album,
                durationMs,
                titleAliases,
                artistAliases,
                TrackMatcher.EditionFlags.None);

            bool officialAlbum = !string.IsNullOrWhiteSpace(album);
            var candidate = new LyricCandidate(
                Source: new SourceRef(LyricProvider.LRCLIB, idKey),
                Title: title,
                Artist: artist,
                Album: album,
                DurationMs: durationMs,
                Sync: sync,
                MatchScore: eval.Score,
                EditionTag: eval.EditionTag);

            details.Add(new ProviderCandidateDetail(
                Candidate: candidate,
                AllTitles: titles,
                AllArtists: artists,
                HasOfficialAlbum: officialAlbum,
                HasVerifiedAlbumId: false,
                ProviderScoreOffset: 0.0,
                ExtraEditions: TrackMatcher.EditionFlags.None,
                Evaluation: eval));
        }

        details.Sort((a, b) => b.Candidate.MatchScore.CompareTo(a.Candidate.MatchScore));
        return details;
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

        if (!string.IsNullOrWhiteSpace(synced) && LrcParser.Parse(synced, source) is { } syncedDoc &&
            !JsonNodeHelpers.IsMissingLyricStubDocument(syncedDoc))
        {
            return syncedDoc;
        }

        if (!string.IsNullOrWhiteSpace(plain) && LrcParser.Parse(plain, source) is { } plainDoc &&
            !JsonNodeHelpers.IsMissingLyricStubDocument(plainDoc))
        {
            return plainDoc;
        }

        return null;
    }
}
