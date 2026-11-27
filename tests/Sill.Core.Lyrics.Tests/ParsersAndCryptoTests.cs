#nullable enable
using System;
using System.Text;
using Sill.Contracts;
using Sill.Core.Lyrics.Crypto;
using Sill.Core.Lyrics.Parsers;
using Xunit;

namespace Sill.Core.Lyrics.Tests;

public sealed class ParsersAndCryptoTests
{
    [Fact]
    public void YrcParser_ParsesSyllablesCreditsTranslationAndRomanization()
    {
        const string yrc = """
            {"t":-1000,"c":[{"tx":"Ignored negative header"}]}
            {"t":0,"c":[{"tx":"作词: "},{"tx":"椎名林檎"}]}
            [12000,1800](12000,500,0)君(12500,400,0)の(12900,900,0)声 (Yeah)
            [15000,1200](15000,600,0)夜(15600,600,0)明け
            """;

        const string tlyric = """
            [00:12.000]你的声音 (Yeah)
            [00:15.000]黎明破晓
            """;

        const string romalrc = """
            [00:12.000]kimi no koe
            [00:15.000]yoake
            """;

        var source = new SourceRef(LyricProvider.NetEase, "10001");
        LyricDocument? doc = YrcParser.Parse(yrc, source, tlyric, romalrc);

        Assert.NotNull(doc);
        Assert.Equal(SyncLevel.SyllableSynced, doc!.Sync);
        Assert.Equal(16_200, doc.InferredDurationMs);
        Assert.Equal(3, doc.Lines.Count);

        Assert.Equal("作词: 椎名林檎", doc.Lines[0].Text);
        Assert.Equal(0, doc.Lines[0].StartMs);
        Assert.Empty(doc.Lines[0].Syllables);

        LyricLine line1 = doc.Lines[1];
        Assert.Equal("君の声 (Yeah)", line1.Text);
        Assert.Equal(12_000, line1.StartMs);
        Assert.Equal(13_800, line1.EndMs);
        Assert.Equal("你的声音 (Yeah)", line1.Translation);
        Assert.Equal("kimi no koe", line1.Romanization);
        Assert.Equal(3, line1.Syllables.Count);
        Assert.Equal("君", line1.Text.Substring(line1.Syllables[0].StartIndex, line1.Syllables[0].Length));
        Assert.Equal("の", line1.Text.Substring(line1.Syllables[1].StartIndex, line1.Syllables[1].Length));
        Assert.Equal("声 (Yeah)", line1.Text.Substring(line1.Syllables[2].StartIndex, line1.Syllables[2].Length));
        Assert.Equal(12_900, line1.Syllables[2].StartMs);
        Assert.Equal(13_800, line1.Syllables[2].EndMs);
    }

