#nullable enable
using System;
using Sill.Contracts;
using Sill.Core.Lyrics.Matching;
using Sill.Core.Lyrics.Normalization;
using Xunit;

namespace Sill.Core.Lyrics.Tests;

public sealed class ChineseAndMatcherTests
{
    [Fact]
    public void LCMapStringEx_ConvertsTraditionalToSimplifiedWhilePreservingLatinCase()
    {
        string converted = ChineseTextConverter.ToSimplifiedChinese("落日飛車 Sunset Rollercoaster - 浪漫血液 (Live in 臺北)");
        Assert.Equal("落日飞车 Sunset Rollercoaster - 浪漫血液 (Live in 台北)", converted);

        string foldedA = ChineseTextConverter.FoldForMatch("Ｌａｕｆｅｙ & 陳奕迅 - 夢燈籠");
        string foldedB = ChineseTextConverter.FoldForMatch("laufey & 陈奕迅 - 梦灯笼");
        Assert.Equal(foldedB, foldedA);
    }

    [Fact]
    public void ConvertDocumentToSimplified_PreservesEverySyllableSliceInvariant()
    {
        const string rawText = "風吹過萬里長城";
        var syllables = new[]
        {
            new LyricSyllable(0, 1, 1000, 1300),
            new LyricSyllable(1, 2, 1300, 1800),
            new LyricSyllable(3, 4, 1800, 2600)
        };

        var original = new LyricDocument(
            new SourceRef(LyricProvider.QQMusic, "1"),
            SyncLevel.SyllableSynced,
            2600,
            new[]
            {
                new LyricLine(
                    Text: rawText,
                    StartMs: 1000,
                    EndMs: 2600,
                    Syllables: syllables,
                    Translation: "微風輕拂",
                    Romanization: "feng chui guo")
            });

        LyricDocument simplified = ChineseTextConverter.ConvertDocumentToSimplified(original);
        LyricLine line = simplified.Lines[0];

        Assert.Equal("风吹过万里长城", line.Text);
        Assert.Equal("微风轻拂", line.Translation);
        Assert.Equal("feng chui guo", line.Romanization);
        Assert.Equal("风", line.Text.Substring(line.Syllables[0].StartIndex, line.Syllables[0].Length));
        Assert.Equal("吹过", line.Text.Substring(line.Syllables[1].StartIndex, line.Syllables[1].Length));
        Assert.Equal("万里长城", line.Text.Substring(line.Syllables[2].StartIndex, line.Syllables[2].Length));
    }

    [Fact]
    public void DurationLessNetEaseMatcher_UsesExact065Title035ArtistWeightsAndPenalizesEditions()
    {
        // Stock cloudmusic.exe v3.1.43 omits Album ("") and DurationMs (null)
        var stockNetEaseTrack = new TrackMetadata(
            Key: new TrackKey("cloudmusic|晴天|周杰伦"),
            Title: "晴天",
            Artists: new[] { "周杰伦" },
            Album: string.Empty,
            DurationMs: null);

        // 1. Studio Traditional Chinese candidate -> 1.00 exact score (0.65 * 1.0 + 0.35 * 1.0)
        var studioEval = TrackMatcher.Evaluate(
            stockNetEaseTrack,
            candidateTitle: "晴天",
            candidateArtist: "周杰倫",
            candidateAlbum: "葉惠美",
            candidateDurationMs: 269_000);

        Assert.Equal(1.00, studioEval.Score, precision: 4);
        Assert.Equal(string.Empty, studioEval.EditionTag);

        // 2. Verify exact 0.65 / 0.35 weight split when title matches 1.0 and artist is completely different (0.0)
        var wrongArtistEval = TrackMatcher.Evaluate(
            stockNetEaseTrack,
            candidateTitle: "晴天",
            candidateArtist: "CompletelyDifferentArtist",
            candidateAlbum: "Other",
            candidateDurationMs: 250_000);

        Assert.Equal(0.65, wrongArtistEval.Score, precision: 2);

        // 3. Unrequested Live / 伴奏 / DJ / Instrumental editions are tagged and decisively penalized
        var liveEval = TrackMatcher.Evaluate(stockNetEaseTrack, "晴天 (Live)", "周杰伦", "演唱会", 280_000);
        var instEval = TrackMatcher.Evaluate(stockNetEaseTrack, "晴天 (伴奏)", "周杰伦", "叶惠美", 269_000);
        var djEval = TrackMatcher.Evaluate(stockNetEaseTrack, "晴天 (DJ版)", "周杰伦", "", 190_000);
        var engInstEval = TrackMatcher.Evaluate(stockNetEaseTrack, "晴天 (Instrumental)", "周杰伦", "", 269_000);

        Assert.Equal("Live", liveEval.EditionTag);
        Assert.Equal("Instrumental", instEval.EditionTag);
        Assert.Equal("DJ", djEval.EditionTag);
        Assert.Equal("Instrumental", engInstEval.EditionTag);

        Assert.True(liveEval.Score < 0.78, $"Expected Live score < 0.78, got {liveEval.Score}");
        Assert.True(instEval.Score < 0.60, $"Expected 伴奏 score < 0.60, got {instEval.Score}");
        Assert.True(djEval.Score < 0.72, $"Expected DJ score < 0.72, got {djEval.Score}");
        Assert.True(engInstEval.Score < 0.60, $"Expected Instrumental score < 0.60, got {engInstEval.Score}");
    }

    [Fact]
    public void RequestedLiveTrack_PrefersLiveEditionWithoutPenalty()
    {
        var liveTrack = new TrackMetadata(
            Key: new TrackKey("live-1"),
            Title: "浪漫血液 (Live)",
            Artists: new[] { "落日飞车" },
            Album: string.Empty,
            DurationMs: null);

        var liveCandidate = TrackMatcher.Evaluate(liveTrack, "浪漫血液 (Live)", "落日飛車", "", 310_000);
        var studioCandidate = TrackMatcher.Evaluate(liveTrack, "浪漫血液", "落日飛車", "", 275_000);

        Assert.Equal(1.00, liveCandidate.Score, precision: 4);
        Assert.True(liveCandidate.Score > studioCandidate.Score);
    }
}
