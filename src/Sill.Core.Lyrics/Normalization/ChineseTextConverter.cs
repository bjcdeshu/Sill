#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Sill.Contracts;

namespace Sill.Core.Lyrics.Normalization;

/// <summary>
/// Inbox Win32 <c>kernel32!LCMapStringEx</c> Simplified Chinese conversion and linguistic match folding.
/// Zero external DLL or proprietary Visual Studio International Pack dependencies.
/// </summary>
public static class ChineseTextConverter
{
    private const string ZhCnLocale = "zh-CN";
    private const uint LcmapLowercase = 0x0000_0100;
    private const uint LcmapLinguisticCasing = 0x0100_0000;
    private const uint LcmapSimplifiedChinese = 0x0200_0000;
    private const uint LcmapTraditionalChinese = 0x0400_0000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern unsafe int LCMapStringEx(
        string lpLocaleName,
        uint dwMapFlags,
        char* lpSrcStr,
        int cchSrc,
        char* lpDestStr,
        int cchDest,
        IntPtr lpVersionInformation,
        IntPtr lpReserved,
        IntPtr sortHandle);

    /// <summary>
    /// Converts Traditional Chinese characters to Simplified Chinese while preserving Latin casing and punctuation.
    /// </summary>
    public static string ToSimplifiedChinese(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Fast-path: pure ASCII strings cannot contain CJK ideographs.
        bool hasNonAscii = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] > 0x7F)
            {
                hasNonAscii = true;
                break;
            }
        }

        if (!hasNonAscii)
        {
            return text;
        }

        return MapString(text, LcmapSimplifiedChinese);
    }

    /// <summary>
    /// Converts Simplified Chinese characters to Traditional Chinese (used only for testing / diagnostics).
    /// </summary>
    internal static string ToTraditionalChinese(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return MapString(text, LcmapTraditionalChinese);
    }

    /// <summary>
    /// Folds text into a canonical Simplified Chinese + linguistic-lowercased NFKC form for S2T/T2S matching.
    /// </summary>
    public static string FoldForMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string normalized = text.Normalize(NormalizationForm.FormKC);
        // Combined LCMAP_SIMPLIFIED_CHINESE | LCMAP_LOWERCASE | LCMAP_LINGUISTIC_CASING if supported by OS,
        // with deterministic two-step fallback if flags are rejected.
        string simplifiedAndCased = TryMapString(
            normalized,
            LcmapSimplifiedChinese | LcmapLowercase | LcmapLinguisticCasing,
            out string? combined)
            ? combined!
            : MapString(MapString(normalized, LcmapSimplifiedChinese), LcmapLowercase | LcmapLinguisticCasing);

        return simplifiedAndCased;
    }

    /// <summary>
    /// Applies Simplified Chinese display conversion across a <see cref="LyricDocument"/> while keeping
    /// every <see cref="LyricSyllable"/> character offset and length strictly valid.
    /// </summary>
    public static LyricDocument ConvertDocumentToSimplified(LyricDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (document.Lines.Count == 0)
        {
            return document;
        }

        var convertedLines = new List<LyricLine>(document.Lines.Count);
        bool anyChanged = false;

        foreach (LyricLine line in document.Lines)
        {
            string? convertedTranslation = line.Translation is { Length: > 0 } trans
                ? ToSimplifiedChinese(trans)
                : line.Translation;

            if (line.Syllables.Count == 0)
            {
                string convertedText = ToSimplifiedChinese(line.Text);
                if (!string.Equals(convertedText, line.Text, StringComparison.Ordinal) ||
                    !string.Equals(convertedTranslation, line.Translation, StringComparison.Ordinal))
                {
                    anyChanged = true;
                    convertedLines.Add(line with
                    {
                        Text = convertedText,
                        Translation = convertedTranslation
                    });
                }
                else
                {
                    convertedLines.Add(line);
                }

                continue;
            }

            // Convert piecewise along syllable boundaries so StartIndex/Length remain 100% aligned
            // even if an uncommon compatibility ideograph changes UTF-16 code unit count.
            var sb = new StringBuilder(line.Text.Length);
            var newSyllables = new List<LyricSyllable>(line.Syllables.Count);
            int cursor = 0;

            foreach (LyricSyllable syl in line.Syllables)
            {
                int safeStart = Math.Clamp(syl.StartIndex, cursor, line.Text.Length);
                if (safeStart > cursor)
                {
                    sb.Append(ToSimplifiedChinese(line.Text.Substring(cursor, safeStart - cursor)));
                }

                int safeLen = Math.Clamp(syl.Length, 0, line.Text.Length - safeStart);
                string piece = safeLen > 0 ? ToSimplifiedChinese(line.Text.Substring(safeStart, safeLen)) : string.Empty;
                int newStart = sb.Length;
                sb.Append(piece);
                newSyllables.Add(new LyricSyllable(newStart, piece.Length, syl.StartMs, syl.EndMs));
                cursor = safeStart + safeLen;
            }

            if (cursor < line.Text.Length)
            {
                sb.Append(ToSimplifiedChinese(line.Text[cursor..]));
            }

            string rebuilt = sb.ToString();
            bool syllablesChanged = false;
            for (int i = 0; i < newSyllables.Count; i++)
            {
                if (newSyllables[i] != line.Syllables[i])
                {
                    syllablesChanged = true;
                    break;
                }
            }

            if (syllablesChanged ||
                !string.Equals(rebuilt, line.Text, StringComparison.Ordinal) ||
                !string.Equals(convertedTranslation, line.Translation, StringComparison.Ordinal))
            {
                anyChanged = true;
                convertedLines.Add(line with
                {
                    Text = rebuilt,
                    Syllables = newSyllables,
                    Translation = convertedTranslation
                });
            }
            else
            {
                convertedLines.Add(line);
            }
        }

        return anyChanged
            ? document with { Lines = convertedLines }
            : document;
    }

    private static string MapString(string input, uint flags)
    {
        return TryMapString(input, flags, out string? mapped) && mapped is not null
            ? mapped
            : input.ToLowerInvariant();
    }

    private static unsafe bool TryMapString(string input, uint flags, out string? result)
    {
        if (input.Length == 0)
        {
            result = string.Empty;
            return true;
        }

        fixed (char* srcPtr = input)
        {
            if (input.Length <= 512)
            {
                int cap = input.Length * 2 + 8;
                char* stackBuf = stackalloc char[cap];
                int written = LCMapStringEx(
                    ZhCnLocale,
                    flags,
                    srcPtr,
                    input.Length,
                    stackBuf,
                    cap,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero);

                if (written > 0)
                {
                    result = new string(stackBuf, 0, written);
                    return true;
                }
            }

            int required = LCMapStringEx(
                ZhCnLocale,
                flags,
                srcPtr,
                input.Length,
                null,
                0,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);

            if (required <= 0)
            {
                result = null;
                return false;
            }

            char[] buffer = new char[required];
            fixed (char* dstPtr = buffer)
            {
                int written = LCMapStringEx(
                    ZhCnLocale,
                    flags,
                    srcPtr,
                    input.Length,
                    dstPtr,
                    required,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero);

                if (written <= 0)
                {
                    result = null;
                    return false;
                }

                result = new string(buffer, 0, written);
                return true;
            }
        }
    }
}
