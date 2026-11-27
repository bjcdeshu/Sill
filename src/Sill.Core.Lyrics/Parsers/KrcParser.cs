#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Sill.Contracts;
using Sill.Core.Lyrics.Crypto;

namespace Sill.Core.Lyrics.Parsers;

/// <summary>
/// Clean-room Kugou <c>KRC</c> parser supporting <c>krc1</c> XOR+zlib encrypted bytes/Base64 or plain KRC text,
/// <c>[lineStart,lineDur]&lt;offset,dur,0&gt;word</c> syllable timing, and embedded <c>[language:...]</c>
/// Base64 JSON translations (<c>type=1</c>) and phonetic romanizations (<c>type=0</c>).
/// </summary>
public static class KrcParser
{
    public static LyricDocument? Parse(string? krcPlainOrBase64, SourceRef source)
    {
        if (string.IsNullOrWhiteSpace(krcPlainOrBase64))
        {
            return null;
        }

        string text = krcPlainOrBase64.TrimStart('\uFEFF').Trim();
        if (!text.Contains('[') && KrcDecrypter.DecryptBase64(text) is { } decryptedFromB64)
        {
            text = decryptedFromB64;
        }

        return ParsePlainKrc(text, source);
    }

    public static LyricDocument? ParseBytes(ReadOnlySpan<byte> krcBytes, SourceRef source)
    {
        if (krcBytes.IsEmpty)
        {
            return null;
        }

        string? plain = KrcDecrypter.DecryptBytes(krcBytes);
        if (plain is null)
        {
            try
            {
                plain = Encoding.UTF8.GetString(krcBytes).TrimStart('\uFEFF');
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        return ParsePlainKrc(plain, source);
    }

    private static LyricDocument? ParsePlainKrc(string krcText, SourceRef source)
    {
        string normalized = krcText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        int offsetMs = 0;
        List<string>? translationsByLine = null;
        List<string>? romanizationsByLine = null;
        var lines = new List<LyricLine>();

        foreach (string rawLine in normalized.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] != '[')
            {
                continue;
            }

            if (LyricAligner.TryParseOffsetTag(line, out int parsedOffset))
            {
                offsetMs = parsedOffset;
                continue;
            }

            if (line.StartsWith("[language:", StringComparison.OrdinalIgnoreCase))
            {
                ExtractEmbeddedLanguageOverlays(line, out translationsByLine, out romanizationsByLine);
                continue;
            }

            if (TryParseKrcTimedLine(line, offsetMs, out LyricLine? parsedLine) && parsedLine is not null)
            {
                lines.Add(parsedLine);
            }
        }

        if (lines.Count == 0)
        {
            return null;
        }

        // Attach line-indexed [language:...] translations and romanizations before sorting/finalizing.
        if (translationsByLine is not null || romanizationsByLine is not null)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                string? trans = (translationsByLine is not null && i < translationsByLine.Count)
                    ? CleanKugouOverlayLine(translationsByLine[i])
                    : null;
                string? roma = (romanizationsByLine is not null && i < romanizationsByLine.Count)
                    ? CleanKugouOverlayLine(romanizationsByLine[i])
                    : null;

                if (trans is not null || roma is not null)
                {
                    lines[i] = lines[i] with
                    {
                        Translation = trans ?? lines[i].Translation,
                        Romanization = roma ?? lines[i].Romanization
                    };
                }
            }
        }

        return LyricAligner.FinalizeDocument(source, lines);
    }

    private static bool TryParseKrcTimedLine(string line, int offsetMs, out LyricLine? result)
    {
        result = null;
        int closeBracket = line.IndexOf(']');
        if (closeBracket <= 1)
        {
            return false;
        }

        ReadOnlySpan<char> header = line.AsSpan(1, closeBracket - 1);
        int comma = header.IndexOf(',');
        if (comma <= 0)
        {
            return false;
        }

        if (!long.TryParse(header[..comma], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rawLineStart) ||
            !long.TryParse(header[(comma + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rawLineDur))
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
            if (body[idx] == '<' && TryReadKrcWordTag(body, idx, out long wordOffsetMs, out long wordDurMs, out int afterTagIdx))
            {
                int scan = afterTagIdx;
                while (scan < body.Length)
                {
                    if (body[scan] == '<' && TryReadKrcWordTag(body, scan, out _, out _, out _))
                    {
                        break;
                    }

                    scan++;
                }

                ReadOnlySpan<char> wordSlice = body.Slice(afterTagIdx, scan - afterTagIdx);
                if (!wordSlice.IsEmpty &&
                    rawLineStart >= 0 &&
                    wordOffsetMs >= 0 &&
                    rawLineStart <= LyricAligner.MaxSaneTimestampMs &&
                    wordOffsetMs <= LyricAligner.MaxSaneTimestampMs)
                {
                    long rawWordStart = rawLineStart + wordOffsetMs;
                    if (LyricAligner.TryApplyOffsetDuration(rawWordStart, wordDurMs, offsetMs, out long wStart, out long wEnd))
                    {
                        int charStart = textBuilder.Length;
                        textBuilder.Append(wordSlice);
                        syllables.Add(new LyricSyllable(charStart, wordSlice.Length, wStart, wEnd));
                    }
                }

                idx = scan;
            }
            else
            {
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

    private static bool TryReadKrcWordTag(
        ReadOnlySpan<char> span,
        int openAngleIdx,
        out long offsetMs,
        out long durationMs,
        out int afterCloseIdx)
    {
        offsetMs = 0;
        durationMs = 0;
        afterCloseIdx = openAngleIdx;

        int relClose = span[openAngleIdx..].IndexOf('>');
        if (relClose <= 3)
        {
            return false;
        }

        ReadOnlySpan<char> inner = span.Slice(openAngleIdx + 1, relClose - 1);
        int firstComma = inner.IndexOf(',');
        if (firstComma <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> firstPart = inner[..firstComma];
        ReadOnlySpan<char> remainder = inner[(firstComma + 1)..];
        int secondComma = remainder.IndexOf(',');
        ReadOnlySpan<char> secondPart = secondComma >= 0 ? remainder[..secondComma] : remainder;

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

        if (!long.TryParse(firstPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out offsetMs) ||
            !long.TryParse(secondPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out durationMs))
        {
            return false;
        }

        afterCloseIdx = openAngleIdx + relClose + 1;
        return true;
    }

    private static void ExtractEmbeddedLanguageOverlays(
        string languageTagLine,
        out List<string>? translations,
        out List<string>? romanizations)
    {
        translations = null;
        romanizations = null;

        int close = languageTagLine.LastIndexOf(']');
        const int prefixLen = 10; // "[language:"
        if (close <= prefixLen)
        {
            return;
        }

        string b64 = languageTagLine[prefixLen..close].Trim();
        byte[] jsonBytes;
        try
        {
            jsonBytes = Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            if (!doc.RootElement.TryGetProperty("content", out JsonElement contentArr) ||
                contentArr.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement entry in contentArr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("type", out JsonElement typeEl) ||
                    !typeEl.TryGetInt32(out int typeCode) ||
                    !entry.TryGetProperty("lyricContent", out JsonElement linesEl) ||
                    linesEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var extracted = new List<string>();
                foreach (JsonElement row in linesEl.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array)
                    {
                        extracted.Add(string.Empty);
                        continue;
                    }

                    if (typeCode == 1)
                    {
                        // Translation row: ["中文翻译"]
                        string val = string.Empty;
                        foreach (JsonElement cell in row.EnumerateArray())
                        {
                            if (cell.ValueKind == JsonValueKind.String)
                            {
                                val = cell.GetString() ?? string.Empty;
                                break;
                            }
                        }

                        extracted.Add(val);
                    }
                    else if (typeCode == 0)
                    {
                        // Phonetic/Romaji row: array of per-syllable tokens ["ki", "mi", " ", "no"]
                        var sb = new StringBuilder();
                        foreach (JsonElement cell in row.EnumerateArray())
                        {
                            if (cell.ValueKind == JsonValueKind.String)
                            {
                                string token = cell.GetString() ?? string.Empty;
                                if (sb.Length > 0 &&
                                    token.Length > 0 &&
                                    !char.IsWhiteSpace(sb[^1]) &&
                                    !char.IsWhiteSpace(token[0]))
                                {
                                    sb.Append(' ');
                                }

                                sb.Append(token);
                            }
                        }

                        extracted.Add(sb.ToString().Trim());
                    }
                }

                if (typeCode == 1 && translations is null)
                {
                    translations = extracted;
                }
                else if (typeCode == 0 && romanizations is null)
                {
                    romanizations = extracted;
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed language JSON metadata; main syllable lines remain valid.
        }
    }

    private static string? CleanKugouOverlayLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed is "//" or "/" ? null : trimmed;
    }
}
