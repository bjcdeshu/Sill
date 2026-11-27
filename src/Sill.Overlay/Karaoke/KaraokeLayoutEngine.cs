#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using Sill.Contracts;
using Vortice.DirectWrite;

namespace Sill.Overlay.Karaoke;

public readonly record struct MeasuredSyllableSpan(
    int StartIndex,
    int Length,
    long StartMs,
    long EndMs,
    float LeftPx,
    float RightPx,
    bool IsSingleCjkCluster)
{
    public float WidthPx => Math.Max(0f, RightPx - LeftPx);
}

public sealed record MeasuredLyricLine(
    string PrimaryText,
    string? SecondaryText,
    float PrimaryWidthPx,
    float PrimaryHeightPx,
    float SecondaryWidthPx,
    float SecondaryHeightPx,
    IReadOnlyList<MeasuredSyllableSpan> Syllables)
{
    public float EffectiveContentWidthPx => Math.Max(PrimaryWidthPx, SecondaryWidthPx);
}

public readonly record struct KaraokeSweepState(
    int ActiveSyllableIndex,
    float PastSungRightPx,
    float ActiveWordLeftPx,
    float ActiveWordSweepPx,
    float ActiveWordRightPx,
    float ActiveWordFloatOffsetYPx,
    float HorizontalPanOffsetPx,
    bool ShowLeftPanFade,
    bool ShowRightPanFade);

/// <summary>
/// 240Hz syllable karaoke math, UTF-16-safe DirectWrite range measurement, CJK single-character
/// sustained easing, -1.0 DIP active-word micro-float, and MaxIslandWidthDip = 720 smooth pan.
/// </summary>
public static class KaraokeLayoutEngine
{
    public readonly record struct ResolvedLineSelection(
        int LineIndex,
        LyricLine? Line,
        string PrimaryText,
        string? SecondaryText,
        bool IsInstrumentalGap,
        bool IsToastFallback);

