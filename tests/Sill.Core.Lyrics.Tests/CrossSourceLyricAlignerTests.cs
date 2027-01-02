using Sill.Contracts;
using Sill.Core.Lyrics.Parsers;
using Xunit;

namespace Sill.Core.Lyrics.Tests;

internal static class AlignmentFixtures
{
    internal static readonly SourceRef Native = new(LyricProvider.NetEase, "123");
    internal static readonly SourceRef Foreign = new(LyricProvider.Kugou, "456:entry");
    internal static readonly string[] Texts = ["山麓", "銀河", "アオイ", "蜂蜜", "南岸", "あした", "树梢", "木门", "north", "ABC", "星图", "寝室"];

    internal static LyricDocument Document(SourceRef source, int delta = 0, bool words = false, int count = 12)
    {
        var lines = Enumerable.Range(0, count).Select(i =>
        {
            long start = 10_000 + i * 5_000 + delta;
            string text = Texts[i];
            return new LyricLine(text, start, start + 900,
                words ? [new(0, 1, start, start + 300), new(1, text.Length - 1, start + 300, start + 900)] : [],
                Translation: words ? null : $"trans{i}", Romanization: words ? null : $"roma{i}");
        }).ToArray();
        return new(source, words ? SyncLevel.SyllableSynced : SyncLevel.LineSynced, 180_000, lines);
    }
}

public sealed class CrossSourceLyricAlignerTests
{
    private static readonly LyricDocument Native = AlignmentFixtures.Document(AlignmentFixtures.Native);
    private static LyricDocument Foreign(int delta = 0) => AlignmentFixtures.Document(AlignmentFixtures.Foreign, delta, words: true);

    [Theory]
    [InlineData(1430)]
    [InlineData(520)]
    [InlineData(-600)]
    [InlineData(8000)]
    [InlineData(-8000)]
    public void ConstantShift_MovesEveryBoundWithoutMutatingOriginal(int delta)
    {
        var foreign = Foreign(delta);
        var before = CrossSourceLyricAligner.ComputeContentHash(foreign);
        var result = CrossSourceLyricAligner.TryAlign(Native, foreign);
        Assert.True(result.Accepted, result.RejectReason);
        Assert.Equal(-delta, result.ShiftMs);
        Assert.Equal(12, result.MatchedLineCount);
        Assert.Equal(1, result.CoverageRatio);
        Assert.Equal(0, result.MadMs);
        Assert.Equal(0, result.P90ResidualMs);
        Assert.Equal(0, result.DriftMs);
        Assert.Equal(before, CrossSourceLyricAligner.ComputeContentHash(foreign));
        Assert.NotEqual(before, CrossSourceLyricAligner.ComputeContentHash(result.AlignedDocument!));
        Assert.Equal(foreign.Source, result.AlignedDocument!.Source);
        for (int i = 0; i < Native.Lines.Count; i++)
        {
            LyricLine line = result.AlignedDocument.Lines[i];
            LyricLine reference = Native.Lines[i];
            Assert.Equal(reference.StartMs, line.StartMs);
            Assert.Equal(reference.EndMs, line.EndMs);
            Assert.Equal(reference.Translation, line.Translation);
            Assert.Equal(reference.Romanization, line.Romanization);
            Assert.Equal(reference.StartMs, line.Syllables[0].StartMs);
            Assert.Equal(reference.StartMs + 300, line.Syllables[0].EndMs);
            Assert.Equal(reference.StartMs + 300, line.Syllables[1].StartMs);
            Assert.Equal(reference.EndMs, line.Syllables[1].EndMs);
        }
    }

    [Fact]
    public void MissingOpeningVerse_RejectsEvenWhenShorterFileHasFullLineCoverage()
    {
        var foreign = Foreign(-3160);
        var result = CrossSourceLyricAligner.TryAlign(Native, foreign with { Lines = foreign.Lines.Skip(5).ToArray() });
        Assert.False(result.Accepted);
        Assert.Null(result.AlignedDocument);
        Assert.Equal("LowCoverage", result.RejectReason);
        Assert.Equal(7, result.MatchedLineCount);
        Assert.Equal(1, result.CoverageRatio);
    }

    [Fact]
    public void ExactTemporalSpanThreshold_IsInclusive()
    {
        // Matched lines cover 55 seconds of the native 100-second vocal span.
        var native = Native with { Lines = [.. Native.Lines, new("extra", 110_000, 111_000, [])] };
        Assert.True(CrossSourceLyricAligner.TryAlign(native, Foreign()).Accepted);
    }

    [Fact]
    public void PartialExcerpt_RejectsShortTemporalSpan()
    {
        var foreign = Foreign();
        var result = CrossSourceLyricAligner.TryAlign(Native, foreign with { Lines = foreign.Lines.Skip(2).Take(6).ToArray() });
        Assert.Equal("LowCoverage", result.RejectReason);
        Assert.Equal(6, result.MatchedLineCount);
    }

