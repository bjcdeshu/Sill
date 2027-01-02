#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sill.Contracts;
using Sill.Core.Lyrics.Matching;

namespace Sill.Core.Lyrics.Parsers;

/// <summary>
/// Shared post-processing, timestamp alignment for translations &amp; romanizations,
/// instrumental heuristics, and multi-format auto-detection.
/// </summary>
public static partial class LyricAligner
{
    public readonly record struct TimedOverlayLine(long StartMs, string Text);

    public static LyricDocument FinalizeDocument(
        SourceRef source,
        List<LyricLine> rawLines,
        IReadOnlyList<TimedOverlayLine>? translations = null,
        IReadOnlyList<TimedOverlayLine>? romanizations = null,
        long? explicitDurationMs = null)
    {
        if (rawLines.Count == 0)
        {
            return new LyricDocument(source, SyncLevel.Plain, explicitDurationMs, Array.Empty<LyricLine>());
        }

        // Preserve relative order for plain lines while sorting timed lines chronologically.
        bool anyTimed = rawLines.Any(l => l.StartMs.HasValue);
        List<LyricLine> ordered = anyTimed
            ? rawLines
                .Select((line, idx) => (line, idx))
                .OrderBy(x => x.line.StartMs ?? long.MaxValue)
                .ThenBy(x => x.idx)
                .Select(x => x.line)
                .ToList()
            : new List<LyricLine>(rawLines);

        // Fill missing EndMs from next timed line or syllable bounds.
        for (int i = 0; i < ordered.Count; i++)
        {
            LyricLine current = ordered[i];
            long? inferredStart = current.StartMs;
            if (!inferredStart.HasValue && current.Syllables.Count > 0)
            {
                inferredStart = current.Syllables[0].StartMs;
            }

            long? inferredEnd = current.EndMs;
            if (current.Syllables.Count > 0)
            {
                long maxSylEnd = current.Syllables.Max(s => s.EndMs);
                if (!inferredEnd.HasValue || maxSylEnd > inferredEnd.Value)
                {
                    inferredEnd = maxSylEnd;
                }
            }

            if (!inferredEnd.HasValue && inferredStart.HasValue)
            {
                for (int next = i + 1; next < ordered.Count; next++)
                {
                    if (ordered[next].StartMs is { } nextStart && nextStart >= inferredStart.Value)
                    {
                        inferredEnd = nextStart;
                        break;
                    }
                }
            }

            if (inferredStart != current.StartMs || inferredEnd != current.EndMs)
            {
                ordered[i] = current with { StartMs = inferredStart, EndMs = inferredEnd };
            }
        }

        if (translations is { Count: > 0 } || romanizations is { Count: > 0 })
        {
            ordered = MergeOverlays(ordered, translations, romanizations);
        }

        SyncLevel sync = DetermineSyncLevel(ordered, source.Provider);
        long? inferredDuration = explicitDurationMs;
        if (!inferredDuration.HasValue || inferredDuration.Value <= 0)
        {
            long maxMs = 0;
            foreach (LyricLine line in ordered)
            {
                if (line.EndMs is > 0 && line.EndMs.Value > maxMs)
                {
                    maxMs = line.EndMs.Value;
                }
                else if (line.StartMs is > 0 && line.StartMs.Value > maxMs)
                {
                    maxMs = line.StartMs.Value;
                }
            }

            if (maxMs > 0)
            {
                inferredDuration = maxMs;
            }
        }

        return new LyricDocument(source, sync, inferredDuration, ordered);
    }

    public const long MaxSaneTimestampMs = 86_400_000_000L; // 1,000 days ceiling rejects malformed overflow tags

    public static long ApplyOffset(long rawTimestampMs, int offsetMs)
    {
        Int128 shifted = (Int128)rawTimestampMs - offsetMs;
        if (shifted <= 0) return 0L;
        return shifted >= MaxSaneTimestampMs ? MaxSaneTimestampMs : (long)shifted;
    }

    public static (long StartMs, long EndMs) ApplyOffsetRange(long rawStartMs, long rawEndMs, int offsetMs)
    {
        long start = ApplyOffset(rawStartMs, offsetMs);
        long end = Math.Max(start, ApplyOffset(rawEndMs, offsetMs));
        return (start, end);
    }

