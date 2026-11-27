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
/// <item><c>&lt; 5ms</c> SQLite WAL cache (<c>cache.db</c>)</item>
/// <item>Staggered parallel online race (<c>NetEase</c> t=0ms, <c>QQMusic</c> t=120ms, <c>Kugou</c> t=240ms, <c>LRCLIB</c> t=300ms) with <c>FlClash</c> <c>4.0s</c> timeout &amp; <c>1x</c> TLS EOF retry</item>
/// </list>
/// </summary>
public sealed class LyricsEngine : ILyricsEngine
{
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

        Task<IReadOnlyList<LyricCandidate>>[] searchTasks = activeProviders
            .Select(p => SafeSearchProviderAsync(p, track, query, timeoutMs, cancel))
            .ToArray();

        IReadOnlyList<LyricCandidate>[] results = await Task.WhenAll(searchTasks).ConfigureAwait(false);

        var combined = new List<LyricCandidate>();
        foreach (IReadOnlyList<LyricCandidate> batch in results)
        {
            foreach (LyricCandidate c in batch)
            {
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

        combined.Sort((a, b) => CompareCandidates(a.Sync, a.MatchScore, a.Source.Provider, b.Sync, b.MatchScore, b.Source.Provider, settings));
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

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        raceCts.CancelAfter(timeoutMs + 350);

        var runningTasks = new List<Task<ProviderRaceEntry>>(enabled.Count);
        foreach (ILyricProviderClient client in enabled)
        {
            int staggerMs = Math.Max(0, GetCanonicalStaggerDelayMs(client.Provider) - minDelay);
            runningTasks.Add(RunSingleProviderCandidateAsync(client, track, settings, staggerMs, timeoutMs, raceCts.Token));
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

            if (entry.Document is not null)
            {
                collected.Add(entry);

                // Early-exit optimization: if a fast provider delivered a high-confidence syllable-synced (or instrumental)
                // match, cancel remaining staggered/in-flight providers immediately.
                bool satisfiesSyncPreference = !settings.PreferWordSynced ||
                                               entry.Document.Sync is SyncLevel.SyllableSynced or SyncLevel.Instrumental;
                if (satisfiesSyncPreference && entry.MatchScore >= TrackMatcher.HighConfidenceScore)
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

        collected.Sort((a, b) => CompareCandidates(
            a.Document!.Sync,
            a.MatchScore,
            a.Provider,
            b.Document!.Sync,
            b.MatchScore,
            b.Provider,
            settings));

        ProviderRaceEntry best = collected[0];
        return (best.Document, best.MatchScore, $"OnlineRace:{best.Provider}({best.MatchScore:0.00})");
    }

    private async Task<ProviderRaceEntry> RunSingleProviderCandidateAsync(
        ILyricProviderClient client,
        TrackMetadata track,
        LyricSettings settings,
        int staggerDelayMs,
        int timeoutMs,
        CancellationToken raceToken)
    {
        try
        {
            if (staggerDelayMs > 0)
            {
                await Task.Delay(staggerDelayMs, raceToken).ConfigureAwait(false);
            }

            string primaryQuery = BuildDefaultSearchQuery(track);
            IReadOnlyList<LyricCandidate> candidates = await client
                .SearchAsync(track, primaryQuery, timeoutMs, raceToken)
                .ConfigureAwait(false);

            // Fallback query using bare title if initial full query returned nothing or weak matches (e.g. OST suffix).
            string bareTitle = TrackMatcher.BareTitle(track.Title);
            if ((candidates.Count == 0 || candidates[0].MatchScore < TrackMatcher.DefaultMinimumAcceptScore) &&
                !string.IsNullOrWhiteSpace(bareTitle) &&
                !string.Equals(bareTitle, track.Title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                string bareQuery = track.Artists.Count > 0 ? $"{bareTitle} {track.Artists[0]}" : bareTitle;
                IReadOnlyList<LyricCandidate> fallbackCandidates = await client
                    .SearchAsync(track, bareQuery, timeoutMs, raceToken)
                    .ConfigureAwait(false);

                if (fallbackCandidates.Count > 0 &&
                    (candidates.Count == 0 || fallbackCandidates[0].MatchScore > candidates[0].MatchScore))
                {
                    candidates = fallbackCandidates;
                }
            }

            foreach (LyricCandidate candidate in candidates.Take(3))
            {
                if (candidate.MatchScore < TrackMatcher.DefaultMinimumAcceptScore)
                {
                    break;
                }

                LyricDocument? doc = await client.FetchAsync(candidate.Source, timeoutMs, raceToken).ConfigureAwait(false);
                if (doc is { Lines.Count: > 0 })
                {
                    if (candidate.DurationMs is > 0 &&
                        (!doc.InferredDurationMs.HasValue || doc.InferredDurationMs.Value < candidate.DurationMs.Value))
                    {
                        doc = doc with { InferredDurationMs = candidate.DurationMs };
                    }

                    return new ProviderRaceEntry(client.Provider, doc, candidate.MatchScore);
                }
            }
        }
        catch (OperationCanceledException) when (raceToken.IsCancellationRequested)
        {
            return new ProviderRaceEntry(client.Provider, null, 0.0);
        }
        catch (Exception)
        {
            return new ProviderRaceEntry(client.Provider, null, 0.0);
        }

        return new ProviderRaceEntry(client.Provider, null, 0.0);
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

    private async Task<IReadOnlyList<LyricCandidate>> SafeSearchProviderAsync(
        ILyricProviderClient client,
        TrackMetadata track,
        string query,
        int timeoutMs,
        CancellationToken cancel)
    {
        try
        {
            return await client.SearchAsync(track, query, timeoutMs, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<LyricCandidate>();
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

    private static int CompareCandidates(
        SyncLevel syncA,
        double scoreA,
        LyricProvider provA,
        SyncLevel syncB,
        double scoreB,
        LyricProvider provB,
        LyricSettings settings)
    {
        if (settings.PreferWordSynced)
        {
            bool wordA = syncA == SyncLevel.SyllableSynced;
            bool wordB = syncB == SyncLevel.SyllableSynced;
            // Prefer word-synced when both candidates have strong match scores (within 0.14 margin).
            if (wordA != wordB && Math.Abs(scoreA - scoreB) <= 0.14 && Math.Max(scoreA, scoreB) >= 0.72)
            {
                return wordA ? -1 : 1;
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
        double MatchScore);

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
