#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Sill.Contracts;
using Sill.Core.Lyrics.Crypto;

namespace Sill.Core.Lyrics.Parsers;

/// <summary>
/// Clean-room QQ Music <c>QRC</c> parser supporting encrypted hex/binary 3DES+zlib payloads,
/// <c>&lt;qqlyric&gt;</c> CDATA envelopes, resilient <c>LyricContent="..."</c> XML extraction,
/// <c>[lineStart,lineDur]word(wStart,wDur)</c> syllable timing, <c>ts</c> translation, and <c>roma</c> romanization.
/// </summary>
public static class QrcParser
{
    public static LyricDocument? Parse(
        string? qrcPayloadOrXml,
        SourceRef source,
        string? translationPayload = null,
        string? romanizationPayload = null)
    {
        if (string.IsNullOrWhiteSpace(qrcPayloadOrXml))
        {
            return null;
        }

        string trimmed = qrcPayloadOrXml.TrimStart('\uFEFF').Trim();

        // Envelope 1: Full <qqlyric> download response containing <content>, <contentts>, <contentroma> CDATA sections.
        if (trimmed.Contains("<content", StringComparison.OrdinalIgnoreCase) &&
            ExtractCdataByTagPrefix(trimmed, "content") is { } hexMain)
        {
            translationPayload ??= ExtractCdataByTagPrefix(trimmed, "contentts");
            romanizationPayload ??= ExtractCdataByTagPrefix(trimmed, "contentroma");
            trimmed = QrcDecrypter.DecryptHex(hexMain) ?? hexMain;
        }
        else if (LooksLikeHex(trimmed))
        {
            if (QrcDecrypter.DecryptHex(trimmed) is { } decrypted)
            {
                trimmed = decrypted;
            }
        }

        bool extractedFromXmlAttribute = TryExtractQrcLyricContent(trimmed, out string? extracted) && !string.IsNullOrWhiteSpace(extracted);
        string bodyText = extractedFromXmlAttribute
            ? extracted!
            : LyricAligner.UnescapeEntities(trimmed);

        bodyText = bodyText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        string? resolvedTrans = DecodeOptionalQrcOverlay(translationPayload);
        string? resolvedRoma = DecodeOptionalQrcOverlay(romanizationPayload);

        int offsetMs = 0;
        var parsedLines = new List<LyricLine>();

        foreach (string rawLine in bodyText.Split('\n'))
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

            if (TryParseQrcLine(line, offsetMs, out LyricLine? qrcLine) && qrcLine is not null)
            {
                parsedLines.Add(qrcLine);
            }
        }

        if (parsedLines.Count == 0)
        {
            return null;
        }