    public static ResolvedLineSelection ResolveActiveLine(
        OverlayScene scene,
        double playbackMs,
        long nowQpc)
    {
        AppearanceSettings app = scene.Settings.Appearance;
        TrackMetadata? track = scene.Media.Track;

        string trackLabel = BuildTrackDisplayLabel(track);

        if (app.ShowTrackInfoOnly)
        {
            return new ResolvedLineSelection(-1, null, trackLabel, null, false, false);
        }

        LyricDocument? doc = scene.Lyrics;
        if (doc is null || doc.Lines.Count == 0)
        {
            bool toastActive = scene.ToastUntilQpc.HasValue && nowQpc < scene.ToastUntilQpc.Value;
            return new ResolvedLineSelection(-1, null, trackLabel, null, doc?.Sync == SyncLevel.Instrumental, toastActive);
        }

        if (doc.Sync == SyncLevel.Instrumental)
        {
            return new ResolvedLineSelection(-1, null, string.IsNullOrEmpty(trackLabel) ? "♪  Instrumental" : trackLabel, null, true, false);
        }

        IReadOnlyList<LyricLine> lines = doc.Lines;

        // Plain unsynced lyrics: show first non-empty line or track title
        if (doc.Sync == SyncLevel.Plain || !scene.Media.Clock.CanDriveTimedLyrics)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(lines[i].Text))
                {
                    string? sec = ResolveSecondaryText(lines, i, app);
                    return new ResolvedLineSelection(i, lines[i], lines[i].Text, sec, false, false);
                }
            }
            return new ResolvedLineSelection(-1, null, trackLabel, null, false, false);
        }

        // Binary search last timed line with StartMs <= playbackMs (skipping untimed null-StartMs entries & preferring !IsBackgroundVocal on ties)
        int activeIdx = -1;
        int lo = 0;
        int hi = lines.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int probe = mid;
            while (probe <= hi && !lines[probe].StartMs.HasValue)
            {
                probe++;
            }

            if (probe > hi)
            {
                hi = mid - 1;
                continue;
            }

            long start = lines[probe].StartMs!.Value;
            if (start <= playbackMs)
            {
                activeIdx = probe;
                lo = probe + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        // When multiple lines share the same StartMs (or overlap at playbackMs), prefer primary !IsBackgroundVocal line
        if (activeIdx >= 0 && lines[activeIdx].StartMs is long matchedStart)
        {
            int firstTie = activeIdx;
            while (firstTie > 0 && lines[firstTie - 1].StartMs == matchedStart)
            {
                firstTie--;
            }

            int lastTie = activeIdx;
            while (lastTie + 1 < lines.Count && lines[lastTie + 1].StartMs == matchedStart)
            {
                lastTie++;
            }

            if (firstTie < lastTie)
            {
                for (int k = firstTie; k <= lastTie; k++)
                {
                    if (!lines[k].IsBackgroundVocal && !string.IsNullOrWhiteSpace(lines[k].Text))
                    {
                        activeIdx = k;
                        break;
                    }
                }
            }
            else if (lines[activeIdx].IsBackgroundVocal)
            {
                // Also check if an immediately preceding main vocal line still spans playbackMs
                for (int k = activeIdx - 1; k >= 0; k--)
                {
                    LyricLine prev = lines[k];
                    if (prev.StartMs is not long ps) continue;
                    if (playbackMs - ps > 15_000) break;
                    if (!prev.IsBackgroundVocal && prev.EndMs is long pe && playbackMs < pe)
                    {
                        activeIdx = k;
                        break;
                    }
                }
            }
        }

        if (activeIdx < 0)
        {
            // Before first vocal line: show track toast if within intro or first line starts > 4s away
            long firstStart = lines[0].StartMs ?? 0;
            bool toastActive = (scene.ToastUntilQpc.HasValue && nowQpc < scene.ToastUntilQpc.Value) || firstStart > 4500;
            if (toastActive && !string.IsNullOrWhiteSpace(trackLabel))
            {
                return new ResolvedLineSelection(-1, null, trackLabel, null, firstStart >= 8000, true);
            }
            string? sec0 = ResolveSecondaryText(lines, 0, app);
            return new ResolvedLineSelection(0, lines[0], lines[0].Text, sec0, false, false);
        }

        LyricLine current = lines[activeIdx];
        long? currentEnd = current.EndMs;
        long? nextStart = (activeIdx + 1 < lines.Count) ? lines[activeIdx + 1].StartMs : null;

        // Detect long >= 8s instrumental interlude after current line has ended
        if (currentEnd.HasValue && nextStart.HasValue
            && (nextStart.Value - currentEnd.Value) >= 8000
            && playbackMs >= currentEnd.Value + 1200)
        {
            return new ResolvedLineSelection(activeIdx, null, "♪  ·  ·  ·", null, IsInstrumentalGap: true, IsToastFallback: false);
        }

        string primary = string.IsNullOrWhiteSpace(current.Text) ? "♪" : current.Text;
        string? secondary = ResolveSecondaryText(lines, activeIdx, app);
        return new ResolvedLineSelection(activeIdx, current, primary, secondary, false, false);
    }

    public static string? ResolveSecondaryText(IReadOnlyList<LyricLine> lines, int activeIndex, AppearanceSettings app)
    {
        if (!app.TwoLines || activeIndex < 0 || activeIndex >= lines.Count)
        {
            return null;
        }

        LyricLine line = lines[activeIndex];

        return app.Secondary switch
        {
            SecondLineMode.Translation => !app.HideTranslation && !string.IsNullOrWhiteSpace(line.Translation)
                ? line.Translation
                : null,
            SecondLineMode.Romanization => !app.HideRomanization && !string.IsNullOrWhiteSpace(line.Romanization)
                ? line.Romanization
                : null,
            SecondLineMode.NextLyricLine => (activeIndex + 1 < lines.Count && !string.IsNullOrWhiteSpace(lines[activeIndex + 1].Text))
                ? lines[activeIndex + 1].Text
                : null,
            _ => !app.HideTranslation && !string.IsNullOrWhiteSpace(line.Translation)
                ? line.Translation
                : (!app.HideRomanization && !string.IsNullOrWhiteSpace(line.Romanization)
                    ? line.Romanization
                    : null)
        };
    }

    public static string BuildTrackDisplayLabel(TrackMetadata? track)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.Title))
        {
            return string.Empty;
        }

        string artist = track.PrimaryArtist;
        return string.IsNullOrWhiteSpace(artist)
            ? track.Title.Trim()
            : $"{track.Title.Trim()}  —  {artist.Trim()}";
    }

    /// <summary>
    /// Measures a lyric line and all syllable horizontal spans in physical pixels via DirectWrite HitTestTextRange.
    /// </summary>
    public static MeasuredLyricLine MeasureWithDirectWrite(
        IDWriteFactory dwriteFactory,
        IDWriteTextFormat primaryFormat,
        IDWriteTextFormat? secondaryFormat,
        string primaryText,
        string? secondaryText,
        IReadOnlyList<LyricSyllable>? syllables)
    {
        ArgumentNullException.ThrowIfNull(dwriteFactory);
        ArgumentNullException.ThrowIfNull(primaryFormat);

        string safePrimary = primaryText ?? string.Empty;
        using IDWriteTextLayout primaryLayout = dwriteFactory.CreateTextLayout(safePrimary, primaryFormat, 16384f, 512f);
        primaryLayout.WordWrapping = WordWrapping.NoWrap;
        TextMetrics primaryMetrics = primaryLayout.Metrics;
        float primaryW = Math.Max(0f, primaryMetrics.WidthIncludingTrailingWhitespace);
        float primaryH = Math.Max(1f, primaryMetrics.Height);

        float secW = 0f;
        float secH = 0f;
        if (!string.IsNullOrWhiteSpace(secondaryText) && secondaryFormat is not null)
        {
            using IDWriteTextLayout secLayout = dwriteFactory.CreateTextLayout(secondaryText, secondaryFormat, 16384f, 512f);
            secLayout.WordWrapping = WordWrapping.NoWrap;
            TextMetrics secMetrics = secLayout.Metrics;
            secW = Math.Max(0f, secMetrics.WidthIncludingTrailingWhitespace);
            secH = Math.Max(1f, secMetrics.Height);
        }

        if (syllables is null || syllables.Count == 0 || safePrimary.Length == 0)
        {
            return new MeasuredLyricLine(
                safePrimary,
                secondaryText,
                primaryW,
                primaryH,
                secW,
                secH,
                Array.Empty<MeasuredSyllableSpan>());
        }

        var measuredSpans = new List<MeasuredSyllableSpan>(syllables.Count);
        HitTestMetrics[] hitBuffer = new HitTestMetrics[8];
        float monotonicFloorX = 0f;

        for (int i = 0; i < syllables.Count; i++)
        {
            LyricSyllable syl = syllables[i];
            (int clampedStart, int clampedLen) = ClampUtf16Range(safePrimary, syl.StartIndex, syl.Length);

            float left = monotonicFloorX;
            float right = monotonicFloorX;

            if (clampedLen > 0)
            {
                try
                {
                    primaryLayout.HitTestTextRange((uint)clampedStart, (uint)clampedLen, 0f, 0f, hitBuffer, out uint actualCount);
                    if (actualCount > hitBuffer.Length)
                    {
                        hitBuffer = new HitTestMetrics[actualCount];
                        primaryLayout.HitTestTextRange((uint)clampedStart, (uint)clampedLen, 0f, 0f, hitBuffer, out actualCount);
                    }

                    if (actualCount > 0)
                    {
                        float minL = float.MaxValue;
                        float maxR = float.MinValue;
                        for (int k = 0; k < actualCount; k++)
                        {
                            float l = hitBuffer[k].Left;
                            float r = l + hitBuffer[k].Width;
                            if (l < minL) minL = l;
                            if (r > maxR) maxR = r;
                        }
                        left = Math.Max(0f, minL);
                        right = Math.Max(left, maxR);
                    }
                }
                catch
                {
                    // If buffer resize throws insufficient-buffer on exotic ligature clusters, query start/end positions
                    primaryLayout.HitTestTextPosition((uint)clampedStart, false, out float x0, out _, out _);
                    primaryLayout.HitTestTextPosition((uint)(clampedStart + clampedLen - 1), true, out float x1, out _, out _);
                    left = Math.Max(0f, Math.Min(x0, x1));
                    right = Math.Max(left, Math.Max(x0, x1));
                }
            }

            // Ensure non-overlapping monotonic sweep left-to-right for LTR lyrics
            if (left < monotonicFloorX)
            {
                left = monotonicFloorX;
            }
            if (right < left)
            {
                right = left;
            }
            monotonicFloorX = right;

            bool isSingleCjk = IsSingleCjkCharacter(safePrimary.AsSpan(clampedStart, clampedLen));
            measuredSpans.Add(new MeasuredSyllableSpan(
                clampedStart,
                clampedLen,
                syl.StartMs,
                Math.Max(syl.StartMs, syl.EndMs),
                left,
                right,
                isSingleCjk));
        }

        return new MeasuredLyricLine(
            safePrimary,
            secondaryText,
            primaryW,
            primaryH,
            secW,
            secH,
            measuredSpans);
    }

    /// <summary>
    /// Evaluates 240Hz syllable sweep X, active-word -1.0 DIP micro-float Y, CJK sustained character easing,
    /// and smooth horizontal viewport panning when line width exceeds MaxIslandWidthDip.
    /// </summary>
    public static KaraokeSweepState EvaluateSweep(
        MeasuredLyricLine measured,
        LyricLine? sourceLine,
        double playbackMs,
        float viewportWidthPx,
        double dpiScale,
        AppearanceSettings appearance)
    {
        float totalW = Math.Max(0f, measured.PrimaryWidthPx);
        float safeViewportW = Math.Max(1f, viewportWidthPx);

        if (!appearance.KaraokeEnabled || measured.Syllables.Count == 0)
        {
            // Line-synced mode: full primary highlight when active, pan gently across line duration if overflowing
            float lineProgress = 1.0f;
            if (sourceLine?.StartMs is long ls && sourceLine.EndMs is long le && le > ls)
            {
                lineProgress = (float)Math.Clamp((playbackMs - ls) / (le - ls), 0.0, 1.0);
            }

            float pan = ComputeHorizontalPanPx(totalW * lineProgress, totalW, safeViewportW);
            bool overflow = totalW > safeViewportW + 1.5f;
            return new KaraokeSweepState(
                ActiveSyllableIndex: -1,
                PastSungRightPx: totalW,
                ActiveWordLeftPx: totalW,
                ActiveWordSweepPx: totalW,
                ActiveWordRightPx: totalW,
                ActiveWordFloatOffsetYPx: 0f,
                HorizontalPanOffsetPx: pan,
                ShowLeftPanFade: overflow && pan > 1.5f,
                ShowRightPanFade: overflow && pan < (totalW - safeViewportW - 1.5f));
        }

        IReadOnlyList<MeasuredSyllableSpan> spans = measured.Syllables;

        // Before first syllable starts
        if (playbackMs < spans[0].StartMs)
        {
            bool overflow = totalW > safeViewportW + 1.5f;
            return new KaraokeSweepState(
                ActiveSyllableIndex: -1,
                PastSungRightPx: 0f,
                ActiveWordLeftPx: 0f,
                ActiveWordSweepPx: 0f,
                ActiveWordRightPx: 0f,
                ActiveWordFloatOffsetYPx: 0f,
                HorizontalPanOffsetPx: 0f,
                ShowLeftPanFade: false,
                ShowRightPanFade: overflow);
        }

        // After last syllable completes
        MeasuredSyllableSpan last = spans[spans.Count - 1];
        if (playbackMs >= last.EndMs)
        {
            float maxPan = Math.Max(0f, totalW - safeViewportW);
            bool overflow = maxPan > 1.5f;
            return new KaraokeSweepState(
                ActiveSyllableIndex: -1,
                PastSungRightPx: totalW,
                ActiveWordLeftPx: totalW,
                ActiveWordSweepPx: totalW,
                ActiveWordRightPx: totalW,
                ActiveWordFloatOffsetYPx: 0f,
                HorizontalPanOffsetPx: maxPan,
                ShowLeftPanFade: overflow,
                ShowRightPanFade: false);
        }

        // Find active or inter-syllable span
        int activeIdx = -1;
        float pastRightPx = 0f;
        for (int i = 0; i < spans.Count; i++)
        {
            MeasuredSyllableSpan s = spans[i];
            if (playbackMs < s.StartMs)
            {
                // Resting in brief breath pause before syllable i
                float panPause = ComputeHorizontalPanPx(pastRightPx, totalW, safeViewportW);
                bool ov = totalW > safeViewportW + 1.5f;
                return new KaraokeSweepState(
                    ActiveSyllableIndex: -1,
                    PastSungRightPx: pastRightPx,
                    ActiveWordLeftPx: pastRightPx,
                    ActiveWordSweepPx: pastRightPx,
                    ActiveWordRightPx: pastRightPx,
                    ActiveWordFloatOffsetYPx: 0f,
                    HorizontalPanOffsetPx: panPause,
                    ShowLeftPanFade: ov && panPause > 1.5f,
                    ShowRightPanFade: ov && panPause < (totalW - safeViewportW - 1.5f));
            }

            if (playbackMs >= s.StartMs && playbackMs < s.EndMs)
            {
                activeIdx = i;
                break;
            }

            pastRightPx = s.RightPx;
        }

        if (activeIdx < 0)
        {
            float panEnd = ComputeHorizontalPanPx(pastRightPx, totalW, safeViewportW);
            bool ov = totalW > safeViewportW + 1.5f;
            return new KaraokeSweepState(
                ActiveSyllableIndex: -1,
                PastSungRightPx: pastRightPx,
                ActiveWordLeftPx: pastRightPx,
                ActiveWordSweepPx: pastRightPx,
                ActiveWordRightPx: pastRightPx,
                ActiveWordFloatOffsetYPx: 0f,
                HorizontalPanOffsetPx: panEnd,
                ShowLeftPanFade: ov && panEnd > 1.5f,
                ShowRightPanFade: ov && panEnd < (totalW - safeViewportW - 1.5f));
        }

        MeasuredSyllableSpan active = spans[activeIdx];
        double durMs = Math.Max(1.0, active.EndMs - active.StartMs);
        double linearT = Math.Clamp((playbackMs - active.StartMs) / durMs, 0.0, 1.0);

        double easedT = (appearance.KaraokeChineseEasing && active.IsSingleCjkCluster)
            ? EvaluateCjkSustainedEasing(linearT, durMs)
            : linearT;

        float sweepPx = active.LeftPx + active.WidthPx * (float)easedT;

        float floatOffsetYPx = 0f;
        if (appearance.KaraokeFloat)
        {
            // Round active-word float offset to whole physical pixels so RWBG WOLED grayscale glyphs never blur via subpixel resampling
            double rawPeakPx = appearance.KaraokeFloatDip * Math.Max(1.0, dpiScale);
            float peakFloatPx = Math.Abs(rawPeakPx) < 1e-4
                ? 0f
                : (float)Math.CopySign(Math.Max(1.0, Math.Round(Math.Abs(rawPeakPx), MidpointRounding.AwayFromZero)), rawPeakPx);
            float envelope = EvaluateWordFloatEnvelope(playbackMs - active.StartMs, durMs);
            floatOffsetYPx = MathF.Round(peakFloatPx * envelope, MidpointRounding.AwayFromZero);
        }

        float panX = ComputeHorizontalPanPx(sweepPx, totalW, safeViewportW);
        bool hasOverflow = totalW > safeViewportW + 1.5f;

        return new KaraokeSweepState(
            ActiveSyllableIndex: activeIdx,
            PastSungRightPx: active.LeftPx,
            ActiveWordLeftPx: active.LeftPx,
            ActiveWordSweepPx: sweepPx,
            ActiveWordRightPx: active.RightPx,
            ActiveWordFloatOffsetYPx: floatOffsetYPx,
            HorizontalPanOffsetPx: panX,
            ShowLeftPanFade: hasOverflow && panX > 1.5f,
            ShowRightPanFade: hasOverflow && panX < (totalW - safeViewportW - 1.5f));
    }

    /// <summary>
    /// Nonlinear vocal-attack + sustained-tail easing for single CJK characters so long sustained notes
    /// illuminate responsively on vowel onset and glide smoothly to completion without stalling.
    /// Strictly monotonic [0..1], f(0) = 0, f(1) = 1.
    /// </summary>
    public static double EvaluateCjkSustainedEasing(double linearT, double durationMs)
    {
        double t = Math.Clamp(linearT, 0.0, 1.0);
        if (durationMs <= 260.0)
        {
            return t;
        }

        double strength = Math.Clamp((durationMs - 260.0) / 850.0, 0.0, 0.72);
        double fastAttack = 1.0 - Math.Pow(1.0 - t, 2.35);
        return Math.Clamp(t * (1.0 - strength) + fastAttack * strength, 0.0, 1.0);
    }

    /// <summary>
    /// Smoothly keeps the karaoke wipe head around 45% of the lyric viewport when totalWidthPx &gt; viewportWidthPx.
    /// </summary>
    public static float ComputeHorizontalPanPx(float sweepHeadPx, float totalWidthPx, float viewportWidthPx)
    {
        if (totalWidthPx <= viewportWidthPx || viewportWidthPx <= 0f)
        {
            return 0f;
        }

        float maxPan = totalWidthPx - viewportWidthPx;
        float anchorInViewport = viewportWidthPx * 0.45f;
        return Math.Clamp(sweepHeadPx - anchorInViewport, 0f, maxPan);
    }

    public static bool IsSingleCjkCharacter(ReadOnlySpan<char> span)
    {
        ReadOnlySpan<char> trimmed = span.Trim();
        if (trimmed.IsEmpty)
        {
            return false;
        }

        if (Rune.DecodeFromUtf16(trimmed, out Rune rune, out int charsConsumed) != System.Buffers.OperationStatus.Done)
        {
            return false;
        }

        if (charsConsumed != trimmed.Length)
        {
            return false; // More than one Unicode scalar value
        }

        int cp = rune.Value;
        return (cp >= 0x4E00 && cp <= 0x9FFF)   // CJK Unified Ideographs
            || (cp >= 0x3400 && cp <= 0x4DBF)   // CJK Extension A
            || (cp >= 0x3040 && cp <= 0x30FF)   // Hiragana & Katakana
            || (cp >= 0xAC00 && cp <= 0xD7AF)   // Hangul Syllables
            || (cp >= 0x20000 && cp <= 0x2CEAF); // CJK Extensions B-F
    }

    public static (int Start, int Length) ClampUtf16Range(string text, int startIndex, int length)
    {
        if (string.IsNullOrEmpty(text) || length <= 0)
        {
            return (0, 0);
        }

        int start = Math.Clamp(startIndex, 0, text.Length);
        if (start < text.Length && char.IsLowSurrogate(text[start]) && start > 0 && char.IsHighSurrogate(text[start - 1]))
        {
            start--;
        }

        int end = Math.Clamp(start + length, start, text.Length);
        if (end < text.Length && end > start && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
        {
            end++;
        }

        return (start, end - start);
    }

    private static float EvaluateWordFloatEnvelope(double elapsedMs, double durationMs)
    {
        if (durationMs <= 1.0) return 0f;
        double attackMs = Math.Min(85.0, durationMs * 0.35);
        double releaseMs = Math.Min(110.0, durationMs * 0.35);

        if (elapsedMs < attackMs && attackMs > 1.0)
        {
            float u = (float)Math.Clamp(elapsedMs / attackMs, 0.0, 1.0);
            return u * u * (3.0f - 2.0f * u);
        }

        double remainMs = durationMs - elapsedMs;
        if (remainMs < releaseMs && releaseMs > 1.0)
        {
            float u = (float)Math.Clamp(remainMs / releaseMs, 0.0, 1.0);
            return u * u * (3.0f - 2.0f * u);
        }

        return 1.0f;
    }
}
