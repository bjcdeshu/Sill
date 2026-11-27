#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Sill.Contracts;
using Sill.Core.Lyrics.Matching;
using Sill.Core.Lyrics.Normalization;
using Sill.Core.Lyrics.Parsers;
using Sill.Core.Lyrics.Providers;
using Sill.Core.Lyrics.Storage;

namespace Sill.Core.Lyrics;

/// <summary>
/// Production <see cref="ILyricsEngine"/> implementing:
/// <list type="number">
/// <item>Manual source override binding</item>
/// <item>Local sidecar &amp; search-folder inspection (<c>.yrc</c>, <c>.qrc</c>, <c>.krc</c>, <c>.ttml</c>, <c>.lrc</c>)</item>
/// <item><c>&lt; 5ms</c> SQLite WAL cache (<c>cache.db</c>, schema v3)</item>
/// <item>Staggered parallel online race (<c>NetEase</c> t=0ms, <c>QQMusic</c> t=120ms, <c>Kugou</c> t=240ms, <c>LRCLIB</c> t=300ms) with cross-provider catalog duration/alias learning, <c>FlClash</c> <c>4.0s</c> timeout &amp; <c>1x</c> TLS EOF retry</item>
/// </list>
/// </summary>
public sealed class LyricsEngine : ILyricsEngine
{
    public const long CatalogDurationConflictToleranceMs = 12_000;

    private static readonly string[] WordFirstExtensions = { ".yrc", ".qrc", ".krc", ".ttml", ".lrc" };
    private static readonly string[] LineFirstExtensions = { ".lrc", ".ttml", ".yrc", ".qrc", ".krc" };

    private readonly SqliteLyricsCache _cache;
    private readonly FlClashHttpClient? _ownedHttpClient;
    private readonly IReadOnlyDictionary<LyricProvider, ILyricProviderClient> _providers;
    private bool _disposed;

    public LyricsEngine(string dataRoot, HttpMessageHandler? customHttpHandler = null)
    {
        string resolvedRoot = ResolveLocalDataRoot(dataRoot);
        _cache = new SqliteLyricsCache(Path.Combine(resolvedRoot, "cache.db"));
        _ownedHttpClient = new FlClashHttpClient(customHttpHandler, disposeHandler: customHttpHandler is null);
        _providers = new Dictionary<LyricProvider, ILyricProviderClient>
        {
            [LyricProvider.NetEase] = new NetEaseProviderClient(_ownedHttpClient),
            [LyricProvider.QQMusic] = new QqMusicProviderClient(_ownedHttpClient),
            [LyricProvider.Kugou] = new KugouProviderClient(_ownedHttpClient),
            [LyricProvider.LRCLIB] = new LrclibProviderClient(_ownedHttpClient)
        };
    }

