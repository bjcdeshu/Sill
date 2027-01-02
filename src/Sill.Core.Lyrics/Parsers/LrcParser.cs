#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using Sill.Contracts;

namespace Sill.Core.Lyrics.Parsers;

/// <summary>
/// Clean-room standard LRC (<c>[mm:ss.xx]</c>) and Enhanced word-synced LRC (<c>&lt;mm:ss.xx&gt;</c>) parser.
/// Supports multi-timestamp lines, <c>[offset:]</c> applied consistently across line tags, credit headers, and inline word tags,
/// bilingual duplicate-timestamp lines, and separate translation / romanization LRC overlays.
/// </summary>
public static class LrcParser
{
    public static LyricDocument? Parse(
        string? lrcContent,
        SourceRef source,
        string? translationLrc = null,
        string? romanizationLrc = null)
    {
        if (string.IsNullOrWhiteSpace(lrcContent))
        {
            return null;
        }

        string normalized = LyricAligner.UnescapeEntities(lrcContent.TrimStart('\uFEFF'))
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        int offsetMs = 0;
        var rawEntries = new List<(long? RawStartMs, string Body, int OriginalOrder, long InlineShiftMs)>();
        int order = 0;

        foreach (string rawLine in normalized.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (LyricAligner.TryParseOffsetTag(line, out int parsedOffset))
            {
                offsetMs = parsedOffset;
                continue;
            }

            if (LyricAligner.TryParseNeteaseCreditJsonLine(line, out long creditTimeMs, out string creditText))
            {
                if (creditTimeMs >= 0 && !string.IsNullOrWhiteSpace(creditText))
                {
                    rawEntries.Add((creditTimeMs, creditText, order++, 0));
                }

                continue;
            }

            var timestamps = new List<long>(2);
            int cursor = 0;
            bool metadataTagSkipped = false;

            while (cursor < line.Length && line[cursor] == '[')
            {
                int close = line.IndexOf(']', cursor + 1);
                if (close < 0)
                {
                    break;
                }

                ReadOnlySpan<char> tagInner = line.AsSpan(cursor + 1, close - cursor - 1);
                if (LyricAligner.TryParseLrcTimestamp(tagInner, out long ts))
                {
                    timestamps.Add(ts);
                    cursor = close + 1;
                }
                else
                {
                    if (timestamps.Count == 0 && tagInner.IndexOf(':') > 0)
                    {
                        metadataTagSkipped = true;
                    }

                    break;
                }
            }

            if (metadataTagSkipped)
            {
                continue;
            }

            if (timestamps.Count > 0)
            {
                string body = line[cursor..];
                foreach (long ts in timestamps)
                {
                    rawEntries.Add((ts, body, order++, ts - timestamps[0]));
                }
            }
            else
            {
                rawEntries.Add((null, line, order++, 0));
            }
        }

        if (rawEntries.Count == 0)
        {
            return null;
        }

        var adjustedEntries = new List<(long? StartMs, long? RawStartMs, string Body, int OriginalOrder, long InlineShiftMs)>(rawEntries.Count);
        foreach ((long? rawTs, string body, int ord, long shift) in rawEntries)
        {
            long? adjTs = rawTs.HasValue ? LyricAligner.ApplyOffset(rawTs.Value, offsetMs) : null;
            adjustedEntries.Add((adjTs, rawTs, body, ord, shift));
        }

        bool anyTimed = adjustedEntries.Exists(e => e.StartMs.HasValue);
        if (anyTimed)
        {
            adjustedEntries.Sort((a, b) =>
            {
                int cmp = Nullable.Compare(a.StartMs, b.StartMs);
                return cmp != 0 ? cmp : a.OriginalOrder.CompareTo(b.OriginalOrder);
            });
        }

        var lines = new List<LyricLine>(adjustedEntries.Count);
        bool hasSeparateTrans = !string.IsNullOrWhiteSpace(translationLrc);
        long? lastTimestampMs = null;
        long? lastRawTimestampMs = null;

        for (int i = 0; i < adjustedEntries.Count; i++)
        {
            (long? startMs, long? rawStartMs, string body, _, long inlineShiftMs) = adjustedEntries[i];
            long? nextStartMs = (i + 1 < adjustedEntries.Count) ? adjustedEntries[i + 1].StartMs : null;

            LyricLine parsed = ParseLineBody(body, startMs, nextStartMs, offsetMs, inlineShiftMs);

            if (string.IsNullOrWhiteSpace(parsed.Text))
            {
                continue;
            }

            if (!hasSeparateTrans &&
                lines.Count > 0 &&
                startMs.HasValue &&
                lastTimestampMs == startMs &&
                lastRawTimestampMs == rawStartMs &&
                lines[^1].Translation is null &&
                parsed.Syllables.Count == 0 &&
                !string.Equals(lines[^1].Text, parsed.Text, StringComparison.Ordinal))
            {
                if (parsed.Text is not "//" and not "/")
                {
                    lines[^1] = lines[^1] with { Translation = parsed.Text };
                }

                continue;
            }

            lines.Add(parsed);
            lastTimestampMs = startMs;
            lastRawTimestampMs = rawStartMs;
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var transOverlay = LyricAligner.ParseOverlayText(translationLrc);
        var romaOverlay = LyricAligner.ParseOverlayText(romanizationLrc);
        return LyricAligner.FinalizeDocument(source, lines, transOverlay, romaOverlay);
    }

    private static LyricLine ParseLineBody(string body, long? lineStartMs, long? nextLineStartMs, int offsetMs, long inlineShiftMs)
    {
        if (!lineStartMs.HasValue || !body.Contains('<'))
        {
            return new LyricLine(
                Text: body.Trim(),
                StartMs: lineStartMs,
                EndMs: null,
                Syllables: Array.Empty<LyricSyllable>());
        }

        var pieces = new List<(long StartMs, string Text)>();
        var currentText = new StringBuilder();
        long currentStart = lineStartMs.Value;
        bool sawAngleTimestamp = false;

        int i = 0;
        while (i < body.Length)
        {
            if (body[i] == '<')
            {
                int close = body.IndexOf('>', i + 1);
                if (close > i + 1 &&
                    LyricAligner.TryParseLrcTimestamp(body.AsSpan(i + 1, close - i - 1), out long rawWordTs))
                {
                    sawAngleTimestamp = true;
                    long wordTs = LyricAligner.ApplyOffset(rawWordTs + inlineShiftMs, offsetMs);
                    if (currentText.Length > 0 || pieces.Count > 0)
                    {
                        pieces.Add((currentStart, currentText.ToString()));
                        currentText.Clear();
                    }

                    currentStart = wordTs;
                    i = close + 1;
                    continue;
                }
            }

            currentText.Append(body[i]);
            i++;
        }

        if (!sawAngleTimestamp)
        {
            return new LyricLine(
                Text: body.Trim(),
                StartMs: lineStartMs,
                EndMs: null,
                Syllables: Array.Empty<LyricSyllable>());
        }

        pieces.Add((currentStart, currentText.ToString()));

        var fullText = new StringBuilder(body.Length);
        var syllables = new List<LyricSyllable>(pieces.Count);
        long? explicitLineEnd = null;

        for (int p = 0; p < pieces.Count; p++)
        {
            (long segStart, string segText) = pieces[p];
            if (segText.Length == 0)
            {
                if (p == pieces.Count - 1 && syllables.Count > 0)
                {
                    explicitLineEnd = Math.Max(syllables[^1].StartMs, segStart);
                    syllables[^1] = syllables[^1] with { EndMs = explicitLineEnd.Value };
                }

                continue;
            }

            long segEnd;
            if (p + 1 < pieces.Count)
            {
                segEnd = Math.Max(segStart, pieces[p + 1].StartMs);
            }
            else if (nextLineStartMs.HasValue && nextLineStartMs.Value > segStart)
            {
                segEnd = Math.Min(nextLineStartMs.Value, segStart + 2_500);
            }
            else
            {
                segEnd = segStart + 500;
            }

            int startIdx = fullText.Length;
            fullText.Append(segText);
            syllables.Add(new LyricSyllable(startIdx, segText.Length, segStart, segEnd));
        }

        string finalLineText = fullText.ToString();
        if (syllables.Count == 0 || string.IsNullOrWhiteSpace(finalLineText))
        {
            return new LyricLine(finalLineText.Trim(), lineStartMs, explicitLineEnd, Array.Empty<LyricSyllable>());
        }

        long effectiveStart = Math.Min(lineStartMs.Value, syllables[0].StartMs);
        long effectiveEnd = explicitLineEnd ?? syllables[^1].EndMs;

        return new LyricLine(
            Text: finalLineText,
            StartMs: effectiveStart,
            EndMs: effectiveEnd,
            Syllables: syllables);
    }
}
