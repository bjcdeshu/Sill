#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Sill.Contracts;
using Sill.Core.Lyrics.Normalization;

namespace Sill.Core.Lyrics.Matching;

/// <summary>
/// Duration-optional &amp; Traditional/Simplified-Chinese-aware track matcher.
/// Dynamically re-normalizes field weights when stock <c>cloudmusic.exe</c> omits <c>Album</c> and <c>DurationMs</c>
/// (<c>0.65 Title + 0.35 Artist = 1.00</c>), supports cross-provider bilingual title/artist aliases,
/// and penalizes unrequested Live / Instrumental / DJ / Remix / Cover / Speed / Short-Snippet editions.
/// </summary>
public static partial class TrackMatcher
{
    public const double DefaultMinimumAcceptScore = 0.62;
    public const double HighConfidenceScore = 0.90;
    public const long SuspiciousShortDurationThresholdMs = 85_000;
    public const long AuthoritativeStudioMinDurationMs = 90_000;

    private const double BaseTitleWeight = 0.55;
    private const double BaseArtistWeight = 0.30;
    private const double BaseDurationWeight = 0.10;
    private const double BaseAlbumWeight = 0.05;

    private const double DurationLessTitleWeight = 0.65;
    private const double DurationLessArtistWeight = 0.35;

    [Flags]
    internal enum EditionFlags
    {
        None = 0,
        Live = 1 << 0,
        Instrumental = 1 << 1,
        Dj = 1 << 2,
        Remix = 1 << 3,
        Acoustic = 1 << 4,
        Cover = 1 << 5,
        TempoAltered = 1 << 6,
        ShortCut = 1 << 7,
        Movie = 1 << 8,
        Vinyl = 1 << 9
    }

    public sealed record MatchEvaluation(
        double Score,
        double TitleScore,
        double ArtistScore,
        double DurationScore,
        double AlbumScore,
        double Penalty,
        string EditionTag);

    /// <summary>
    /// Computes a deterministic cache lookup key normalized via <see cref="ChineseTextConverter.FoldForMatch"/>.
    /// </summary>
    public static string BuildNormalizedTrackLookupKey(TrackMetadata track)
    {
        ArgumentNullException.ThrowIfNull(track);
        string title = NormalizeCoreToken(StripFeaturedSuffix(track.Title));
        var artists = ExtractNormalizedArtists(track.Artists);
        artists.Sort(StringComparer.Ordinal);
        string artistPart = string.Join("&", artists);
        // Bucket duration to nearest 3 seconds only when known; omit bucket when null/0 so stock NetEase matches consistently.
        string durationBucket = track.DurationMs is > 0
            ? $"|d:{Math.Round(track.DurationMs.Value / 3000.0):0}"
            : string.Empty;
        return $"{title}|a:{artistPart}{durationBucket}";
    }

