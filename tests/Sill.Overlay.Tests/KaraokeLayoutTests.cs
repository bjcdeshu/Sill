#nullable enable
using System;
using System.Collections.Generic;
using Sill.Contracts;
using Sill.Overlay.Karaoke;
using Vortice.DirectWrite;
using Xunit;

namespace Sill.Overlay.Tests;

public sealed class KaraokeLayoutTests
{
    [Fact]
    public void CjkSustainedEasing_IsMonotonicWithFastAttackOnLongNotesAndLinearOnShortNotes()
    {
        Assert.True(KaraokeLayoutEngine.IsSingleCjkCharacter("爱".AsSpan()));
        Assert.True(KaraokeLayoutEngine.IsSingleCjkCharacter("夢".AsSpan()));
        Assert.True(KaraokeLayoutEngine.IsSingleCjkCharacter("あ".AsSpan()));
        Assert.False(KaraokeLayoutEngine.IsSingleCjkCharacter("爱情".AsSpan()));
        Assert.False(KaraokeLayoutEngine.IsSingleCjkCharacter("Love".AsSpan()));

        // Short syllable <= 260ms stays linear
        Assert.Equal(0.40, KaraokeLayoutEngine.EvaluateCjkSustainedEasing(0.40, durationMs: 200), precision: 4);

        // Long 1200ms sustained single CJK character has responsive attack (> linear at t=0.35) and strictly monotonic [0..1]
        Assert.Equal(0.0, KaraokeLayoutEngine.EvaluateCjkSustainedEasing(0.0, 1200), precision: 5);
        Assert.Equal(1.0, KaraokeLayoutEngine.EvaluateCjkSustainedEasing(1.0, 1200), precision: 5);

        double mid = KaraokeLayoutEngine.EvaluateCjkSustainedEasing(0.35, 1200);
        Assert.True(mid > 0.45 && mid < 0.70, $"Expected responsive CJK vocal attack at t=0.35, got {mid}");

        double prev = 0.0;
        for (int step = 1; step <= 100; step++)
        {
            double t = step / 100.0;
            double cur = KaraokeLayoutEngine.EvaluateCjkSustainedEasing(t, 1200);
            Assert.True(cur > prev, $"CJK easing not strictly increasing at step {step}");
            prev = cur;
        }
    }

    [Fact]
    public void LongLineKaraokePan_AndActiveWordFloat_TrackSmoothlyWithinMaxIslandWidth()
    {
        using IDWriteFactory dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>();
        using IDWriteTextFormat fmt = dwrite.CreateTextFormat(
            "Segoe UI Variable Text",
            null!,
            FontWeight.Regular,
            FontStyle.Normal,
            FontStretch.Normal,
            18.0f,
            "zh-CN");

        string longLine = "在漫长夜色尽头我们依然紧握着微弱却滚烫的星光穿越整片无边无际的银河直到黎明降临在海岸线上";
        var syllables = new List<LyricSyllable>(longLine.Length);
        for (int i = 0; i < longLine.Length; i++)
        {
            syllables.Add(new LyricSyllable(i, 1, StartMs: i * 300L, EndMs: (i + 1) * 300L));
        }

        MeasuredLyricLine measured = KaraokeLayoutEngine.MeasureWithDirectWrite(
            dwrite, fmt, null, longLine, null, syllables);

        float viewportWidthPx = 420f; // Simulates clamped MaxIslandWidthDip = 720 viewport
        Assert.True(measured.PrimaryWidthPx > viewportWidthPx + 150f);

        var appearance = new AppearanceSettings(
            KaraokeEnabled: true,
            KaraokeFloat: true,
            KaraokeFloatDip: -1.0,
            KaraokeChineseEasing: true);

        // Start of line: pan == 0, right fade active, left fade off
        KaraokeSweepState start = KaraokeLayoutEngine.EvaluateSweep(
            measured, null, playbackMs: 150, viewportWidthPx, dpiScale: 1.25, appearance);
        Assert.Equal(0, start.ActiveSyllableIndex);
        Assert.Equal(0f, start.HorizontalPanOffsetPx, precision: 2);
        Assert.False(start.ShowLeftPanFade);
        Assert.True(start.ShowRightPanFade);
        Assert.True(start.ActiveWordFloatOffsetYPx <= -1.0f); // Whole-pixel snapped upward float
        Assert.Equal(MathF.Round(start.ActiveWordFloatOffsetYPx), start.ActiveWordFloatOffsetYPx, precision: 4);

        // Middle of line: pan advances monotonically, both left & right pan fades active, 3-slice partition contiguous
        KaraokeSweepState mid = KaraokeLayoutEngine.EvaluateSweep(
            measured, null, playbackMs: (longLine.Length / 2) * 300.0 + 150.0, viewportWidthPx, dpiScale: 1.25, appearance);
        Assert.True(mid.HorizontalPanOffsetPx > 50f);
        Assert.True(mid.ShowLeftPanFade);
        Assert.True(mid.ShowRightPanFade);
        Assert.Equal(mid.PastSungRightPx, mid.ActiveWordLeftPx, precision: 3);
        Assert.InRange(mid.ActiveWordSweepPx, mid.ActiveWordLeftPx, mid.ActiveWordRightPx);

        // End of line: pan clamped to exact maxPan = totalWidth - viewportWidth
        KaraokeSweepState end = KaraokeLayoutEngine.EvaluateSweep(
            measured, null, playbackMs: longLine.Length * 300.0 + 100.0, viewportWidthPx, dpiScale: 1.25, appearance);
        Assert.Equal(measured.PrimaryWidthPx - viewportWidthPx, end.HorizontalPanOffsetPx, precision: 2);
        Assert.True(end.ShowLeftPanFade);
        Assert.False(end.ShowRightPanFade);
        Assert.Equal(0f, end.ActiveWordFloatOffsetYPx, precision: 3);
    }

