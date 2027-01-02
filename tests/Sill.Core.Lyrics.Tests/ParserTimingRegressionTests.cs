using Sill.Contracts;
using Sill.Core.Lyrics.Parsers;
using Xunit;

namespace Sill.Core.Lyrics.Tests;

public sealed class ParserTimingRegressionTests
{
    [Fact]
    public void TrailingOffsetAppliesToAllKrcAndQrcLinesWordsAndBothOverlayFormats()
    {
        var krc = KrcParser.Parse("[offset:5]\n[1000,500]<0,500,0>A\n[2000,500]<0,500,0>B\n[offset:125]", AlignmentFixtures.Foreign);
        var qrc = QrcParser.Parse("[1000,500]A(1000,500)\n[2000,500]B(2000,500)\n[offset:125]", new(LyricProvider.QQMusic, "x"),
            "[00:02.000]translated\n[offset:1125]", "[3000,500]roma(3000,500)\n[offset:1125]");
        foreach (var doc in new[] { krc, qrc })
        {
            Assert.NotNull(doc);
            Assert.Equal(875, doc.Lines[0].StartMs);
            Assert.Equal(1375, doc.Lines[0].EndMs);
            Assert.Equal(875, doc.Lines[0].Syllables[0].StartMs);
            Assert.Equal(1375, doc.Lines[0].Syllables[0].EndMs);
            Assert.Equal(1875, doc.Lines[1].StartMs);
            Assert.Equal(2375, doc.Lines[1].Syllables[0].EndMs);
        }
        Assert.Equal("translated", qrc!.Lines[0].Translation);
        Assert.Equal("roma", qrc.Lines[1].Romanization);
    }

    [Fact]
    public void MultipleEnhancedLrcOccurrences_TranslateInlineTimesBeforeOffsetAndClamping()
    {
        var doc = LrcParser.Parse("[00:10.00][00:40.00]<00:10.00>A <00:11.00>B<00:11.50>\n[offset:10500]", AlignmentFixtures.Native)!;
        Assert.Equal(0, doc.Lines[0].StartMs);
        Assert.Equal(500, doc.Lines[0].Syllables[1].StartMs);
        Assert.Equal(29_500, doc.Lines[1].StartMs);
        Assert.Equal(29_500, doc.Lines[1].Syllables[0].StartMs);
        Assert.Equal(30_500, doc.Lines[1].Syllables[1].StartMs);
        Assert.Equal(31_000, doc.Lines[1].Syllables[1].EndMs);
        Assert.Equal(31_000, doc.Lines[1].EndMs);
    }

    [Fact]
    public void NearbyLines_CannotReuseTranslationOrRomanization()
    {
        var doc = LrcParser.Parse("[00:01.00]A\n[00:01.20]B\n[00:01.40]C", AlignmentFixtures.Native,
            "[00:01.00]translation", "[00:01.16]roma")!;
        Assert.Equal("translation", doc.Lines[0].Translation);
        Assert.Null(doc.Lines[0].Romanization);
        Assert.Null(doc.Lines[1].Translation);
        Assert.Equal("roma", doc.Lines[1].Romanization);
        Assert.Null(doc.Lines[2].Translation);
        Assert.Null(doc.Lines[2].Romanization);
    }

    [Theory]
    [InlineData("<00:01.00>作曲：A")]
    [InlineData("<00:01.00>mix")]
    [InlineData("<00:01.00>吉他：<00:01.10>A")]
    public void StrayOrCreditWordTiming_DoesNotUpgradeLineLyrics(string first)
    {
        var doc = LrcParser.Parse($"[00:01.00]{first}\n[00:03.00]B\n[00:04.00]C\n[00:05.00]D\n[00:06.00]E", AlignmentFixtures.Native)!;
        Assert.Equal(SyncLevel.LineSynced, doc.Sync);
        Assert.NotEmpty(doc.Lines[0].Syllables);
    }
}