    public static bool TryApplyOffsetDuration(long rawStartMs, long rawDurationMs, int offsetMs, out long startMs, out long endMs)
    {
        if (rawStartMs < 0 || rawDurationMs < 0 || rawStartMs > MaxSaneTimestampMs || rawDurationMs > MaxSaneTimestampMs)
        {
            startMs = 0L;
            endMs = 0L;
            return false;
        }

        Int128 rawEnd = (Int128)rawStartMs + rawDurationMs;
        Int128 adjStart = (Int128)rawStartMs - offsetMs;
        Int128 adjEnd = rawEnd - offsetMs;

        startMs = adjStart <= 0 ? 0L : (adjStart >= MaxSaneTimestampMs ? MaxSaneTimestampMs : (long)adjStart);
        long clampedEnd = adjEnd <= 0 ? 0L : (adjEnd >= MaxSaneTimestampMs ? MaxSaneTimestampMs : (long)adjEnd);
        endMs = Math.Max(startMs, clampedEnd);
        return true;
    }

    public static List<TimedOverlayLine> ParseOverlayText(string? rawOverlay)
    {
        var result = new List<TimedOverlayLine>();
        if (string.IsNullOrWhiteSpace(rawOverlay))
        {
            return result;
        }

        // Decode XML QRC wrapper once if QQ roma/ts decrypted to <QrcInfos>...<Lyric_1 LyricContent="..."/>;
        // otherwise HTML-decode plain overlay text once (never double-decode).
        string unescaped = QrcParser.TryExtractQrcLyricContent(rawOverlay, out string? innerQrc) && !string.IsNullOrWhiteSpace(innerQrc)
            ? innerQrc!
            : UnescapeEntities(rawOverlay);

        string[] rawLines = unescaped.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        int offsetMs = ReadDocumentOffset(rawLines);
        foreach (string rawLine in rawLines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            // Skip JSON credit headers
            if (line.StartsWith('{') && line.EndsWith('}'))
            {
                continue;
            }

            // Format A: [startMs,durMs]text (QRC / YRC style overlay)
            var bracketPairMatch = MsBracketRegex().Match(line);
            if (bracketPairMatch.Success &&
                long.TryParse(bracketPairMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long startMs))
            {
                string body = line[bracketPairMatch.Length..];
                // Strip QRC "(start,dur)" or YRC "(start,dur,flag)" tags to recover pure text.
                body = YrcOrQrcWordTagRegex().Replace(body, string.Empty).Trim();
                if (IsMeaningfulOverlay(body))
                {
                    result.Add(new TimedOverlayLine(ApplyOffset(startMs, offsetMs), body));
                }

                continue;
            }

            // Format B: Standard LRC [mm:ss.xx][mm:ss.xxx]text
            var lrcMatches = LrcTimestampRegex().Matches(line);
            if (lrcMatches.Count > 0)
            {
                int textStart = 0;
                var timestamps = new List<long>(lrcMatches.Count);
                foreach (Match m in lrcMatches)
                {
                    if (m.Index == textStart && TryParseLrcTimestampMatch(m, out long ts))
                    {
                        timestamps.Add(ApplyOffset(ts, offsetMs));
                        textStart = m.Index + m.Length;
                    }
                    else
                    {
                        break;
                    }
                }

                if (timestamps.Count > 0)
                {
                    string body = line[textStart..].Trim();
                    if (IsMeaningfulOverlay(body))
                    {
                        foreach (long ts in timestamps)
                        {
                            result.Add(new TimedOverlayLine(ts, body));
                        }
                    }
                }
            }
        }

        result.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return result;
    }

    public static bool TryParseNeteaseCreditJsonLine(string line, out long timestampMs, out string text)
    {
        timestampMs = 0;
        text = string.Empty;

        string trimmed = line.Trim();
        if (trimmed.Length < 5 || trimmed[0] != '{' || trimmed[^1] != '}')
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("t", out JsonElement tElem) || !tElem.TryGetInt64(out timestampMs))
            {
                return false;
            }

            if (!root.TryGetProperty("c", out JsonElement cElem) || cElem.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var sb = new StringBuilder();
            foreach (JsonElement item in cElem.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("tx", out JsonElement txElem) &&
                    txElem.ValueKind == JsonValueKind.String)
                {
                    sb.Append(txElem.GetString());
                }
            }

