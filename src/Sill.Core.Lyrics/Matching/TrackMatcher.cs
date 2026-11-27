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
/// (<c>0.65 Title + 0.35 Artist = 1.00</c>) and penalizes unrequested Live / Instrumental / DJ / Remix editions.
/// </summary>
public static partial class TrackMatcher
{
    public const double DefaultMinimumAcceptScore = 0.62;
    public const double HighConfidenceScore = 0.90;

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
        ShortCut = 1 << 7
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

    public static string ExtractEditionTag(string? title, string? album = null)
    {
        EditionFlags flags = DetectEditions(title) | DetectEditions(album);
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
        if (flags.HasFlag(EditionFlags.TempoAltered)) parts.Add("Speed");
        if (flags.HasFlag(EditionFlags.ShortCut)) parts.Add("Short");
        return string.Join("/", parts);
    }

    public static MatchEvaluation Evaluate(
        TrackMetadata target,
        IReadOnlyList<string> candidateTitles,
        IReadOnlyList<string> candidateArtists,
        string? candidateAlbum,
        long? candidateDurationMs)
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
        double artistScore = hasArtist ? ComputeArtistScore(targetArtists, candArtists) : 1.0;
        double durationScore = hasDuration
            ? ComputeDurationScore(target.DurationMs!.Value, candidateDurationMs!.Value)
            : 1.0;
        double albumScore = hasAlbum
            ? ComputeTextSimilarity(target.Album, candidateAlbum!)
            : 1.0;

        string primaryCandidateTitle = candidateTitles.Count > 0 ? candidateTitles[0] : string.Empty;
        EditionFlags targetEditions = DetectEditions(target.Title) | DetectEditions(target.Album);
        EditionFlags candidateEditions = DetectEditions(primaryCandidateTitle) | DetectEditions(candidateAlbum);

        double penalty = ComputeEditionPenalty(targetEditions, candidateEditions);

        // Severe duration mismatch guard when both durations are reliably present (e.g., 90s TV size vs 260s full song).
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
        string editionTag = ExtractEditionTag(primaryCandidateTitle, candidateAlbum);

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

            // Check bracketed alternate titles (e.g., "Dream lantern (夢灯籠)" vs "梦灯笼").
            var candBracketed = ExtractBracketTokens(candRaw);
            if (candBracketed.Any(b => b.Length >= 2 && (b == bareTarget || b == fullTarget)) ||
                targetBracketed.Any(b => b.Length >= 2 && (b == bareCand || b == fullCand)))
            {
                best = Math.Max(best, 0.96);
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
        if (unrequested.HasFlag(EditionFlags.Cover)) penalty += 0.24;
        if (unrequested.HasFlag(EditionFlags.TempoAltered)) penalty += 0.28;
        if (unrequested.HasFlag(EditionFlags.Acoustic)) penalty += 0.18;
        if (unrequested.HasFlag(EditionFlags.ShortCut)) penalty += 0.22;

        // If user explicitly requested Live / Instrumental / Remix, slightly penalize plain studio editions so exact edition wins.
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

    [GeneratedRegex(@"(?i)(?:伴奏|纯音乐|純音樂|卡拉ok|\binstrumental\b|\binst\.?(?:\b|$)|\boff\s*vocal\b|\bbacking\s*track\b|\bkaraoke\b)")]
    private static partial Regex InstrumentalRegex();

    [GeneratedRegex(@"(?i)(?:\blive\b|现场版?|演唱會|演唱会|音乐会|\bunplugged\b|\bconcert\b)")]
    private static partial Regex LiveRegex();

    [GeneratedRegex(@"(?i)(?:\bdj\b|dj版|慢摇|电音版|\bclub\s*mix\b|\bbootleg\b)")]
    private static partial Regex DjRegex();

    [GeneratedRegex(@"(?i)(?:\bremix\b|\bmashup\b|\bvip\s*mix\b)")]
    private static partial Regex RemixRegex();

    [GeneratedRegex(@"(?i)(?:\bacoustic\b|不插电|吉他版|钢琴版)")]
    private static partial Regex AcousticRegex();

    [GeneratedRegex(@"(?i)(?:\bcover\b|翻唱)")]
    private static partial Regex CoverRegex();

    [GeneratedRegex(@"(?i)(?:\bsped\s*up\b|\bslowed\b|倍速|0\.8x|0\.9x|1\.1x|1\.2x|1\.25x|\bnightcore\b)")]
    private static partial Regex TempoRegex();

    [GeneratedRegex(@"(?i)(?:\btv\s*size\b|\bshort\s*ver|\bmovie\s*ver|\bdemo\b|片段)")]
    private static partial Regex ShortCutRegex();
}