    internal LyricsEngine(
        SqliteLyricsCache cache,
        IReadOnlyDictionary<LyricProvider, ILyricProviderClient> providers)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
    }

    public async Task<LyricsResolveResult> ResolveAsync(
        TrackMetadata track,
        TrackPreference preference,
        LyricSettings settings,
        bool forceBypassCache,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(preference);
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string[] lookupKeys = BuildTrackLookupKeys(track);

        // 1. Explicit Manual Binding (or ExactSource override)
        SourceRef? boundSource = preference.ManualBinding ?? track.ExactSource;
        if (boundSource is not null && !string.IsNullOrWhiteSpace(boundSource.Id))
        {
            if (!forceBypassCache)
            {
                LyricDocument? cachedBound = await _cache.TryGetBySourceAsync(boundSource, cancel).ConfigureAwait(false);
                if (cachedBound is not null)
                {
                    return new LyricsResolveResult(
                        track.Key,
                        ApplyDisplayPreferences(cachedBound, settings.PreferSimplifiedChinese),
                        "CacheHit:ManualBinding");
                }
            }

            LyricDocument? fetchedBound = await FetchRawBySourceAsync(boundSource, settings.ProviderTimeoutMs, cancel)
                .ConfigureAwait(false);
            if (fetchedBound is not null)
            {
                await TryCacheSafeAsync(lookupKeys, fetchedBound, 1.0, cancel).ConfigureAwait(false);
                return new LyricsResolveResult(
                    track.Key,
                    ApplyDisplayPreferences(fetchedBound, settings.PreferSimplifiedChinese),
                    $"ManualBinding:{boundSource.Provider}");
            }
        }

        // 2. Local Sidecar (.yrc / .qrc / .krc / .ttml / .lrc) & LocalSearchFolders
        LyricDocument? localDoc = TryResolveLocalSidecarOrFolder(track, settings);
        if (localDoc is not null)
        {
            return new LyricsResolveResult(
                track.Key,
                ApplyDisplayPreferences(localDoc, settings.PreferSimplifiedChinese),
                "LocalSidecar");
        }

        // 3. < 5ms Local SQLite Cache Lookup
        if (!forceBypassCache)
        {
            LyricDocument? cached = await _cache.TryGetByTrackKeysAsync(lookupKeys, cancel).ConfigureAwait(false);
            if (cached is not null)
            {
                return new LyricsResolveResult(
                    track.Key,
                    ApplyDisplayPreferences(cached, settings.PreferSimplifiedChinese),
                    $"CacheHit:{cached.Source.Provider}");
            }
        }

        // 4. Staggered Parallel Online Provider Race
        if (string.IsNullOrWhiteSpace(track.Title))
        {
            return new LyricsResolveResult(track.Key, null, "EmptyTrackTitle");
        }

        (LyricDocument? winner, double winnerScore, string diag) = await RaceOnlineProvidersAsync(track, settings, cancel)
            .ConfigureAwait(false);

        if (winner is not null)
        {
            await TryCacheSafeAsync(lookupKeys, winner, winnerScore, cancel).ConfigureAwait(false);
            return new LyricsResolveResult(
                track.Key,
                ApplyDisplayPreferences(winner, settings.PreferSimplifiedChinese),
                diag);
        }

        return new LyricsResolveResult(track.Key, null, diag);
    }

    public async Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string customQuery,
        LyricSettings settings,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string query = !string.IsNullOrWhiteSpace(customQuery)
            ? customQuery.Trim()
            : BuildDefaultSearchQuery(track);

        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<LyricCandidate>();
        }

        int timeoutMs = ClampTimeout(settings.ProviderTimeoutMs);
        var activeProviders = GetOrderedEnabledProviders(settings);
        if (activeProviders.Count == 0)
        {
            return Array.Empty<LyricCandidate>();
        }

        var context = new CatalogSearchContext(track);

        Task<IReadOnlyList<ProviderCandidateDetail>>[] searchTasks = activeProviders
            .Select(p => SafeSearchProviderDetailedAsync(p, track, query, context, timeoutMs, cancel))
            .ToArray();

        IReadOnlyList<ProviderCandidateDetail>[] results = await Task.WhenAll(searchTasks).ConfigureAwait(false);

        bool instrumentalRequested = TrackMatcher.IsInstrumentalRequested(track);
        long? authoritativeDurationMs = context.AuthoritativeDurationMs;

        var combined = new List<LyricCandidate>();
        foreach (IReadOnlyList<ProviderCandidateDetail> batch in results)
        {
            foreach (ProviderCandidateDetail rawDetail in batch)
            {
                ProviderCandidateDetail reevaluated = authoritativeDurationMs is > 0 || context.GetTitleAliasesSnapshot().Count > 0
                    ? rawDetail.Reevaluate(context)
                    : rawDetail;

                LyricCandidate c = reevaluated.Candidate;
                combined.Add(settings.PreferSimplifiedChinese
                    ? c with
                    {
                        Title = ChineseTextConverter.ToSimplifiedChinese(c.Title),
                        Artist = ChineseTextConverter.ToSimplifiedChinese(c.Artist),
                        Album = ChineseTextConverter.ToSimplifiedChinese(c.Album)
                    }
                    : c);
            }
        }

        combined.Sort((a, b) => CompareCandidates(
            a.Sync,
            a.MatchScore,
            a.Source.Provider,
            a.DurationMs,
            b.Sync,
            b.MatchScore,
            b.Source.Provider,
            b.DurationMs,
            authoritativeDurationMs,
            settings,
            instrumentalRequested));
        return combined;
    }

    public async Task<LyricDocument?> FetchBySourceAsync(
        SourceRef source,
        bool preferSimplifiedChinese,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(_disposed, this);

        LyricDocument? raw = await FetchRawBySourceAsync(source, FlClashHttpClient.StrictMaxRequestTimeoutMs, cancel)
            .ConfigureAwait(false);

        return raw is null ? null : ApplyDisplayPreferences(raw, preferSimplifiedChinese);
    }

    internal static int GetCanonicalStaggerDelayMs(LyricProvider provider) => provider switch
    {
        LyricProvider.NetEase => 0,
        LyricProvider.QQMusic => 120,
        LyricProvider.Kugou => 240,
        LyricProvider.LRCLIB => 300,
        _ => 0
    };

    private async Task<(LyricDocument? Winner, double Score, string Diagnostic)> RaceOnlineProvidersAsync(
        TrackMetadata track,
        LyricSettings settings,
        CancellationToken cancel)
    {
        var enabled = GetOrderedEnabledProviders(settings);
        if (enabled.Count == 0)
        {
            return (null, 0.0, "NoProvidersEnabled");
        }

        int timeoutMs = ClampTimeout(settings.ProviderTimeoutMs);
        int minDelay = enabled.Min(p => GetCanonicalStaggerDelayMs(p.Provider));
        bool hasNetEaseProvider = enabled.Any(p => p.Provider == LyricProvider.NetEase);
        bool hasCatalogSeedProvider = enabled.Any(p => p.Provider is LyricProvider.NetEase or LyricProvider.QQMusic);
        bool instrumentalRequested = TrackMatcher.IsInstrumentalRequested(track);
        bool shortRequested = TrackMatcher.RequestsShortTrack(track.Title);

        var context = new CatalogSearchContext(track);
        if (!hasNetEaseProvider || track.DurationMs is > 0)
        {
            context.SignalNetEasePrimaryCompleted();
        }

        if (!hasCatalogSeedProvider || track.DurationMs is > 0)
        {
            context.SignalCatalogProviderCompleted();
        }

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        raceCts.CancelAfter(timeoutMs + 350);

        var runningTasks = new List<Task<ProviderRaceEntry>>(enabled.Count);
        foreach (ILyricProviderClient client in enabled)
        {
            int staggerMs = Math.Max(0, GetCanonicalStaggerDelayMs(client.Provider) - minDelay);
            runningTasks.Add(RunSingleProviderCandidateAsync(
                client,
                track,
                context,
                hasNetEaseProvider,
                hasCatalogSeedProvider,
                staggerMs,
                timeoutMs,
                raceCts.Token));
        }

        var collected = new List<ProviderRaceEntry>(enabled.Count);

        while (runningTasks.Count > 0)
        {
            Task<ProviderRaceEntry> finished = await Task.WhenAny(runningTasks).ConfigureAwait(false);
            runningTasks.Remove(finished);

            ProviderRaceEntry entry;
            try
            {
                entry = await finished.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                continue;
            }

            if (entry.Document is not null && entry.Detail is not null)
            {
                collected.Add(entry);

                // Early-exit optimization: only fast-return when a provider delivered a verified full-length
                // official studio match (or matches known DurationMs) satisfying sync preference!
                bool satisfiesSyncPreference = !settings.PreferWordSynced
                    ? (instrumentalRequested || entry.Document.Sync != SyncLevel.Instrumental)
                    : (entry.Document.Sync == SyncLevel.SyllableSynced ||
                       (instrumentalRequested && entry.Document.Sync == SyncLevel.Instrumental));

                long? authDur = context.AuthoritativeDurationMs;
                long? candDur = entry.Detail.Candidate.DurationMs ?? entry.Document.InferredDurationMs;
                bool durationVerified = track.DurationMs is > 0
                    ? (candDur is > 0 && Math.Abs(candDur.Value - track.DurationMs.Value) <= CatalogDurationConflictToleranceMs)
                    : (shortRequested ||
                       (entry.Detail.HasOfficialAlbum &&
                        candDur is >= TrackMatcher.AuthoritativeStudioMinDurationMs &&
                        (!authDur.HasValue || Math.Abs(candDur.Value - authDur.Value) <= CatalogDurationConflictToleranceMs)));

                if (satisfiesSyncPreference && durationVerified && entry.MatchScore >= TrackMatcher.HighConfidenceScore)
                {
                    await raceCts.CancelAsync().ConfigureAwait(false);
                    if (runningTasks.Count > 0)
                    {
                        try
                        {
                            await Task.WhenAll(runningTasks).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Cancelled loser tasks unwind cleanly before raceCts disposes.
                        }
                    }

                    return (entry.Document, entry.MatchScore, $"OnlineRace:{entry.Provider}:Immediate({entry.MatchScore:0.00})");
                }
            }
        }

        cancel.ThrowIfCancellationRequested();

        if (collected.Count == 0)
        {
            return (null, 0.0, "NoMatchingLyricsFound");
        }

        // Re-evaluate all collected entries once cross-provider catalog duration & aliases are known!
        long? finalAuthoritativeDurationMs = context.AuthoritativeDurationMs;
        var validEntries = new List<ProviderRaceEntry>(collected.Count);

        foreach (ProviderRaceEntry rawEntry in collected)
        {
            ProviderCandidateDetail updatedDetail = finalAuthoritativeDurationMs is > 0 || context.GetTitleAliasesSnapshot().Count > 0
                ? rawEntry.Detail!.Reevaluate(context)
                : rawEntry.Detail!;

            if (!IsAcceptableAutoCandidate(track, updatedDetail, finalAuthoritativeDurationMs))
            {
                continue;
            }

            validEntries.Add(rawEntry with
            {
                Detail = updatedDetail,
                MatchScore = updatedDetail.Candidate.MatchScore
            });
        }

        if (validEntries.Count == 0)
        {
            return (null, 0.0, "NoMatchingLyricsFound");
        }

        // If any valid entry agrees with the authoritative catalog duration (within 12s), strictly purge conflicting (> 12s) clips!
        if (finalAuthoritativeDurationMs is > 0)
        {
            bool anyDurationAligned = validEntries.Any(e =>
            {
                long? d = e.Detail!.Candidate.DurationMs ?? e.Document!.InferredDurationMs;
                return !d.HasValue || Math.Abs(d.Value - finalAuthoritativeDurationMs.Value) <= CatalogDurationConflictToleranceMs;
            });

            if (anyDurationAligned)
            {
                validEntries.RemoveAll(e =>
                {
                    long? d = e.Detail!.Candidate.DurationMs ?? e.Document!.InferredDurationMs;
                    return d is > 0 && Math.Abs(d.Value - finalAuthoritativeDurationMs.Value) > CatalogDurationConflictToleranceMs;
                });
            }
        }

        validEntries.Sort((a, b) => CompareCandidates(
            a.Document!.Sync,
            a.MatchScore,
            a.Provider,
            a.Detail!.Candidate.DurationMs ?? a.Document.InferredDurationMs,
            b.Document!.Sync,
            b.MatchScore,
            b.Provider,
            b.Detail!.Candidate.DurationMs ?? b.Document.InferredDurationMs,
            finalAuthoritativeDurationMs,
            settings,
            instrumentalRequested));

        ProviderRaceEntry best = validEntries[0];
        return (best.Document, best.MatchScore, $"OnlineRace:{best.Provider}({best.MatchScore:0.00})");
    }

    private static async Task<ProviderRaceEntry> RunSingleProviderCandidateAsync(
        ILyricProviderClient client,
        TrackMetadata track,
        CatalogSearchContext context,
        bool hasNetEaseProvider,
        bool hasCatalogSeedProvider,
        int staggerDelayMs,
        int timeoutMs,
        CancellationToken raceToken)
    {
        bool isCatalogProvider = client.Provider is LyricProvider.NetEase or LyricProvider.QQMusic;
        try
        {
            if (staggerDelayMs > 0)
            {
                await Task.Delay(staggerDelayMs, raceToken).ConfigureAwait(false);
            }

            // Give t=0 NetEase a brief bounded head-start (<= 80ms after QQ's 120ms stagger) before QQ/Kugou/LRCLIB run when DurationMs is unknown,
            // so NetEase's authoritative dt & tns aliases seed downstream queries while preserving NetEase -> QQ -> Kugou -> LRCLIB stagger priority.
            if (client.Provider == LyricProvider.QQMusic &&
                hasNetEaseProvider &&
                track.DurationMs is null &&
                context.InferredCatalogDurationMs is null)
            {
                int netEaseWaitMs = Math.Clamp(timeoutMs / 6, 40, 80);
                await Task.WhenAny(context.NetEasePrimaryDoneTask, Task.Delay(netEaseWaitMs, raceToken)).ConfigureAwait(false);
                raceToken.ThrowIfCancellationRequested();
            }
            else if (!isCatalogProvider &&
                     hasCatalogSeedProvider &&
                     track.DurationMs is null &&
                     context.InferredCatalogDurationMs is null)
            {
                int seedWaitMs = Math.Clamp(timeoutMs / 4, 60, 180);
                await Task.WhenAny(context.CatalogSeededTask, Task.Delay(seedWaitMs, raceToken)).ConfigureAwait(false);
                raceToken.ThrowIfCancellationRequested();
            }

            string primaryQuery = BuildDefaultSearchQuery(track);
            IReadOnlyList<ProviderCandidateDetail> details = await client
                .SearchDetailedAsync(track, primaryQuery, context, timeoutMs, raceToken)
                .ConfigureAwait(false);

            if (client.Provider == LyricProvider.NetEase)
            {
                context.SignalNetEasePrimaryCompleted();
            }

            // Fallback 1: Bare title query if initial full query returned nothing or weak matches (e.g. OST suffix).
            string bareTitle = TrackMatcher.BareTitle(track.Title);
            if ((details.Count == 0 || details[0].Candidate.MatchScore < TrackMatcher.HighConfidenceScore) &&
                !string.IsNullOrWhiteSpace(bareTitle) &&
                !string.Equals(bareTitle, track.Title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                string bareQuery = track.Artists.Count > 0 ? $"{bareTitle} {track.Artists[0]}" : bareTitle;
                IReadOnlyList<ProviderCandidateDetail> fallbackDetails = await client
                    .SearchDetailedAsync(track, bareQuery, context, timeoutMs, raceToken)
                    .ConfigureAwait(false);

                details = MergeAndRankProviderDetails(details, fallbackDetails, context);
            }

            // Fallback 2: Bilingual / translated title alias queries (e.g. "火花 RADWIMPS" <-> "スパークル (movie ver.) RADWIMPS")
            IReadOnlyList<string> learnedAliases = context.GetTitleAliasesSnapshot();
            if (learnedAliases.Count > 0 &&
                (details.Count == 0 || details[0].Candidate.MatchScore < TrackMatcher.HighConfidenceScore))
            {
                string primaryArtist = track.Artists.Count > 0 ? track.Artists[0].Trim() : string.Empty;
                foreach (string aliasTitle in learnedAliases.Take(2))
                {
                    string aliasQuery = primaryArtist.Length > 0 ? $"{aliasTitle} {primaryArtist}" : aliasTitle;
                    if (string.Equals(aliasQuery, primaryQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    IReadOnlyList<ProviderCandidateDetail> aliasDetails = await client
                        .SearchDetailedAsync(track, aliasQuery, context, timeoutMs, raceToken)
                        .ConfigureAwait(false);

                    details = MergeAndRankProviderDetails(details, aliasDetails, context);
                    if (details.Count > 0 && details[0].Candidate.MatchScore >= TrackMatcher.HighConfidenceScore)
                    {
                        break;
                    }
                }
            }

            if (isCatalogProvider)
            {
                context.SignalCatalogProviderCompleted();
            }

            long? authDurationMs = context.AuthoritativeDurationMs;
            int attemptedFetches = 0;

            foreach (ProviderCandidateDetail rawDetail in details)
            {
                ProviderCandidateDetail detail = authDurationMs is > 0 || context.GetTitleAliasesSnapshot().Count > 0
                    ? rawDetail.Reevaluate(context)
                    : rawDetail;

                if (detail.Candidate.MatchScore < TrackMatcher.DefaultMinimumAcceptScore)
                {
                    continue;
                }

                if (!IsAcceptableAutoCandidate(track, detail, authDurationMs))
                {
                    continue;
                }

                if (attemptedFetches >= 3)
                {
                    break;
                }

                attemptedFetches++;
                LyricDocument? doc = await client.FetchAsync(detail.Candidate.Source, timeoutMs, raceToken).ConfigureAwait(false);
                if (doc is null || TrackMatcher.IsStubOrUnrequestedInstrumental(doc, track))
                {
                    continue;
                }

                // Always prefer the authoritative catalog candidate DurationMs over raw trailing lyric-line sentinel timestamps
                // (e.g. UGC KRC files with a 518s trailing credit/outro duration on a 266s studio song).
                if (detail.Candidate.DurationMs is > 0)
                {
                    doc = doc with { InferredDurationMs = detail.Candidate.DurationMs };
                }

                return new ProviderRaceEntry(client.Provider, doc, detail.Candidate.MatchScore, detail);
            }
        }
        catch (OperationCanceledException) when (raceToken.IsCancellationRequested)
        {
            return new ProviderRaceEntry(client.Provider, null, 0.0, null);
        }
        catch (Exception)
        {
            return new ProviderRaceEntry(client.Provider, null, 0.0, null);
        }
        finally
        {
            if (isCatalogProvider)
            {
                context.SignalCatalogProviderCompleted();
            }
        }

        return new ProviderRaceEntry(client.Provider, null, 0.0, null);
    }

    private static IReadOnlyList<ProviderCandidateDetail> MergeAndRankProviderDetails(
        IReadOnlyList<ProviderCandidateDetail> first,
        IReadOnlyList<ProviderCandidateDetail> second,
        CatalogSearchContext context)
    {
        if (second.Count == 0)
        {
            return first;
        }

        var merged = new Dictionary<string, ProviderCandidateDetail>(StringComparer.Ordinal);
        foreach (ProviderCandidateDetail d in first.Concat(second))
        {
            ProviderCandidateDetail refreshed = d.Reevaluate(context);
            string id = refreshed.Candidate.Source.Id;
            if (!merged.TryGetValue(id, out ProviderCandidateDetail? existing) ||
                refreshed.Candidate.MatchScore > existing.Candidate.MatchScore)
            {
                merged[id] = refreshed;
            }
        }

        var list = merged.Values.ToList();
        list.Sort((a, b) => b.Candidate.MatchScore.CompareTo(a.Candidate.MatchScore));
        return list;
    }

    private static bool IsAcceptableAutoCandidate(
        TrackMetadata originalTrack,
        ProviderCandidateDetail detail,
        long? authoritativeDurationMs)
    {
        if (detail.Candidate.MatchScore < TrackMatcher.DefaultMinimumAcceptScore)
        {
            return false;
        }

        // Guard against wrong-artist songs/covers sharing the same title (e.g. "戴娆 - 爱情神话" vs "毛不易 - 爱情神话",
        // or "沈幼楚 - 搁浅" vs "周杰伦 - 搁浅") when the playing track specifies artist(s).
        if (originalTrack.Artists.Count > 0 && detail.AllArtists.Count > 0 && detail.Evaluation.ArtistScore < 0.45)
        {
            bool exactPlayerDurationAgree = originalTrack.DurationMs is > 0 &&
                                            detail.Candidate.DurationMs is > 0 &&
                                            Math.Abs(originalTrack.DurationMs.Value - detail.Candidate.DurationMs.Value) <= 2_500;
            if (!exactPlayerDurationAgree)
            {
                return false;
            }
        }

        // Reject suspiciously short snippets (< 85s) when user did not request a short cut and catalog says full song.
        if (!TrackMatcher.RequestsShortTrack(originalTrack.Title) &&
            detail.Candidate.DurationMs is > 0 and < TrackMatcher.SuspiciousShortDurationThresholdMs &&
            (originalTrack.DurationMs is null or >= TrackMatcher.SuspiciousShortDurationThresholdMs))
        {
            if (authoritativeDurationMs is null or >= TrackMatcher.SuspiciousShortDurationThresholdMs)
            {
                return false;
            }
        }

        return true;
    }

    private async Task TryCacheSafeAsync(
        string[] lookupKeys,
        LyricDocument document,
        double matchScore,
        CancellationToken cancel)
    {
        try
        {
            await _cache.PutAsync(lookupKeys, document, matchScore, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Never discard already-resolved lyrics if SQLite cache write hits a transient lock or disk error.
        }
    }

    private static async Task<IReadOnlyList<ProviderCandidateDetail>> SafeSearchProviderDetailedAsync(
        ILyricProviderClient client,
        TrackMetadata track,
        string query,
        CatalogSearchContext context,
        int timeoutMs,
        CancellationToken cancel)
    {
        try
        {
            return await client.SearchDetailedAsync(track, query, context, timeoutMs, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<ProviderCandidateDetail>();
        }
    }

    private async Task<LyricDocument?> FetchRawBySourceAsync(SourceRef source, int timeoutMs, CancellationToken cancel)
    {
        if (source.Provider == LyricProvider.Local)
        {
            return TryParseLocalFile(source.Id);
        }

        if (_providers.TryGetValue(source.Provider, out ILyricProviderClient? client))
        {
            return await client.FetchAsync(source, ClampTimeout(timeoutMs), cancel).ConfigureAwait(false);
        }

        return null;
    }

    private static LyricDocument? TryResolveLocalSidecarOrFolder(TrackMetadata track, LyricSettings settings)
    {
        string[] extensions = settings.PreferWordSynced ? WordFirstExtensions : LineFirstExtensions;

        // 2a. Exact media file sidecar: <mediaDir>\<mediaFileStem>.{yrc,qrc,krc,ttml,lrc}
        if (!string.IsNullOrWhiteSpace(track.LocalMediaPath))
        {
            try
            {
                string fullMediaPath = Path.GetFullPath(track.LocalMediaPath);
                string? dir = Path.GetDirectoryName(fullMediaPath);
                string stem = Path.GetFileNameWithoutExtension(fullMediaPath);
                if (!string.IsNullOrEmpty(dir) && !string.IsNullOrEmpty(stem) && Directory.Exists(dir))
                {
                    foreach (string ext in extensions)
                    {
                        string candidatePath = Path.Combine(dir, stem + ext);
                        if (File.Exists(candidatePath) && TryParseLocalFile(candidatePath) is { } doc)
                        {
                            return doc;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
            }
        }

        // 2b. Configured LocalSearchFolders
        if (settings.LocalSearchFolders is { Count: > 0 } && !string.IsNullOrWhiteSpace(track.Title))
        {
            string safeTitle = SanitizeFileNameStem(track.Title);
            string safeArtist = track.Artists.Count > 0 ? SanitizeFileNameStem(track.Artists[0]) : string.Empty;

            var stems = new List<string>(3);
            if (safeArtist.Length > 0)
            {
                stems.Add($"{safeTitle} - {safeArtist}");
                stems.Add($"{safeArtist} - {safeTitle}");
            }

            stems.Add(safeTitle);

            foreach (string folder in settings.LocalSearchFolders)
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    continue;
                }

                foreach (string stem in stems)
                {
                    foreach (string ext in extensions)
                    {
                        string candidatePath = Path.Combine(folder, stem + ext);
                        if (File.Exists(candidatePath) && TryParseLocalFile(candidatePath) is { } doc)
                        {
                            return doc;
                        }
                    }
                }
            }
        }

        return null;
    }

    public static LyricDocument? TryParseLocalFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            string fullPath = Path.GetFullPath(filePath);
            var source = new SourceRef(LyricProvider.Local, fullPath);
            string ext = Path.GetExtension(fullPath).ToLowerInvariant();

            return ext switch
            {
                ".yrc" => YrcParser.Parse(File.ReadAllText(fullPath), source),
                ".qrc" => QrcParser.ParseEncryptedBytes(File.ReadAllBytes(fullPath), source),
                ".krc" => KrcParser.ParseBytes(File.ReadAllBytes(fullPath), source),
                ".ttml" or ".xml" => TtmlParser.Parse(File.ReadAllText(fullPath), source),
                ".lrc" or ".txt" => LrcParser.Parse(File.ReadAllText(fullPath), source),
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private List<ILyricProviderClient> GetOrderedEnabledProviders(LyricSettings settings)
    {
        var list = new List<ILyricProviderClient>();
        if (settings.EnabledProviders is null)
        {
            return list;
        }

        foreach (LyricProvider p in settings.EnabledProviders)
        {
            if (_providers.TryGetValue(p, out ILyricProviderClient? client) && !list.Contains(client))
            {
                list.Add(client);
            }
        }

        return list;
    }

    internal static int CompareCandidates(
        SyncLevel syncA,
        double scoreA,
        LyricProvider provA,
        long? durA,
        SyncLevel syncB,
        double scoreB,
        LyricProvider provB,
        long? durB,
        long? authoritativeDurationMs,
        LyricSettings settings,
        bool instrumentalRequested = false)
    {
        // 1. Unrequested instrumental placeholders must never outrank real timed/plain lyrics.
        if (!instrumentalRequested)
        {
            bool instA = syncA == SyncLevel.Instrumental;
            bool instB = syncB == SyncLevel.Instrumental;
            if (instA != instB && Math.Max(scoreA, scoreB) >= TrackMatcher.DefaultMinimumAcceptScore)
            {
                if (!instA && scoreA >= TrackMatcher.DefaultMinimumAcceptScore) return -1;
                if (!instB && scoreB >= TrackMatcher.DefaultMinimumAcceptScore) return 1;
            }
        }

        // 2. Reject candidates conflicting (> 12s discrepancy) with authoritative studio catalog duration when a valid non-conflicting match exists.
        if (authoritativeDurationMs is > 0)
        {
            bool conflictA = durA is > 0 && Math.Abs(durA.Value - authoritativeDurationMs.Value) > CatalogDurationConflictToleranceMs;
            bool conflictB = durB is > 0 && Math.Abs(durB.Value - authoritativeDurationMs.Value) > CatalogDurationConflictToleranceMs;
            if (conflictA != conflictB)
            {
                if (!conflictA && scoreA >= TrackMatcher.DefaultMinimumAcceptScore) return -1;
                if (!conflictB && scoreB >= TrackMatcher.DefaultMinimumAcceptScore) return 1;
            }
        }

        // 3. Strict PreferWordSynced rule: ONLY prefer SyllableSynced over LineSynced when:
        //    - syllableScore >= lineScore - 0.05 AND syllableScore >= 0.88
        //    - AND their durations do NOT conflict (> 12s discrepancy).
        if (settings.PreferWordSynced)
        {
            bool wordA = syncA == SyncLevel.SyllableSynced;
            bool wordB = syncB == SyncLevel.SyllableSynced;
            if (wordA != wordB)
            {
                (double syllableScore, double otherScore, long? syllableDur, long? otherDur) = wordA
                    ? (scoreA, scoreB, durA, durB)
                    : (scoreB, scoreA, durB, durA);

                bool pairDurationConflict =
                    (syllableDur is > 0 && otherDur is > 0 && Math.Abs(syllableDur.Value - otherDur.Value) > CatalogDurationConflictToleranceMs) ||
                    (authoritativeDurationMs is > 0 && syllableDur is > 0 && Math.Abs(syllableDur.Value - authoritativeDurationMs.Value) > CatalogDurationConflictToleranceMs);

                if (!pairDurationConflict &&
                    syllableScore >= 0.88 &&
                    syllableScore >= otherScore - 0.05)
                {
                    return wordA ? -1 : 1;
                }
            }
        }

        int scoreCmp = scoreB.CompareTo(scoreA);
        if (Math.Abs(scoreA - scoreB) > 0.005)
        {
            return scoreCmp;
        }

        int rankA = GetProviderOrderIndex(settings.EnabledProviders, provA);
        int rankB = GetProviderOrderIndex(settings.EnabledProviders, provB);
        return rankA.CompareTo(rankB);
    }

    private static int GetProviderOrderIndex(IReadOnlyList<LyricProvider>? order, LyricProvider p)
    {
        if (order is not null)
        {
            for (int i = 0; i < order.Count; i++)
            {
                if (order[i] == p) return i;
            }
        }

        return (int)p;
    }

    private static LyricDocument ApplyDisplayPreferences(LyricDocument doc, bool preferSimplified)
    {
        return preferSimplified ? ChineseTextConverter.ConvertDocumentToSimplified(doc) : doc;
    }

    private static string[] BuildTrackLookupKeys(TrackMetadata track)
    {
        string norm = TrackMatcher.BuildNormalizedTrackLookupKey(track);
        if (!string.IsNullOrWhiteSpace(track.Key.Value) &&
            !string.Equals(track.Key.Value, norm, StringComparison.Ordinal))
        {
            return new[] { norm, track.Key.Value };
        }

        return new[] { norm };
    }

    private static string BuildDefaultSearchQuery(TrackMetadata track)
    {
        string title = track.Title.Trim();
        if (track.Artists.Count > 0 && !string.IsNullOrWhiteSpace(track.Artists[0]))
        {
            return $"{title} {track.Artists[0].Trim()}";
        }

        return title;
    }

    private static string SanitizeFileNameStem(string raw)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return string.Concat(raw.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c));
    }

    private static int ClampTimeout(int configuredTimeoutMs)
    {
        return configuredTimeoutMs <= 0
            ? FlClashHttpClient.StrictMaxRequestTimeoutMs
            : Math.Clamp(configuredTimeoutMs, 250, FlClashHttpClient.StrictMaxRequestTimeoutMs);
    }

    internal static string ResolveLocalDataRoot(string? dataRoot)
    {
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            return Path.GetFullPath(dataRoot);
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Sill");
    }

    private readonly record struct ProviderRaceEntry(
        LyricProvider Provider,
        LyricDocument? Document,
        double MatchScore,
        ProviderCandidateDetail? Detail);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ownedHttpClient?.Dispose();
        _cache.Dispose();
    }
}