    public static string BareTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        string folded = ChineseTextConverter.ToSimplifiedChinese(title).Trim();
        string withoutBrackets = BracketRegex().Replace(folded, " ");
        int dashIdx = withoutBrackets.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            string suffix = withoutBrackets[(dashIdx + 3)..];
            if (DetectEditions(suffix) != EditionFlags.None ||
                suffix.Contains("remaster", StringComparison.OrdinalIgnoreCase) ||
                suffix.Contains("version", StringComparison.OrdinalIgnoreCase) ||
                suffix.Contains("版", StringComparison.Ordinal))
            {
                withoutBrackets = withoutBrackets[..dashIdx];
            }
        }

        withoutBrackets = StripFeaturedSuffix(withoutBrackets);
        string cleaned = CollapseWhitespace(withoutBrackets);
        return cleaned.Length > 0 ? cleaned : folded;
    }

    public static bool RequestsShortTrack(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        string folded = ChineseTextConverter.FoldForMatch(title);
        return ExplicitShortRequestRegex().IsMatch(folded);
    }

    public static bool IsInstrumentalRequested(TrackMetadata track)
    {
        ArgumentNullException.ThrowIfNull(track);
        EditionFlags flags = DetectEditions(track.Title) | DetectEditions(track.Album);
        return flags.HasFlag(EditionFlags.Instrumental);
    }

    public static IReadOnlyList<string> ExpandBilingualTitleSynonyms(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return Array.Empty<string>();
        }

        string bare = BareTitle(title);
        var list = new List<string>(2);
        if (string.Equals(bare, "花火", StringComparison.Ordinal))
        {
            list.Add("火花");
        }
        else if (string.Equals(bare, "火花", StringComparison.Ordinal))
        {
            list.Add("花火");
        }

        return list;
    }

    public static string ExtractEditionTag(string? title, string? album = null)
    {
        EditionFlags flags = DetectEditions(title) | DetectEditions(album);
        return FormatEditionFlags(flags);
    }

    internal static string FormatEditionFlags(EditionFlags flags)
    {
        if (flags == EditionFlags.None)
        {
            return string.Empty;
        }

        var parts = new List<string>(3);
        if (flags.HasFlag(EditionFlags.Instrumental)) parts.Add("Instrumental");
        if (flags.HasFlag(EditionFlags.Live)) parts.Add("Live");
        if (flags.HasFlag(EditionFlags.Dj)) parts.Add("DJ");
        if (flags.HasFlag(EditionFlags.Remix)) parts.Add("Remix");
        if (flags.HasFlag(EditionFlags.Acoustic)) parts.Add("Acoustic");
        if (flags.HasFlag(EditionFlags.Cover)) parts.Add("Cover");
        if ( flags.HasFlag(EditionFlags.TempoAltered)) parts.Add("Speed");
        if (flags.HasFlag(EditionFlags.ShortCut)) parts.Add("Short");
        if (flags.HasFlag(EditionFlags.Vinyl)) parts.Add("Vinyl");
        return string.Join("/", parts);
    }

    public static MatchEvaluation Evaluate(
        TrackMetadata target,
        IReadOnlyList<string> candidateTitles,
        IReadOnlyList<string> candidateArtists,
        string? candidateAlbum,
        long? candidateDurationMs)
    {
        return EvaluateCore(
            target,
            candidateTitles,
            candidateArtists,
            candidateAlbum,
            candidateDurationMs,
            targetTitleAliases: null,
            targetArtistAliases: null,
            extraCandidateEditions: EditionFlags.None);
    }

    public static MatchEvaluation Evaluate(
        TrackMetadata target,
        IReadOnlyList<string> candidateTitles,
        IReadOnlyList<string> candidateArtists,
        string? candidateAlbum,
        long? candidateDurationMs,
        IReadOnlyList<string>? targetTitleAliases,
        IReadOnlyList<string>? targetArtistAliases = null)
    {
        return EvaluateCore(
            target,
            candidateTitles,
            candidateArtists,
            candidateAlbum,
            candidateDurationMs,
            targetTitleAliases,
            targetArtistAliases,
            extraCandidateEditions: EditionFlags.None);
    }

    internal static MatchEvaluation EvaluateCore(
        TrackMetadata target,
        IReadOnlyList<string> candidateTitles,
        IReadOnlyList<string> candidateArtists,
        string? candidateAlbum,
        long? candidateDurationMs,
        IReadOnlyList<string>? targetTitleAliases,
        IReadOnlyList<string>? targetArtistAliases,
        EditionFlags extraCandidateEditions)
    {
        ArgumentNullException.ThrowIfNull(target);

        var targetArtists = ExtractNormalizedArtists(target.Artists);
        var candArtists = ExtractNormalizedArtists(candidateArtists);

        bool hasArtist = targetArtists.Count > 0;
        bool hasDuration = target.DurationMs is > 0 && candidateDurationMs is > 0;
        bool hasAlbum = !string.IsNullOrWhiteSpace(target.Album) && !string.IsNullOrWhiteSpace(candidateAlbum);

        double wTitle;
        double wArtist;
        double wDuration;
        double wAlbum;

        if (!hasDuration && !hasAlbum && hasArtist)
        {
            // Explicit Phase 2 mandate for stock cloudmusic.exe (DurationMs == null, Album == ""):
            // 0.65 Title + 0.35 Artist = 1.00.
            wTitle = DurationLessTitleWeight;
            wArtist = DurationLessArtistWeight;
            wDuration = 0.0;
            wAlbum = 0.0;
        }
        else
        {
            double rawTitle = BaseTitleWeight;
            double rawArtist = hasArtist ? BaseArtistWeight : 0.0;
            double rawDuration = hasDuration ? BaseDurationWeight : 0.0;
            double rawAlbum = hasAlbum ? BaseAlbumWeight : 0.0;
            double sum = rawTitle + rawArtist + rawDuration + rawAlbum;

            wTitle = rawTitle / sum;
            wArtist = rawArtist / sum;
            wDuration = rawDuration / sum;
            wAlbum = rawAlbum / sum;
        }

        double titleScore = ComputeBestTitleScore(target.Title, candidateTitles);
        if (targetTitleAliases is { Count: > 0 } && titleScore < 1.0)
        {
            foreach (string alias in targetTitleAliases)
            {
                if (string.IsNullOrWhiteSpace(alias))
                {
                    continue;
                }

                double aliasScore = ComputeBestTitleScore(alias, candidateTitles);
                if (aliasScore > titleScore)
                {
                    titleScore = aliasScore;
                    if (titleScore >= 1.0)
                    {
                        break;
                    }
                }
            }
        }

        double artistScore = hasArtist ? ComputeArtistScore(targetArtists, candArtists) : 1.0;
        if (hasArtist && artistScore < 1.0 && targetArtistAliases is { Count: > 0 })
        {
            var aliasTokens = ExtractNormalizedArtists(targetArtistAliases);
            if (aliasTokens.Count > 0)
            {
                double aliasArtistScore = ComputeAnyAliasArtistScore(aliasTokens, candArtists);
                if (aliasArtistScore > artistScore)
                {
                    artistScore = aliasArtistScore;
                }
            }
        }

        double durationScore = hasDuration
            ? ComputeDurationScore(target.DurationMs!.Value, candidateDurationMs!.Value)
            : 1.0;
        double albumScore = hasAlbum
            ? ComputeTextSimilarity(target.Album, candidateAlbum!)
            : 1.0;

        string primaryCandidateTitle = candidateTitles.Count > 0 ? candidateTitles[0] : string.Empty;
        EditionFlags targetEditions = DetectEditions(target.Title) | DetectEditions(target.Album);
        EditionFlags candidateEditions = DetectEditions(primaryCandidateTitle) | DetectEditions(candidateAlbum) | extraCandidateEditions;

        double penalty = ComputeEditionPenalty(targetEditions, candidateEditions);

        // Suspiciously short snippet / ringback guard (< 85s) when target duration is unknown and user did not ask for a short cut.
        if ((target.DurationMs is null or <= 0) &&
            candidateDurationMs is > 0 and < SuspiciousShortDurationThresholdMs &&
            !RequestsShortTrack(target.Title))
        {
            penalty += 0.30;
        }

        // Severe duration mismatch guard when both durations are reliably present (e.g., 59s ringtone or 90s TV size vs 240s-534s full song).
        if (hasDuration && Math.Abs(target.DurationMs!.Value - candidateDurationMs!.Value) > 20_000)
        {
            penalty += 0.15;
        }

        // Guard against matching an unrelated song solely by same artist.
        if (titleScore < 0.35)
        {
            penalty += 0.35;
        }

        double weighted =
            wTitle * titleScore +
            wArtist * artistScore +
            wDuration * durationScore +
            wAlbum * albumScore;

        double finalScore = Math.Clamp(Math.Round(weighted - penalty, 4), 0.0, 1.0);
        string editionTag = FormatEditionFlags(candidateEditions);

        return new MatchEvaluation(
            Score: finalScore,
            TitleScore: titleScore,
            ArtistScore: artistScore,
            DurationScore: durationScore,
            AlbumScore: albumScore,
            Penalty: penalty,
            EditionTag: editionTag);
    }

    public static MatchEvaluation Evaluate(
        TrackMetadata target,
        string candidateTitle,
        string candidateArtist,
        string? candidateAlbum,
        long? candidateDurationMs)
    {
        return Evaluate(
            target,
            string.IsNullOrWhiteSpace(candidateTitle) ? Array.Empty<string>() : new[] { candidateTitle },
            string.IsNullOrWhiteSpace(candidateArtist) ? Array.Empty<string>() : new[] { candidateArtist },
            candidateAlbum,
            candidateDurationMs);
    }

    internal static bool IsStubOrUnrequestedInstrumental(LyricDocument? doc, TrackMetadata track)
    {
        if (doc is null || doc.Lines.Count == 0)
        {
            return true;
        }

        if (doc.Lines.Count <= 3)
        {
            bool anyPlaceholder = false;
            bool anyRealLyric = false;
            foreach (LyricLine line in doc.Lines)
            {
                string t = line.Text.Trim();
                if (t.Length == 0)
                {
                    continue;
                }

                if (IsMissingLyricPlaceholder(t))
                {
                    anyPlaceholder = true;
                }
                else if (IsFakeNoLyricsInstrumentalPlaceholder(t))
                {
                    if (!IsInstrumentalRequested(track))
                    {
                        return true;
                    }
                }
                else if (!IsCreditOnlyLine(t))
                {
                    anyRealLyric = true;
                }
            }

            if (anyPlaceholder && !anyRealLyric)
            {
                return true;
            }

            // 1-2 lines containing ONLY credits ("作词: ...", "作曲: ...") with zero sung lyrics
            if (!anyRealLyric && doc.Sync != SyncLevel.Instrumental)
            {
                return true;
            }
        }

        if (doc.Sync == SyncLevel.Instrumental && !IsInstrumentalRequested(track))
        {
            foreach (LyricLine line in doc.Lines)
            {
                if (IsFakeNoLyricsInstrumentalPlaceholder(line.Text))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsMissingLyricPlaceholder(string text)
    {
        return text.Contains("暂无歌词", StringComparison.Ordinal) ||
               text.Contains("暫無歌詞", StringComparison.Ordinal) ||
               text.Contains("无歌词", StringComparison.Ordinal) ||
               text.Contains("没有歌词", StringComparison.Ordinal) ||
               text.Contains("歌词加载失败", StringComparison.Ordinal) ||
               text.Contains("歌词上传中", StringComparison.Ordinal) ||
               text.Contains("应版权方要求", StringComparison.Ordinal) ||
               text.Equals("No lyrics", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFakeNoLyricsInstrumentalPlaceholder(string text)
    {
        // QQ Music's notorious copyright/unlicensed vocal-track placeholder: "此歌曲为没有填词的纯音乐，请您欣赏"
        return text.Contains("没有填词的纯音乐", StringComparison.Ordinal) ||
               text.Contains("沒有填詞的純音樂", StringComparison.Ordinal) ||
               text.Contains("此歌曲为没有填词", StringComparison.Ordinal);
    }

    internal static bool IsCreditOnlyLine(string text)
    {
        return text.StartsWith("作词", StringComparison.Ordinal) ||
               text.StartsWith("作詞", StringComparison.Ordinal) ||
               text.StartsWith("作曲", StringComparison.Ordinal) ||
               text.StartsWith("编曲", StringComparison.Ordinal) ||
               text.StartsWith("編曲", StringComparison.Ordinal) ||
               text.StartsWith("制作人", StringComparison.Ordinal) ||
               text.StartsWith("製作人", StringComparison.Ordinal) ||
               text.StartsWith("监制", StringComparison.Ordinal) ||
               text.StartsWith("出品", StringComparison.Ordinal) ||
               text.StartsWith("词：", StringComparison.Ordinal) ||
               text.StartsWith("曲：", StringComparison.Ordinal) ||
               text.StartsWith("词:", StringComparison.Ordinal) ||
               text.StartsWith("曲:", StringComparison.Ordinal);
    }

    internal static bool DoesSingleArtistEntryMatchTarget(
        IEnumerable<string> singleArtistEntryTokens,
        IReadOnlyList<string> targetArtists)
    {
        if (targetArtists.Count == 0)
        {
            return false;
        }

        List<string> normEntry = ExtractNormalizedArtists(singleArtistEntryTokens);
        List<string> normTargets = ExtractNormalizedArtists(targetArtists);
        if (normEntry.Count == 0 || normTargets.Count == 0)
        {
            return false;
        }

        foreach (string t in normTargets)
        {
            if (normEntry.Any(e => e == t))
            {
                return true;
            }

            if (t.Length >= 2 && normEntry.Any(e => e.Length >= 2 && (e.Contains(t, StringComparison.Ordinal) || t.Contains(e, StringComparison.Ordinal))))
            {
                return true;
            }
        }

        return false;
    }

    internal static double ComputeAlbumSimilarity(string? targetAlbum, string? candidateAlbum)
    {
        if (string.IsNullOrWhiteSpace(targetAlbum) || string.IsNullOrWhiteSpace(candidateAlbum))
        {
            return 0.0;
        }

        return ComputeTextSimilarity(targetAlbum, candidateAlbum);
    }

    private static double ComputeBestTitleScore(string targetTitle, IReadOnlyList<string> candidateTitles)
    {
        if (string.IsNullOrWhiteSpace(targetTitle) || candidateTitles.Count == 0)
        {
            return 0.0;
        }

        string fullTarget = NormalizeCoreToken(targetTitle);
        string bareTarget = NormalizeCoreToken(BareTitle(targetTitle));
        var targetBracketed = ExtractBracketTokens(targetTitle);

        double best = 0.0;
        foreach (string candRaw in candidateTitles)
        {
            if (string.IsNullOrWhiteSpace(candRaw))
            {
                continue;
            }

            string fullCand = NormalizeCoreToken(candRaw);
            string bareCand = NormalizeCoreToken(BareTitle(candRaw));

            if (fullTarget.Length > 0 && fullTarget == fullCand)
            {
                return 1.0;
            }

            if (bareTarget.Length > 0 && bareTarget == bareCand)
            {
                // Exact core title match; if target had no unrequested edition difference, treat as full title match.
                best = Math.Max(best, 1.0);
                continue;
            }

            // Check bracketed alternate titles (e.g., "Dream lantern (夢灯籠)" vs "梦灯笼", or "スパークル (火花)(Movie ver.)" vs "火花").
            var candBracketed = ExtractBracketTokens(candRaw);
            if (candBracketed.Any(b => b.Length >= 2 && (b == bareTarget || b == fullTarget)) ||
                targetBracketed.Any(b => b.Length >= 2 && (b == bareCand || b == fullCand)))
            {
                best = Math.Max(best, 0.98);
                continue;
            }

            if (bareTarget.Length >= 2 && bareCand.Length >= 2)
            {
                if (bareCand.StartsWith(bareTarget, StringComparison.Ordinal) ||
                    bareTarget.StartsWith(bareCand, StringComparison.Ordinal))
                {
                    double ratio = (double)Math.Min(bareTarget.Length, bareCand.Length) /
                                   Math.Max(bareTarget.Length, bareCand.Length);
                    best = Math.Max(best, 0.75 + 0.20 * ratio);
                    continue;
                }
            }

            best = Math.Max(best, ComputeTokenSimilarity(bareTarget, bareCand) * 0.90);
        }

        return Math.Clamp(best, 0.0, 1.0);
    }

    private static double ComputeAnyAliasArtistScore(List<string> aliasTokens, List<string> candidateArtists)
    {
        if (aliasTokens.Count == 0 || candidateArtists.Count == 0)
        {
            return 0.0;
        }

        foreach (string alias in aliasTokens)
        {
            if (candidateArtists.Any(c => c == alias))
            {
                return 1.0;
            }

            if (alias.Length >= 2 &&
                candidateArtists.Any(c => c.Length >= 2 && (c.Contains(alias, StringComparison.Ordinal) || alias.Contains(c, StringComparison.Ordinal))))
            {
                return 0.95;
            }
        }

        return 0.0;
    }

    private static double ComputeArtistScore(List<string> targetArtists, List<string> candidateArtists)
    {
        if (targetArtists.Count == 0)
        {
            return 1.0;
        }

        if (candidateArtists.Count == 0)
        {
            return 0.0;
        }

        int matchedTargetCount = 0;
        foreach (string t in targetArtists)
        {
            bool exact = candidateArtists.Any(c => c == t);
            if (exact)
            {
                matchedTargetCount++;
                continue;
            }

            bool partial = candidateArtists.Any(c =>
                (c.Length >= 2 && t.Length >= 2) &&
                (c.Contains(t, StringComparison.Ordinal) || t.Contains(c, StringComparison.Ordinal)));
            if (partial)
            {
                matchedTargetCount++;
            }
        }

        if (matchedTargetCount == targetArtists.Count)
        {
            return 1.0;
        }

        if (matchedTargetCount > 0)
        {
            return 0.75 + 0.25 * ((double)matchedTargetCount / targetArtists.Count);
        }

        // Fallback fuzzy similarity across primary artist
        return ComputeTokenSimilarity(targetArtists[0], candidateArtists[0]) * 0.70;
    }

    private static double ComputeDurationScore(long targetMs, long candidateMs)
    {
        long diff = Math.Abs(targetMs - candidateMs);
        if (diff <= 1_500) return 1.0;
        if (diff <= 3_500) return 1.0 - 0.20 * ((diff - 1_500) / 2_000.0);
        if (diff <= 8_000) return 0.80 - 0.50 * ((diff - 3_500) / 4_500.0);
        if (diff <= 15_000) return 0.30 * (1.0 - (diff - 8_000) / 7_000.0);
        return 0.0;
    }

    private static double ComputeTextSimilarity(string a, string b)
    {
        string na = NormalizeCoreToken(a);
        string nb = NormalizeCoreToken(b);
        if (na.Length == 0 || nb.Length == 0) return 0.0;
        if (na == nb) return 1.0;
        if (na.Contains(nb, StringComparison.Ordinal) || nb.Contains(na, StringComparison.Ordinal))
        {
            return 0.88;
        }

        return ComputeTokenSimilarity(na, nb);
    }

    private static double ComputeEditionPenalty(EditionFlags target, EditionFlags candidate)
    {
        double penalty = 0.0;
        EditionFlags unrequested = candidate & ~target;

        if (unrequested.HasFlag(EditionFlags.Instrumental)) penalty += 0.45;
        if (unrequested.HasFlag(EditionFlags.Live)) penalty += 0.28;
        if (unrequested.HasFlag(EditionFlags.Dj)) penalty += 0.32;
        if (unrequested.HasFlag(EditionFlags.Remix)) penalty += 0.26;
        if (unrequested.HasFlag(EditionFlags.Cover)) penalty += 0.28;
        if (unrequested.HasFlag(EditionFlags.TempoAltered)) penalty += 0.28;
        if (unrequested.HasFlag(EditionFlags.Acoustic)) penalty += 0.18;
        if (unrequested.HasFlag(EditionFlags.ShortCut)) penalty += 0.26;
        if (unrequested.HasFlag(EditionFlags.Vinyl)) penalty += 0.12;

        // If user explicitly requested Live / Instrumental / Remix / Movie, slightly penalize plain studio editions so exact edition wins.
        EditionFlags missingRequested = target & ~candidate;
        if (missingRequested != EditionFlags.None)
        {
            penalty += 0.14;
        }

        return penalty;
    }

    internal static EditionFlags DetectEditions(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return EditionFlags.None;
        }

        string folded = ChineseTextConverter.FoldForMatch(text);
        EditionFlags flags = EditionFlags.None;

        if (InstrumentalRegex().IsMatch(folded)) flags |= EditionFlags.Instrumental;
        if (LiveRegex().IsMatch(folded)) flags |= EditionFlags.Live;
        if (DjRegex().IsMatch(folded)) flags |= EditionFlags.Dj;
        if (RemixRegex().IsMatch(folded)) flags |= EditionFlags.Remix;
        if (AcousticRegex().IsMatch(folded)) flags |= EditionFlags.Acoustic;
        if (CoverRegex().IsMatch(folded)) flags |= EditionFlags.Cover;
        if (TempoRegex().IsMatch(folded)) flags |= EditionFlags.TempoAltered;
        if (ShortCutRegex().IsMatch(folded)) flags |= EditionFlags.ShortCut;
        if (MovieEditionRegex().IsMatch(folded)) flags |= EditionFlags.Movie;
        if (VinylEditionRegex().IsMatch(folded)) flags |= EditionFlags.Vinyl;

        return flags;
    }

    internal static List<string> ExtractNormalizedArtists(IEnumerable<string>? rawArtists)
    {
        var result = new List<string>();
        if (rawArtists is null)
        {
            return result;
        }

        foreach (string raw in rawArtists)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (string piece in ArtistSplitRegex().Split(raw))
            {
                string norm = NormalizeCoreToken(piece);
                if (norm.Length > 0 && !result.Contains(norm, StringComparer.Ordinal))
                {
                    result.Add(norm);
                }
            }
        }

        return result;
    }

    internal static string NormalizeCoreToken(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        string folded = ChineseTextConverter.FoldForMatch(input);
        var sb = new StringBuilder(folded.Length);
        bool prevSpace = true;

        foreach (char ch in folded)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevSpace = false;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
        }

        return sb.ToString().Trim();
    }

    private static List<string> ExtractBracketTokens(string text)
    {
        var list = new List<string>();
        foreach (Match m in BracketInnerRegex().Matches(text))
        {
            for (int g = 1; g < m.Groups.Count; g++)
            {
                if (m.Groups[g].Success)
                {
                    string val = m.Groups[g].Value;
                    if (DetectEditions(val) == EditionFlags.None &&
                        !val.Contains("feat", StringComparison.OrdinalIgnoreCase) &&
                        !val.Contains("ft.", StringComparison.OrdinalIgnoreCase))
                    {
                        string norm = NormalizeCoreToken(val);
                        if (norm.Length > 0)
                        {
                            list.Add(norm);
                        }
                    }
                }
            }
        }

        return list;
    }

    private static string StripFeaturedSuffix(string text)
    {
        return FeatSuffixRegex().Replace(text, string.Empty);
    }

    private static string CollapseWhitespace(string text)
    {
        return MultiSpaceRegex().Replace(text, " ").Trim();
    }

    private static double ComputeTokenSimilarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0.0;
        if (a == b) return 1.0;

        // Character bigram Dice coefficient: fast, allocation-light, works well on both CJK and Latin strings.
        if (a.Length == 1 || b.Length == 1)
        {
            return a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal) ? 0.6 : 0.0;
        }

        var bigramsA = new Dictionary<(char, char), int>(a.Length - 1);
        for (int i = 0; i < a.Length - 1; i++)
        {
            var bg = (a[i], a[i + 1]);
            bigramsA[bg] = bigramsA.GetValueOrDefault(bg) + 1;
        }

        int intersection = 0;
        for (int i = 0; i < b.Length - 1; i++)
        {
            var bg = (b[i], b[i + 1]);
            if (bigramsA.TryGetValue(bg, out int count) && count > 0)
            {
                intersection++;
                bigramsA[bg] = count - 1;
            }
        }

        return (2.0 * intersection) / ((a.Length - 1) + (b.Length - 1));
    }

    [GeneratedRegex(@"\([^)]*\)|（[^）]*）|\[[^\]]*\]|【[^】]*】|《[^》]*》")]
    private static partial Regex BracketRegex();

    [GeneratedRegex(@"\(([^)]*)\)|（([^）]*)）|\[([^\]]*)\]|【([^】]*)】")]
    private static partial Regex BracketInnerRegex();

    [GeneratedRegex(@"(?i)\s*(?:feat\.?|ft\.?|featuring)\s+.+$")]
    private static partial Regex FeatSuffixRegex();

    [GeneratedRegex(@"(?i)\s*(?:/|、|,|;|&|\bfeat\.?\b|\bft\.?\b|\bwith\b|×)\s*")]
    private static partial Regex ArtistSplitRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    // Use (?<![a-z])...(?![a-z]) rather than \b...\b so ASCII edition tokens glued to CJK characters or digits (e.g. "搁浅(live04)", "搁浅cover", "晴天dj版") are caught reliably.
    [GeneratedRegex(@"(?i)(?:伴奏|纯音乐|純音樂|卡拉ok|消音|(?<![a-z])instrumental(?![a-z])|(?<![a-z])inst\.?(?![a-z])|(?<![a-z])off\s*vocal(?![a-z])|(?<![a-z])backing\s*track(?![a-z])|(?<![a-z])karaoke(?![a-z]))")]
    private static partial Regex InstrumentalRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])live\d*(?![a-z])|现场|演唱會|演唱会|音乐会|巡回|巡演|音乐节|音乐盛典|(?<![a-z])unplugged(?![a-z])|(?<![a-z])concert(?![a-z]))")]
    private static partial Regex LiveRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])dj(?![a-z])|慢摇|电音版|蹦迪|(?<![a-z])club\s*mix(?![a-z])|(?<![a-z])bootleg(?![a-z]))")]
    private static partial Regex DjRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])remix(?![a-z])|(?<![a-z])mashup(?![a-z])|(?<![a-z])vip\s*mix(?![a-z])|混音)")]
    private static partial Regex RemixRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])acoustic(?![a-z])|不插电|吉他版|钢琴版|钢琴抒情|钢琴翻弹)")]
    private static partial Regex AcousticRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])cover(?![a-z])|翻唱|翻自|翻弹|原唱|(?<![a-z])tribute(?![a-z]))")]
    private static partial Regex CoverRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])sped\s*up(?![a-z])|(?<![a-z])slowed(?![a-z])|倍速|加快|加速|慢速|降速|(?:0\.[5-9]\d*|1\.[1-9]\d*)\s*x(?![a-z])|(?<![a-z])nightcore(?![a-z]))")]
    private static partial Regex TempoRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])tv\s*size(?![a-z])|(?<![a-z])short\s*ver(?![a-z])|(?<![a-z])demo(?![a-z])|铃声|彩铃|片段|纯享|高潮版|节选)")]
    private static partial Regex ShortCutRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])movie\s*ver)")]
    private static partial Regex MovieEditionRegex();

    [GeneratedRegex(@"(?i)(?:黑胶|(?<![a-z])vinyl(?![a-z]))")]
    private static partial Regex VinylEditionRegex();

    [GeneratedRegex(@"(?i)(?:(?<![a-z])(?:short|intro|interlude|outro|skit|tv\s*size|demo)(?![a-z])|片段|铃声|彩铃|纯享|高潮版|节选)")]
    private static partial Regex ExplicitShortRequestRegex();
}