            text = sb.ToString().Trim();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static int ReadDocumentOffset(string[] lines)
    {
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            if (TryParseOffsetTag(lines[i].Trim(), out int offset)) return offset;
        }

        return 0;
    }

    public static bool TryParseOffsetTag(string line, out int offsetMs)
    {
        offsetMs = 0;
        if (!line.StartsWith("[offset:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int close = line.IndexOf(']');
        if (close <= 8)
        {
            return false;
        }

        ReadOnlySpan<char> numSpan = line.AsSpan(8, close - 8).Trim();
        return int.TryParse(numSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out offsetMs);
    }

    public static bool TryParseLrcTimestamp(ReadOnlySpan<char> contentInsideBrackets, out long milliseconds)
    {
        milliseconds = 0;
        int colonIdx = contentInsideBrackets.IndexOf(':');
        if (colonIdx <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> minSpan = contentInsideBrackets[..colonIdx].Trim();
        if (!long.TryParse(minSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long minutes))
        {
            return false;
        }

        ReadOnlySpan<char> rest = contentInsideBrackets[(colonIdx + 1)..].Trim();
        // Support mm:ss.xx, mm:ss.xxx, mm:ss:xx, mm:ss
        int fracSep = rest.IndexOfAny('.', ':');
        if (fracSep < 0)
        {
            if (!long.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out long wholeSec))
            {
                return false;
            }

            milliseconds = (minutes * 60 + wholeSec) * 1000;
            return true;
        }

        ReadOnlySpan<char> secSpan = rest[..fracSep];
        ReadOnlySpan<char> fracSpan = rest[(fracSep + 1)..];
        if (!long.TryParse(secSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) ||
            fracSpan.IsEmpty || fracSpan.Length > 6 ||
            !long.TryParse(fracSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long frac))
        {
            return false;
        }

        long fracMs = fracSpan.Length switch
        {
            1 => frac * 100,
            2 => frac * 10,
            3 => frac,
            _ => (long)Math.Round(frac * Math.Pow(10, 3 - fracSpan.Length))
        };

        milliseconds = (minutes * 60 + seconds) * 1000 + fracMs;
        return true;
    }

    public static string UnescapeEntities(string text)
    {
        if (string.IsNullOrEmpty(text) || (!text.Contains('&') && !text.Contains("&#", StringComparison.Ordinal)))
        {
            return text;
        }

        return WebUtility.HtmlDecode(text);
    }

    private static List<LyricLine> MergeOverlays(
        List<LyricLine> mainLines,
        IReadOnlyList<TimedOverlayLine>? translations,
        IReadOnlyList<TimedOverlayLine>? romanizations)
    {
        var usedTranslations = new HashSet<int>();
        var usedRomanizations = new HashSet<int>();
        var updated = new List<LyricLine>(mainLines.Count);
        for (int i = 0; i < mainLines.Count; i++)
        {
            LyricLine line = mainLines[i];
            if (!line.StartMs.HasValue)
            {
                updated.Add(line);
                continue;
            }

            long start = line.StartMs.Value;
            long? nextStart = (i + 1 < mainLines.Count) ? mainLines[i + 1].StartMs : null;

            string? trans = line.Translation ?? FindBestOverlay(translations, usedTranslations, start, nextStart);
            string? roma = line.Romanization ?? FindBestOverlay(romanizations, usedRomanizations, start, nextStart);

            if (!string.Equals(trans, line.Translation, StringComparison.Ordinal) ||
                !string.Equals(roma, line.Romanization, StringComparison.Ordinal))
            {
                updated.Add(line with { Translation = trans, Romanization = roma });
            }
            else
            {
                updated.Add(line);
            }
        }

        return updated;
    }

    private static string? FindBestOverlay(IReadOnlyList<TimedOverlayLine>? overlays, HashSet<int> used, long lineStartMs, long? nextLineStartMs)
    {
        if (overlays is null || overlays.Count == 0)
        {
            return null;
        }

        const long maxToleranceMs = 550;
        int best = -1;
        long bestDiff = long.MaxValue;

        for (int i = 0; i < overlays.Count; i++)
        {
            if (used.Contains(i)) continue;
            TimedOverlayLine item = overlays[i];
            long diff = Math.Abs(item.StartMs - lineStartMs);
            if (diff <= maxToleranceMs && diff < bestDiff)
            {
                // Avoid stealing an overlay that clearly belongs to the next line when two lines are very close.
                if (nextLineStartMs.HasValue &&
                    Math.Abs(item.StartMs - nextLineStartMs.Value) < diff)
                {
                    continue;
                }

                bestDiff = diff;
                best = i;
                if (diff == 0)
                {
                    break;
                }
            }
        }

        if (best < 0) return null;
        used.Add(best);
        return overlays[best].Text;
    }

    [GeneratedRegex(@"^(?:[词詞曲]\s*[:：]|混音|[录錄]音|吉他|[贝貝]斯|弦[乐樂]|[艺藝][术術][总總][监監]|和音|黑管|[长長]笛)")]
    private static partial Regex AdditionalCreditRegex();

    internal static bool IsTimedVocal(LyricLine line, LyricProvider provider, bool leading)
    {
        if (line.StartMs is null || line.IsBackgroundVocal || string.IsNullOrWhiteSpace(line.Text)) return false;
        string text = line.Text.Trim();
        if (TrackMatcher.IsCreditOnlyLine(text) || AdditionalCreditRegex().IsMatch(text)) return false;

        // Kugou/QQ often encode the artist and title as a timed, even syllabified, first line.
        return !leading || provider is not (LyricProvider.Kugou or LyricProvider.QQMusic) ||
               !(text.Contains(" - ", StringComparison.Ordinal) || text.Contains(" – ", StringComparison.Ordinal));
    }

    private static SyncLevel DetermineSyncLevel(List<LyricLine> lines, LyricProvider provider)
    {
        if (lines.Count == 0)
        {
            return SyncLevel.Plain;
        }

        // Instrumental heuristic: 1-3 lines containing canonical instrumental markers.
        if (lines.Count <= 3 && lines.All(l => IsInstrumentalMarker(l.Text) || IsCreditHeader(l.Text)))
        {
            if (lines.Any(l => IsInstrumentalMarker(l.Text)))
            {
                return SyncLevel.Instrumental;
            }
        }

        int vocalLines = 0, syllableLines = 0, maxSyllables = 0;
        foreach (LyricLine line in lines)
        {
            if (!IsTimedVocal(line, provider, vocalLines == 0)) continue;
            vocalLines++;
            if (line.Syllables.Count > 0) syllableLines++;
            maxSyllables = Math.Max(maxSyllables, line.Syllables.Count);
        }

        // Preserve short mixed Enhanced LRC samples with a fully timed phrase and repeated refrain.
        if (syllableLines > 0 && (syllableLines * 3 >= vocalLines || (vocalLines <= 4 && maxSyllables >= 3)))
        {
            return SyncLevel.SyllableSynced;
        }

        if (lines.Any(l => l.StartMs.HasValue))
        {
            return SyncLevel.LineSynced;
        }

        return SyncLevel.Plain;
    }

    private static bool IsInstrumentalMarker(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("纯音乐", StringComparison.Ordinal) ||
               text.Contains("純音樂", StringComparison.Ordinal) ||
               text.Contains("没有填词", StringComparison.Ordinal) ||
               text.Contains("沒有填詞", StringComparison.Ordinal) ||
               text.Equals("Instrumental", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("[Instrumental]", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCreditHeader(string text)
    {
        return text.StartsWith("作词", StringComparison.Ordinal) ||
               text.StartsWith("作曲", StringComparison.Ordinal) ||
               text.StartsWith("编曲", StringComparison.Ordinal);
    }

    private static bool IsMeaningfulOverlay(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text is not "//" and not "/" and not "null";
    }

    private static bool TryParseLrcTimestampMatch(Match match, out long ms)
    {
        ReadOnlySpan<char> inner = match.Value.AsSpan(1, match.Value.Length - 2);
        return TryParseLrcTimestamp(inner, out ms);
    }

    [GeneratedRegex(@"^\[(\d+),(\d+)\]")]
    private static partial Regex MsBracketRegex();

    [GeneratedRegex(@"\(\d+,\d+(?:,\d+)?\)")]
    private static partial Regex YrcOrQrcWordTagRegex();

    [GeneratedRegex(@"\[\d{1,3}:\d{1,2}(?:[.:]\d{1,6})?\]")]
    private static partial Regex LrcTimestampRegex();
}