        var transOverlay = LyricAligner.ParseOverlayText(resolvedTrans);
        var romaOverlay = LyricAligner.ParseOverlayText(resolvedRoma);
        return LyricAligner.FinalizeDocument(source, parsedLines, transOverlay, romaOverlay);
    }

    public static LyricDocument? ParseEncryptedBytes(
        ReadOnlySpan<byte> rawQrcBytes,
        SourceRef source,
        string? translationPayload = null,
        string? romanizationPayload = null)
    {
        if (rawQrcBytes.IsEmpty)
        {
            return null;
        }

        string? decrypted = QrcDecrypter.DecryptBytes(rawQrcBytes);
        if (decrypted is null)
        {
            // Fallback: file on disk might already be plain UTF-8 QRC/XML text.
            try
            {
                decrypted = Encoding.UTF8.GetString(rawQrcBytes);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        return Parse(decrypted, source, translationPayload, romanizationPayload);
    }

    /// <summary>
    /// Extracts <c>LyricContent="..."</c> from QQ's <c>&lt;QrcInfos&gt;...&lt;Lyric_1 LyricType="1" LyricContent="..."/&gt;</c>
    /// by skipping quoted attribute interiors when locating the closing tag, without failing when <c>/&gt;</c>,
    /// unescaped <c>&amp;</c>, or unescaped <c>"</c> appear inside lyric lines.
    /// </summary>
    internal static bool TryExtractQrcLyricContent(string xmlOrText, out string? lyricContent)
    {
        lyricContent = null;
        if (!TryFindAttributeValueStart(xmlOrText, "LyricContent", out int valueStart, out char openQuote))
        {
            return false;
        }

        int lyricClosingQuote = -1;
        char activeQuote = openQuote;

        for (int i = valueStart; i < xmlOrText.Length; i++)
        {
            char ch = xmlOrText[i];
            if (activeQuote != '\0')
            {
                if (ch == activeQuote)
                {
                    if (lyricClosingQuote < 0)
                    {
                        if (IsLikelyAttributeClosingQuote(xmlOrText, i))
                        {
                            lyricClosingQuote = i;
                            activeQuote = '\0';
                        }
                    }
                    else
                    {
                        activeQuote = '\0';
                    }
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                activeQuote = ch;
                continue;
            }

            if (ch == '/' && i + 1 < xmlOrText.Length && xmlOrText[i + 1] == '>')
            {
                if (lyricClosingQuote >= valueStart)
                {
                    lyricContent = LyricAligner.UnescapeEntities(xmlOrText[valueStart..lyricClosingQuote]);
                    return true;
                }

                return false;
            }

            if (ch == '>')
            {
                if (lyricClosingQuote >= valueStart)
                {
                    lyricContent = LyricAligner.UnescapeEntities(xmlOrText[valueStart..lyricClosingQuote]);
                    return true;
                }

                return false;
            }
        }

        return false;
    }

    private static bool TryFindAttributeValueStart(
        string text,
        string attrName,
        out int valueStart,
        out char quoteChar)
    {
        valueStart = -1;
        quoteChar = '\0';
        int searchPos = 0;

        while (searchPos < text.Length)
        {
            int idx = text.IndexOf(attrName, searchPos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            bool validBoundaryBefore = idx == 0 || char.IsWhiteSpace(text[idx - 1]);
            int cursor = idx + attrName.Length;
            if (validBoundaryBefore)
            {
                while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
                {
                    cursor++;
                }

                if (cursor < text.Length && text[cursor] == '=')
                {
                    cursor++;
                    while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
                    {
                        cursor++;
                    }

                    if (cursor < text.Length && text[cursor] is '"' or '\'')
                    {
                        quoteChar = text[cursor];
                        valueStart = cursor + 1;
                        return true;
                    }
                }
            }

            searchPos = idx + attrName.Length;
        }

        return false;
    }

    private static bool IsLikelyAttributeClosingQuote(string text, int quoteIdx)
    {
        int k = quoteIdx + 1;
        while (k < text.Length && char.IsWhiteSpace(text[k]))
        {
            k++;
        }

        if (k >= text.Length)
        {
            return false;
        }

        if (text[k] == '/' && k + 1 < text.Length && text[k + 1] == '>')
        {
            int afterClose = k + 2;
            while (afterClose < text.Length && char.IsWhiteSpace(text[afterClose]))
            {
                afterClose++;
            }

            return afterClose >= text.Length || text[afterClose] == '<';
        }

        if (text[k] == '>')
        {
            return text.IndexOf("</Lyric", k + 1, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        return k > quoteIdx + 1 && IsXmlAttributeStart(text, k);
    }

    private static bool IsXmlAttributeStart(string text, int startIdx)
    {
        char first = text[startIdx];
        if (!char.IsLetter(first) && first is not '_' and not ':')
        {
            return false;
        }

        int i = startIdx + 1;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ':')
            {
                i++;
                continue;
            }

            break;
        }

        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        if (i >= text.Length || text[i] != '=')
        {
            return false;
        }

        i++;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        return i < text.Length && text[i] is '"' or '\'';
    }

    internal static string? ExtractCdataByTagPrefix(string xml, string tagName)
    {
        // Match exact tag opening "<content " or "<content>" (avoid matching "<contentts" when searching "content").
        int pos = 0;
        while (pos < xml.Length)
        {
            int idx = xml.IndexOf($"<{tagName}", pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return null;
            }

            int afterName = idx + 1 + tagName.Length;
            if (afterName < xml.Length && (char.IsWhiteSpace(xml[afterName]) || xml[afterName] == '>'))
            {
                int tagEnd = xml.IndexOf($"</{tagName}>", afterName, StringComparison.OrdinalIgnoreCase);
                int limit = tagEnd > afterName ? tagEnd : xml.Length;
                const string cdataOpen = "<![CDATA[";
                int cdataStart = xml.IndexOf(cdataOpen, afterName, StringComparison.Ordinal);
                if (cdataStart >= 0 && cdataStart < limit)
                {
                    cdataStart += cdataOpen.Length;
                    int cdataEnd = xml.IndexOf("]]>", cdataStart, StringComparison.Ordinal);
                    if (cdataEnd >= cdataStart && cdataEnd <= limit)
                    {
                        string val = xml[cdataStart..cdataEnd].Trim();
                        return val.Length > 0 ? val : null;
                    }
                }
            }

            pos = afterName;
        }

        return null;
    }

    private static string? DecodeOptionalQrcOverlay(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        string trimmed = payload.Trim();
        if (LooksLikeHex(trimmed) && QrcDecrypter.DecryptHex(trimmed) is { } decrypted)
        {
            return decrypted;
        }

        return trimmed;
    }

    private static bool TryParseQrcLine(string line, int offsetMs, out LyricLine? result)
    {
        result = null;
        long? lineStartMs = null;
        long? lineEndMs = null;
        ReadOnlySpan<char> body = line.AsSpan();

        if (body.StartsWith("[", StringComparison.Ordinal))
        {
            int closeBracket = body.IndexOf(']');
            if (closeBracket <= 1)
            {
                return false;
            }

            ReadOnlySpan<char> header = body.Slice(1, closeBracket - 1);
            int comma = header.IndexOf(',');
            if (comma <= 0)
            {
                // Metadata tag like [ti:...], [ar:...], [al:...] -> ignore
                return false;
            }

            if (!long.TryParse(header[..comma], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rawStart) ||
                !long.TryParse(header[(comma + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rawDur))
            {
                return false;
            }

            if (!LyricAligner.TryApplyOffsetDuration(rawStart, rawDur, offsetMs, out long adjLineStart, out long adjLineEnd))
            {
                return false;
            }
            lineStartMs = adjLineStart;
            lineEndMs = adjLineEnd;
            body = body[(closeBracket + 1)..];
        }

        // QRC word syntax: wordText(wordStart,wordDur)
        var textBuilder = new StringBuilder(body.Length);
        var syllables = new List<LyricSyllable>();
        int wordTextStart = 0;
        int scan = 0;

        while (scan < body.Length)
        {
            if (body[scan] == '(' &&
                TryReadQrcTrailingTiming(body, scan, out long wRawStart, out long wRawDur, out int afterCloseIdx))
            {
                ReadOnlySpan<char> wordSlice = body.Slice(wordTextStart, scan - wordTextStart);
                if (!wordSlice.IsEmpty &&
                    LyricAligner.TryApplyOffsetDuration(wRawStart, wRawDur, offsetMs, out long wStart, out long wEnd))
                {
                    int startIdx = textBuilder.Length;
                    textBuilder.Append(wordSlice);
                    syllables.Add(new LyricSyllable(startIdx, wordSlice.Length, wStart, wEnd));
                }

                scan = afterCloseIdx;
                wordTextStart = afterCloseIdx;
                continue;
            }

            scan++;
        }

        if (wordTextStart < body.Length)
        {
            textBuilder.Append(body[wordTextStart..]);
        }

        string fullText = textBuilder.ToString();
        if (string.IsNullOrWhiteSpace(fullText))
        {
            return false;
        }

        if (syllables.Count > 0)
        {
            lineStartMs = lineStartMs.HasValue
                ? Math.Min(lineStartMs.Value, syllables[0].StartMs)
                : syllables[0].StartMs;
            lineEndMs = lineEndMs.HasValue
                ? Math.Max(lineEndMs.Value, syllables[^1].EndMs)
                : syllables[^1].EndMs;
        }

        if (!lineStartMs.HasValue && syllables.Count == 0)
        {
            return false;
        }

        result = new LyricLine(
            Text: fullText,
            StartMs: lineStartMs,
            EndMs: lineEndMs,
            Syllables: syllables);
        return true;
    }

    private static bool TryReadQrcTrailingTiming(
        ReadOnlySpan<char> span,
        int openParenIdx,
        out long startMs,
        out long durMs,
        out int afterCloseIdx)
    {
        startMs = 0;
        durMs = 0;
        afterCloseIdx = openParenIdx;

        int relClose = span[openParenIdx..].IndexOf(')');
        if (relClose <= 3)
        {
            return false;
        }

        ReadOnlySpan<char> inner = span.Slice(openParenIdx + 1, relClose - 1);
        int comma = inner.IndexOf(',');
        if (comma <= 0 || inner[(comma + 1)..].IndexOf(',') >= 0)
        {
            return false;
        }

        if (!long.TryParse(inner[..comma], NumberStyles.Integer, CultureInfo.InvariantCulture, out startMs) ||
            !long.TryParse(inner[(comma + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out durMs))
        {
            return false;
        }

        afterCloseIdx = openParenIdx + relClose + 1;
        return true;
    }

    private static bool LooksLikeHex(string text)
    {
        if (text.Length < 16 || (text.Length & 1) != 0)
        {
            return false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (!Uri.IsHexDigit(text[i]))
            {
                return false;
            }
        }

        return true;
    }
}
