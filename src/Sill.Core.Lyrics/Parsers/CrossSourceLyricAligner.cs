#nullable enable
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sill.Contracts;
using Sill.Core.Lyrics.Normalization;

namespace Sill.Core.Lyrics.Parsers;

public sealed record LyricAlignmentResult(
    bool Accepted,
    LyricDocument? AlignedDocument,
    int ShiftMs,
    int MatchedLineCount,
    double CoverageRatio,
    double MadMs,
    double P90ResidualMs,
    double DriftMs,
    string? RejectReason);

/// <summary>Fits only a constant offset. Never stretches a different recording to fit.</summary>
public static class CrossSourceLyricAligner
{
    public const int AlignmentAlgorithmVersion = 1;
    private const int MaxShiftMs = 8_000;
    private const double MinSimilarity = 0.72;

    public static string ComputeContentHash(LyricDocument document) =>
        HashJson(JsonSerializer.Serialize(document, JsonSerializerOptions.Web));

    internal static string HashJson(string json) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)).AsSpan(0, 16));

    public static LyricAlignmentResult TryAlign(LyricDocument nativeReference, LyricDocument foreignCandidate)
    {
        ArgumentNullException.ThrowIfNull(nativeReference);
        ArgumentNullException.ThrowIfNull(foreignCandidate);
        var native = Extract(nativeReference);
        var foreign = Extract(foreignCandidate);
        int shorter = Math.Min(native.Count, foreign.Count);
        // Bound quadratic work on untrusted provider payloads. Never align a truncated prefix.
        if ((long)native.Count * foreign.Count > 1_000_000)
            return new(false, null, 0, 0, 0, 0, 0, 0, "TooManyLines");

        var pairs = Match(native, foreign);
        int count = pairs.Count;
        double coverage = shorter == 0 ? 0 : (double)count / shorter;
        double span = native.Count == 0 ? 0 : (double)native[^1].Time - native[0].Time;
        double matchedSpan = count == 0 ? 0 : (double)native[pairs[^1].Native].Time - native[pairs[0].Native].Time;
        double[] deltas = pairs.Select(p => (double)foreign[p.Foreign].Time - native[p.Native].Time).ToArray();
        double delta = Median(deltas);
        double[] residuals = deltas.Select(d => Math.Abs(d - delta)).Order().ToArray();
        double mad = Median(residuals);
        double p90 = count == 0 ? 0 : residuals[(int)Math.Ceiling(count * 0.9) - 1];
        int half = count / 2;
        double drift = Math.Abs(Median(deltas[..half]) - Median(deltas[^half..]));
        int shift = (int)Math.Clamp(-Math.Round(delta), int.MinValue, int.MaxValue);

        string? reason = null;
        if (shorter < 4)
            reason = "InsufficientLines";
        else if (count < (shorter <= 7 ? 4 : 6) || coverage < (shorter <= 7 ? 0.75 : 0.60))
            reason = "LowCoverage";
        else if ((span > 0 && matchedSpan / span < 0.55) ||
                 // A long missing opening verse can still have 100% coverage of the shorter file.
                 Math.Abs(pairs[0].Native - pairs[0].Foreign) >= 5)
            reason = "LowCoverage";
        else if (Math.Abs(delta) > MaxShiftMs)
            reason = "ShiftOutOfRange";
        else if (drift > 280)
            reason = "ProgressiveDrift";
        else if (mad > 180)
            reason = "HighMad";
        else if (p90 > 450)
            reason = "HighP90";

        LyricDocument? aligned = null;
        if (reason is null)
        {
            LyricLine[] lines = foreignCandidate.Lines.Select(line => Shift(line, shift)).ToArray();
            foreach (var pair in pairs)
            {
                int index = foreign[pair.Foreign].Index;
                LyricLine line = lines[index];
                LyricLine reference = nativeReference.Lines[native[pair.Native].Index];
                if (Math.Abs(line.StartMs!.Value - reference.StartMs!.Value) <= 450)
                {
                    lines[index] = line with
                    {
                        Translation = string.IsNullOrWhiteSpace(line.Translation) ? reference.Translation : line.Translation,
                        Romanization = string.IsNullOrWhiteSpace(line.Romanization) ? reference.Romanization : line.Romanization
                    };
                }
            }
            aligned = foreignCandidate with { Lines = lines };
        }
        return new(reason is null, aligned, shift, count, coverage, mad, p90, drift, reason);
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        double[] sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private readonly record struct Vocal(int Index, long Time, string Text);

    private static List<Vocal> Extract(LyricDocument document)
    {
        var result = new List<Vocal>();
        for (int i = 0; i < document.Lines.Count; i++)
        {
            LyricLine line = document.Lines[i];
            if (!LyricAligner.IsTimedVocal(line, document.Source.Provider, result.Count == 0)) continue;
            string folded = ChineseTextConverter.FoldForMatch(line.Text);
            string text = string.Concat(folded.Where(char.IsLetterOrDigit));
            if (text.Length != 0) result.Add(new Vocal(i, line.StartMs!.Value, text));
        }
        return result;
    }

    // Exact text votes for an approximate offset. This is only a tie-breaker, not a time gate:
    // include outliers in the fit so changed tempos and cuts are visible to the residual tests.
    private static int EstimateOffset(List<Vocal> native, List<Vocal> foreign)
    {
        var votes = new Dictionary<int, int>();
        foreach (Vocal a in native)
        foreach (Vocal b in foreign)
        {
            double delta = (double)b.Time - a.Time;
            if (Math.Abs(delta) > MaxShiftMs || a.Text != b.Text) continue;
            int bucket = (int)Math.Round(delta / 250) * 250;
            votes[bucket] = votes.GetValueOrDefault(bucket) + 1;
        }
        return votes.OrderByDescending(v => v.Value).ThenBy(v => Math.Abs(v.Key)).FirstOrDefault().Key;
    }

    private enum Step : byte { SkipNative, SkipForeign, Pair }

    private static List<(int Native, int Foreign)> Match(List<Vocal> native, List<Vocal> foreign)
    {
        var pairs = new List<(int Native, int Foreign)>();
        if (native.Count == 0 || foreign.Count == 0) return pairs;
        int estimate = EstimateOffset(native, foreign);
        var path = new Step[native.Count, foreign.Count];
        // Lexicographic LCS: maximize the number of ordered pairs, then their combined quality.
        var row = new (int Count, double Quality)[foreign.Count + 1];
        for (int i = 0; i < native.Count; i++)
        {
            var diagonal = row[0];
            for (int j = 0; j < foreign.Count; j++)
            {
                var above = row[j + 1];
                var best = above;
                if (row[j].CompareTo(best) > 0)
                {
                    best = row[j];
                    path[i, j] = Step.SkipForeign;
                }
                double similarity = Similarity(native[i].Text, foreign[j].Text);
                if (similarity >= MinSimilarity)
                {
                    double error = Math.Abs((double)foreign[j].Time - native[i].Time - estimate);
                    double quality = similarity + (similarity == 1 ? 0.25 : 0) + 0.25 / (1 + error / 450);
                    var match = (diagonal.Count + 1, diagonal.Quality + quality);
                    if (match.CompareTo(best) > 0)
                    {
                        best = match;
                        path[i, j] = Step.Pair;
                    }
                }
                diagonal = above;
                row[j + 1] = best;
            }
        }

        for (int i = native.Count - 1, j = foreign.Count - 1; i >= 0 && j >= 0;)
        {
            switch (path[i, j])
            {
                case Step.Pair: pairs.Add((i--, j--)); break;
                case Step.SkipNative: i--; break;
                case Step.SkipForeign: j--; break;
            }
        }
        pairs.Reverse();
        return pairs;
    }

    // Normalized edit similarity with an early cutoff. Very long lines require exact equality.
    private static double Similarity(string a, string b)
    {
        if (a == b) return 1;
        int length = Math.Max(a.Length, b.Length);
        int limit = (int)(length * (1 - MinSimilarity));
        if (length > 256 || Math.Abs(a.Length - b.Length) > limit || limit == 0) return 0;
        Span<int> row = stackalloc int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) row[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = row[0];
            int min = row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int above = row[j];
                row[j] = Math.Min(1 + Math.Min(above, row[j - 1]), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                min = Math.Min(min, row[j]);
                diagonal = above;
            }
            if (min > limit) return 0;
        }
        return 1 - (double)row[^1] / length;
    }

    private static LyricLine Shift(LyricLine line, int shift)
    {
        long? start = line.StartMs is long s ? LyricAligner.ApplyOffset(s, -shift) : null;
        long? end = line.EndMs is long e ? Math.Max(start ?? 0, LyricAligner.ApplyOffset(e, -shift)) : null;
        var words = new LyricSyllable[line.Syllables.Count];
        for (int i = 0; i < words.Length; i++)
        {
            LyricSyllable word = line.Syllables[i];
            var (from, to) = LyricAligner.ApplyOffsetRange(word.StartMs, word.EndMs, -shift);
            if (i > 0)
            {
                from = Math.Max(from, words[i - 1].StartMs);
                to = Math.Max(to, words[i - 1].EndMs);
            }
            words[i] = word with { StartMs = from, EndMs = to };
        }
        return line with { StartMs = start, EndMs = end, Syllables = words };
    }
}