    [Theory]
    [InlineData("ProgressiveDrift", 0, 50, 100, 150, 200, 250, 300, 350, 400, 450, 500, 550)]
    [InlineData("HighMad", 200, -200, 200, -200, 200, -200, 200, -200, 200, -200, 200, -200)]
    [InlineData("HighP90", 0, 0, 451, 0, 0, 0, 0, 0, 451, 0, 0, 0)]
    [InlineData("ShiftOutOfRange", 8001, 8001, 8001, 8001, 8001, 8001, 8001, 8001, 8001, 8001, 8001, 8001)]
    public void TimingGatesAreIndependent(string reason, params int[] deltas)
    {
        var foreign = Foreign();
        var lines = foreign.Lines.Select((l, i) => l with { StartMs = l.StartMs + deltas[i] }).ToArray();
        var result = CrossSourceLyricAligner.TryAlign(Native, foreign with { Lines = lines });
        Assert.Equal(reason, result.RejectReason);
        Assert.Null(result.AlignedDocument);
        Assert.False(result.Accepted);
        if (reason == "ProgressiveDrift") Assert.Equal(300, result.DriftMs);
    }

    [Theory]
    [InlineData(3, 3, false)]
    [InlineData(4, 4, true)]
    [InlineData(5, 4, true)]
    [InlineData(6, 4, false)]
    [InlineData(7, 5, false)]
    [InlineData(8, 5, false)]
    [InlineData(10, 6, true)]
    [InlineData(11, 6, false)]
    public void ShortAndNormalCoverageGates(int count, int matching, bool accepted)
    {
        var native = AlignmentFixtures.Document(AlignmentFixtures.Native, count: count);
        var foreign = AlignmentFixtures.Document(AlignmentFixtures.Foreign, words: true, count: count);
        var lines = foreign.Lines.Select((line, i) => i >= matching - 1 && i != count - 1 ? line with { Text = "xxx" } : line).ToArray();
        var result = CrossSourceLyricAligner.TryAlign(native, foreign with { Lines = lines });
        Assert.Equal(matching, result.MatchedLineCount);
        Assert.Equal(accepted, result.Accepted);
    }

    [Fact]
    public void IgnoreCreditsBackgroundAndProviderHeader_ClampTheirTimestamps_AndFoldVocalText()
    {
        var foreign = Foreign(1430);
        string[] credits = ["Song - Artist", "词：A", "曲：B", "混音：C", "录音：D", "吉他：E", "贝斯：F", "弦乐：G",
            "艺术总监：H", "和音：I", "黑管：J", "长笛：K", "作词：L", "  "];
        var headers = credits.Select((t, i) => new LyricLine(t, i * 10, i * 10 + 5, [new(0, 1, 10, 20)]));
        var background = new LyricLine("山麓", 1500, 1700, [], IsBackgroundVocal: true);
        var vocals = foreign.Lines.ToArray();
        vocals[1] = vocals[1] with { Text = "【银， 河】", Translation = "keep" };
        vocals[2] = vocals[2] with { Text = "アオイ！" };
        vocals[8] = vocals[8] with { Text = "NORTx" };
        var result = CrossSourceLyricAligner.TryAlign(Native, foreign with { Lines = [.. headers, background, .. vocals] });
        Assert.True(result.Accepted);
        Assert.Equal(12, result.MatchedLineCount);
        Assert.Equal(-1430, result.ShiftMs);
        var lines = result.AlignedDocument!.Lines;
        Assert.Equal(0, lines[0].StartMs);
        Assert.Equal(0, lines[0].EndMs);
        Assert.Equal(0, lines[0].Syllables[0].StartMs);
        Assert.Equal(0, lines[0].Syllables[0].EndMs);
        Assert.Equal(70, lines[credits.Length].StartMs);
        Assert.Equal("keep", lines[credits.Length + 2].Translation);
    }

    [Fact]
    public void RepeatedChorus_PrefersConsistentOffsetOverEarlierIdenticalText()
    {
        var foreign = Foreign(520);
        var extra = foreign.Lines[4] with { StartMs = 26_000, EndMs = 27_000 };
        var lines = foreign.Lines.ToList();
        lines.Insert(4, extra);
        var result = CrossSourceLyricAligner.TryAlign(Native, foreign with { Lines = lines });
        Assert.True(result.Accepted);
        Assert.Equal(12, result.MatchedLineCount);
        Assert.Null(result.AlignedDocument!.Lines[4].Translation);
        Assert.Equal("trans4", result.AlignedDocument.Lines[5].Translation);
    }
}
