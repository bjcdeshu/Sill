#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Sill.Contracts;

namespace Sill.Core.Lyrics.Parsers;

/// <summary>
/// Clean-room NetEase Cloud Music <c>YRC</c> syllable parser (<c>[lineStart,lineDur](wordStart,wordDur,flag)word</c>),
/// supporting NetEase JSON credit lines, <c>tlyric</c> translations, and <c>romalrc</c> romanizations.
/// </summary>
public static class YrcParser
{
    public static LyricDocument? Parse(
        string? yrcContent,
        SourceRef source,
        string? translationLrc = null,
        string? romanizationLrc = null)
    {
        if (string.IsNullOrWhiteSpace(yrcContent))
        {
            return null;
        }

        string normalized = yrcContent.TrimStart('\uFEFF')
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        int offsetMs = 0;
        string[] rawLines = normalized.Split('\n');
        foreach (string raw in rawLines)
        {
            if (LyricAligner.TryParseOffsetTag(raw.Trim(), out int parsedOffset))
            {
                offsetMs = parsedOffset;
            }
        }

        var parsedLines = new List<LyricLine>();

        foreach (string rawLine in rawLines)
        {
            string line = rawLine.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string trimmed = line.TrimStart();
            if (LyricAligner.TryParseOffsetTag(trimmed, out _))
            {
                continue;
            }

            if (LyricAligner.TryParseNeteaseCreditJsonLine(trimmed, out long creditTs, out string creditText))
            {
                if (creditTs >= 0 && !string.IsNullOrWhiteSpace(creditText))
                {
                    long adjTs = LyricAligner.ApplyOffset(creditTs, offsetMs);
                    parsedLines.Add(new LyricLine(creditText, adjTs, null, Array.Empty<LyricSyllable>()));
                }

                continue;
            }

            if (TryParseYrcLine(trimmed, offsetMs, out LyricLine? yrcLine) && yrcLine is not null)
            {
                parsedLines.Add(yrcLine);
            }
        }

        if (parsedLines.Count == 0)
        {
            return null;
        }

        var translations = LyricAligner.ParseOverlayText(translationLrc);
        var romanizations = LyricAligner.ParseOverlayText(romanizationLrc);
        return LyricAligner.FinalizeDocument(source, parsedLines, translations, romanizations);
    }

    private static bool TryParseYrcLine(string line, int offsetMs, out LyricLine? result)
    {
        result = null;
        if (!line.StartsWith('['))
        {
            return false;
        }

        int closeBracket = line.IndexOf(']');
        if (closeBracket <= 1)
        {
            return false;
        }

        ReadOnlySpan<char> headerSpan = line.AsSpan(1, closeBracket - 1);
        int commaIdx = headerSpan.IndexOf(',');
        if (commaIdx <= 0)
        {
            return false;
        }

        if (!long.TryParse(headerSpan[..commaIdx], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rawLineStart) ||
            !long.TryParse(headerSpan[(commaIdx + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rawLineDur))
        {
            return false;
        }

        if (!LyricAligner.TryApplyOffsetDuration(rawLineStart, rawLineDur, offsetMs, out long lineStartMs, out long lineEndMs))
        {
            return false;
        }

        ReadOnlySpan<char> body = line.AsSpan(closeBracket + 1);
        var textBuilder = new StringBuilder(body.Length);
        var syllables = new List<LyricSyllable>();

        int idx = 0;
        while (idx < body.Length)
        {
            if (TryReadWordTag(body, idx, out long wRawStart, out long wRawDur, out int afterTagIdx))
            {
                int textStartInSpan = afterTagIdx;
                int scan = afterTagIdx;
                while (scan < body.Length)
                {
                    if (body[scan] == '(' && TryReadWordTag(body, scan, out _, out _, out _))
                    {
                        break;
                    }

                    scan++;
                }

                ReadOnlySpan<char> wordSlice = body.Slice(textStartInSpan, scan - textStartInSpan);
                if (!wordSlice.IsEmpty &&
                    LyricAligner.TryApplyOffsetDuration(wRawStart, wRawDur, offsetMs, out long wordStart, out long wordEnd))
                {
                    int charStart = textBuilder.Length;
                    textBuilder.Append(wordSlice);
                    syllables.Add(new LyricSyllable(charStart, wordSlice.Length, wordStart, wordEnd));
                }

                idx = scan;
            }
            else
            {
                // Plain text before first word tag (rare fallback)
                textBuilder.Append(body[idx]);
                idx++;
            }
        }

        string fullText = textBuilder.ToString();
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return false;
        }

        if (syllables.Count > 0)
        {
            lineStartMs = Math.Min(lineStartMs, syllables[0].StartMs);
            lineEndMs = Math.Max(lineEndMs, syllables[^1].EndMs);
        }

        result = new LyricLine(
            Text: fullText,
            StartMs: lineStartMs,
            EndMs: lineEndMs,
            Syllables: syllables);
        return true;
    }

    private static bool TryReadWordTag(
        ReadOnlySpan<char> span,
        int openParenIndex,
        out long wordStartMs,
        out long wordDurMs,
        out int nextIndex)
    {
        wordStartMs = 0;
        wordDurMs = 0;
        nextIndex = openParenIndex;

        if (openParenIndex >= span.Length || span[openParenIndex] != '(')
        {
            return false;
        }

        int closeParen = span[openParenIndex..].IndexOf(')');
        if (closeParen <= 3)
        {
            return false;
        }

        ReadOnlySpan<char> inner = span.Slice(openParenIndex + 1, closeParen - 1);
        int firstComma = inner.IndexOf(',');
        if (firstComma <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> firstPart = inner[..firstComma];
        ReadOnlySpan<char> remainder = inner[(firstComma + 1)..];
        int secondComma = remainder.IndexOf(',');
        ReadOnlySpan<char> secondPart = secondComma >= 0 ? remainder[..secondComma] : remainder;

        // Verify remaining fields (if any, e.g. ",0" or ",0,0") are numeric so literal "(2024, Live)" isn't misparsed.
        if (secondComma >= 0)
        {
            ReadOnlySpan<char> tail = remainder[(secondComma + 1)..];
            for (int i = 0; i < tail.Length; i++)
            {
                char c = tail[i];
                if (!char.IsAsciiDigit(c) && c != ',' && c != '-')
                {
                    return false;
                }
            }
        }

        if (!long.TryParse(firstPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out wordStartMs) ||
            !long.TryParse(secondPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out wordDurMs))
        {
            return false;
        }

        nextIndex = openParenIndex + closeParen + 1;
        return true;
    }
}