    [Fact]
    public void SecondaryLineResolution_HonorsTwoLinesAndHideTranslationDefaults()
    {
        var lines = new[]
        {
            new LyricLine("君の名は", 1000, 4000, Array.Empty<LyricSyllable>(), Translation: "你的名字", Romanization: "Kimi no na wa")
        };

        // Default user baseline: TwoLines = false, HideTranslation = true, HideRomanization = true
        var defaultApp = new AppearanceSettings();
        Assert.Null(KaraokeLayoutEngine.ResolveSecondaryText(lines, 0, defaultApp));

        // TwoLines = true, Secondary = Translation, HideTranslation = false -> shows translation
        var transApp = new AppearanceSettings(TwoLines: true, Secondary: SecondLineMode.Translation, HideTranslation: false);
        Assert.Equal("你的名字", KaraokeLayoutEngine.ResolveSecondaryText(lines, 0, transApp));

        // TwoLines = true, Secondary = Romanization, HideRomanization = false -> shows Romaji
        var romaApp = new AppearanceSettings(TwoLines: true, Secondary: SecondLineMode.Romanization, HideRomanization: false);
        Assert.Equal("Kimi no na wa", KaraokeLayoutEngine.ResolveSecondaryText(lines, 0, romaApp));
    }

    [Fact]
    public void ResolveActiveLine_IgnoresNullStartMsAndPrefersLeadVocalOverBackgroundVocalTies()
    {
        var doc = new LyricDocument(
            new SourceRef(LyricProvider.NetEase, "999"),
            SyncLevel.SyllableSynced,
            180_000,
            new[]
            {
                new LyricLine("第一句主歌", 1_000, 4_000, Array.Empty<LyricSyllable>()),
                new LyricLine("作词：测试无时间戳插行", null, null, Array.Empty<LyricSyllable>()),
                new LyricLine("副歌主唱领唱", 5_000, 9_000, Array.Empty<LyricSyllable>(), IsBackgroundVocal: false),
                new LyricLine("(oh yeah~)", 5_000, 9_000, Array.Empty<LyricSyllable>(), IsBackgroundVocal: true)
            });

        var clock = new ClockAnchor(1, 0, 6_000, 1.0, 0, 0, PlayState.Playing, ClockQuality.Reported);
        var media = new MediaSnapshot(1, "s1", "cloudmusic.exe",
            new TrackMetadata(new TrackKey("t1"), "Song", new[] { "Artist" }, "", 180_000),
            null, clock, TransportCapabilities.Play, Array.Empty<SessionSummary>());
        var scene = new OverlayScene(
            1, media, EnvironmentSnapshot.Default, doc, AppSettings.CreateDefault(),
            0, SuppressionFlags.None, false, false, false, false, null);

        var resolved = KaraokeLayoutEngine.ResolveActiveLine(scene, playbackMs: 6_000, nowQpc: 0);
        Assert.Equal("副歌主唱领唱", resolved.PrimaryText);
        Assert.Equal(2, resolved.LineIndex);

        var resolvedFirst = KaraokeLayoutEngine.ResolveActiveLine(scene, playbackMs: 2_500, nowQpc: 0);
        Assert.Equal("第一句主歌", resolvedFirst.PrimaryText);
        Assert.Equal(0, resolvedFirst.LineIndex);
    }
}