    [Fact]
    public void QrcParser_Decrypts3DesZlibEnvelopeWithUnescapedEntitiesAndRoma()
    {
        const string innerQrcXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <QrcInfos>
              <LyricInfo LyricCount="1">
                <Lyric_1 LyricType="1" LyricContent="[ti:夜曲]
            [offset:0]
            [10000,1500]Rock & "Roll" (10000,800)夜曲(10800,700)
            [12000,1000]为你弹奏(12000,500)肖邦(12500,500)"/>
              </LyricInfo>
            </QrcInfos>
            """;

        const string innerRomaXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <QrcInfos>
              <LyricInfo LyricCount="1">
                <Lyric_1 LyricType="1" LyricContent="[10000,1500]rock(10000,800) ye qu(10800,700)
            [12000,1000]wei ni tan zou(12000,500) xiao bang(12500,500)"/>
              </LyricInfo>
            </QrcInfos>
            """;

        string encryptedMainHex = QrcDecrypter.EncryptToHex(innerQrcXml);
        string encryptedRomaHex = QrcDecrypter.EncryptToHex(innerRomaXml);
        const string plainTransLrc = "[00:10.00]摇滚夜曲\n[00:12.00]Chopin Nocturne";

        string qqDownloadXml = $"""
            <qqlyric>
              <content type="lyric"><![CDATA[{encryptedMainHex}]]></content>
              <contentts type="ts"><![CDATA[{plainTransLrc}]]></contentts>
              <contentroma type="roma"><![CDATA[{encryptedRomaHex}]]></contentroma>
            </qqlyric>
            """;

        var source = new SourceRef(LyricProvider.QQMusic, "001abc:998877");
        LyricDocument? doc = QrcParser.Parse(qqDownloadXml, source);

        Assert.NotNull(doc);
        Assert.Equal(SyncLevel.SyllableSynced, doc!.Sync);
        Assert.Equal(2, doc.Lines.Count);

        LyricLine first = doc.Lines[0];
        Assert.Equal("Rock & \"Roll\" 夜曲", first.Text);
        Assert.Equal("摇滚夜曲", first.Translation);
        Assert.Equal("rock ye qu", first.Romanization);
        Assert.Equal(2, first.Syllables.Count);
        Assert.Equal("Rock & \"Roll\" ", first.Text.Substring(first.Syllables[0].StartIndex, first.Syllables[0].Length));
        Assert.Equal("夜曲", first.Text.Substring(first.Syllables[1].StartIndex, first.Syllables[1].Length));

        // Verify local binary .qrc with "[offset:0]\n" prefix also decrypts cleanly
        byte[] cipherBytes = Convert.FromHexString(encryptedMainHex);
        byte[] prefix = Encoding.ASCII.GetBytes("[offset:0]\n");
        byte[] localQrcFile = new byte[prefix.Length + cipherBytes.Length];
        Buffer.BlockCopy(prefix, 0, localQrcFile, 0, prefix.Length);
        Buffer.BlockCopy(cipherBytes, 0, localQrcFile, prefix.Length, cipherBytes.Length);

        LyricDocument? localDoc = QrcParser.ParseEncryptedBytes(localQrcFile, new SourceRef(LyricProvider.Local, "song.qrc"));
        Assert.NotNull(localDoc);
        Assert.Equal(2, localDoc!.Lines.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KrcParser_DecryptsKrc1XorZlibWithAndWithoutBomAndExtractsLanguageJson(bool includeBom)
    {
        const string languageJson = """
            {
              "content": [
                {
                  "type": 0,
                  "lyricContent": [
                    ["ki", "mi", "no", "na"],
                    ["yu", "me"]
                  ]
                },
                {
                  "type": 1,
                  "lyricContent": [
                    ["你的名字"],
                    ["//"]
                  ]
                }
              ]
            }
            """;

        string langB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(languageJson));
        string plainKrc = $"""
            [ti:梦灯笼]
            [offset:0]
            [language:{langB64}]
            [8000,1400]<0,400,0>君<400,400,0>の<800,600,0>名
            [10000,900]<0,900,0>夢
            """;

        string encryptedB64 = KrcDecrypter.EncryptToBase64(plainKrc, includeUtf8Bom: includeBom);
        var source = new SourceRef(LyricProvider.Kugou, "555:accesskey123");

        LyricDocument? doc = KrcParser.Parse(encryptedB64, source);

        Assert.NotNull(doc);
        Assert.Equal(SyncLevel.SyllableSynced, doc!.Sync);
        Assert.Equal(2, doc.Lines.Count);

        LyricLine first = doc.Lines[0];
        Assert.Equal("君の名", first.Text);
        Assert.Equal(8_000, first.StartMs);
        Assert.Equal(9_400, first.EndMs);
        Assert.Equal("你的名字", first.Translation);
        Assert.Equal("ki mi no na", first.Romanization);
        Assert.Equal(3, first.Syllables.Count);
        Assert.Equal(8_800, first.Syllables[2].StartMs);
        Assert.Equal(9_400, first.Syllables[2].EndMs);

        // Placeholder "//" translation must be normalized to null
        Assert.Null(doc.Lines[1].Translation);
        Assert.Equal("yu me", doc.Lines[1].Romanization);
    }

    [Fact]
    public void TtmlParser_ParsesWordSpansBackgroundVocalsAndItunesTranslations()
    {
        const string ttml = """
            <?xml version="1.0" encoding="utf-8"?>
            <tt xmlns="http://www.w3.org/ns/ttml"
                xmlns:ttm="http://www.w3.org/ns/ttml#metadata"
                xmlns:itunes="http://music.apple.com/lyric-ttml-internal"
                xml:lang="ja">
              <head>
                <metadata>
                  <ttm:agent type="person" xml:id="v1"/>
                  <itunes:iTunesMetadata>
                    <itunes:translations>
                      <itunes:translation type="subtitle" xml:lang="zh-Hans">
                        <itunes:text for="L1">从最初开始</itunes:text>
                      </itunes:translation>
                      <itunes:translation type="pronunciation" xml:lang="ja-Latn">
                        <itunes:text for="L1">saisho kara</itunes:text>
                      </itunes:translation>
                    </itunes:translations>
                  </itunes:iTunesMetadata>
                </metadata>
              </head>
              <body dur="03:20.000">
                <div>
                  <p begin="00:05.000" end="00:07.200" itunes:key="L1" ttm:agent="v1">
                    <span begin="00:05.000" end="00:05.800">最初</span>
                    <span begin="00:05.800" end="00:06.500">から</span>
                    <span ttm:role="x-bg">
                      <span begin="00:06.500" end="00:07.200">(ah-ah)</span>
                    </span>
                  </p>
                  <p begin="10.5s" end="12.0s" itunes:key="L2">Line timed fallback</p>
                </div>
              </body>
            </tt>
            """;

        var source = new SourceRef(LyricProvider.Local, "song.ttml");
        LyricDocument? doc = TtmlParser.Parse(ttml, source);

        Assert.NotNull(doc);
        Assert.Equal(SyncLevel.SyllableSynced, doc!.Sync);
        Assert.Equal(200_000, doc.InferredDurationMs);
        Assert.Equal(3, doc.Lines.Count);

        LyricLine main = doc.Lines[0];
        Assert.False(main.IsBackgroundVocal);
        Assert.Equal("v1", main.Agent);
        Assert.Equal("从最初开始", main.Translation);
        Assert.Equal("saisho kara", main.Romanization);
        Assert.Equal(2, main.Syllables.Count);
        Assert.StartsWith("最初", main.Text.Substring(main.Syllables[0].StartIndex, main.Syllables[0].Length));
        Assert.Equal("から", main.Text.Substring(main.Syllables[1].StartIndex, main.Syllables[1].Length));

        LyricLine bg = doc.Lines[1];
        Assert.True(bg.IsBackgroundVocal);
        Assert.Equal("(ah-ah)", bg.Text);

        LyricLine lineTimed = doc.Lines[2];
        Assert.Equal("Line timed fallback", lineTimed.Text);
        Assert.Equal(10_500, lineTimed.StartMs);
        Assert.Equal(12_000, lineTimed.EndMs);
        Assert.Empty(lineTimed.Syllables);
    }

    [Fact]
    public void LrcParser_SupportsEnhancedWordTagsBilingualLinesMultiTagsAndInstrumental()
    {
        const string enhancedLrc = """
            [offset:100]
            [00:10.10]<00:10.10>Don't <00:10.60>you <00:11.00>notice<00:11.80>
            [00:15.10][00:25.10]Repeated refrain
            [00:20.10]Original lyric
            [00:20.10]双语同时间戳翻译
            """;

        var src = new SourceRef(LyricProvider.LRCLIB, "42");
        LyricDocument? doc = LrcParser.Parse(enhancedLrc, src);

        Assert.NotNull(doc);
        Assert.Equal(SyncLevel.SyllableSynced, doc!.Sync);
        Assert.Equal(4, doc.Lines.Count);

        // [offset:100] shifts both line timestamp and inline <mm:ss.xx> word tags (10100 -> 10000, 11800 -> 11700)
        LyricLine first = doc.Lines[0];
        Assert.Equal("Don't you notice", first.Text);
        Assert.Equal(3, first.Syllables.Count);
        Assert.Equal("Don't ", first.Text.Substring(first.Syllables[0].StartIndex, first.Syllables[0].Length));
        Assert.Equal("notice", first.Text.Substring(first.Syllables[2].StartIndex, first.Syllables[2].Length));
        Assert.Equal(10_000, first.Syllables[0].StartMs);
        Assert.Equal(11_700, first.Syllables[2].EndMs);

        // Bilingual line at 20.10s (20000ms after 100ms offset) merged into Translation
        LyricLine bilingual = doc.Lines[2];
        Assert.Equal("Original lyric", bilingual.Text);
        Assert.Equal("双语同时间戳翻译", bilingual.Translation);

        // Pure instrumental check
        LyricDocument? instDoc = LrcParser.Parse("[00:00.00]纯音乐，请欣赏", src);
        Assert.NotNull(instDoc);
        Assert.Equal(SyncLevel.Instrumental, instDoc!.Sync);
    }
}
