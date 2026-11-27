#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Sill.Contracts;

namespace Sill.Core.Lyrics.Parsers;

/// <summary>
/// Clean-room W3C / Apple Music <c>TTML</c> word-synced &amp; line-synced parser.
/// Enforces a strict <c>maxDepth = 64</c> XML nesting ceiling with iterative traversal so pathological
/// local <c>.ttml</c> files can never trigger <see cref="StackOverflowException"/>.
/// </summary>
public static class TtmlParser
{
    public const int MaxXmlDepth = 64;

    public static LyricDocument? Parse(string? ttmlXml, SourceRef source)
    {
        if (string.IsNullOrWhiteSpace(ttmlXml))
        {
            return null;
        }

        string trimmedXml = ttmlXml.TrimStart('\uFEFF');
        var readerSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            MaxCharactersFromEntities = 1024 * 64,
            MaxCharactersInDocument = 8 * 1024 * 1024
        };

        // Pre-validate XML nesting depth iteratively via streaming XmlReader before building DOM.
        try
        {
            using var preScanString = new StringReader(trimmedXml);
            using var preScanReader = XmlReader.Create(preScanString, readerSettings);
            while (preScanReader.Read())
            {
                if (preScanReader.Depth > MaxXmlDepth)
                {
                    return null;
                }
            }
        }
        catch (XmlException)
        {
            return null;
        }

        XDocument doc;
        try
        {
            using var stringReader = new StringReader(trimmedXml);
            using var xmlReader = XmlReader.Create(stringReader, readerSettings);
            doc = XDocument.Load(xmlReader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return null;
        }

        if (doc.Root is null)
        {
            return null;
        }

        ExtractMetadataMapsIterative(
            doc.Root,
            out Dictionary<string, string> externalTranslations,
            out Dictionary<string, string> externalRomanizations);

        long? bodyDurationMs = null;
        var paragraphElements = new List<XElement>();
        CollectStructuralElementsIterative(doc.Root, ref bodyDurationMs, paragraphElements);

        var parsedLines = new List<LyricLine>();

        foreach (XElement p in paragraphElements)
        {
            string? lineKey = GetAttributeByLocalName(p, "key");
            string? agent = GetAttributeByLocalName(p, "agent");

            long? pStart = TryParseTtmlTime(GetAttributeByLocalName(p, "begin"), out long bMs) ? bMs : null;
            long? pEnd = TryParseTtmlTime(GetAttributeByLocalName(p, "end"), out long eMs) ? eMs : null;
            if (!pEnd.HasValue && pStart.HasValue && TryParseTtmlTime(GetAttributeByLocalName(p, "dur"), out long dMs))
            {
                pEnd = pStart.Value + dMs;
            }

            var mainTokens = new List<CollectedSpanToken>();
            var bgTokens = new List<CollectedSpanToken>();
            var inlineTranslations = new List<string>();
            var inlineRomanizations = new List<string>();

            if (!TryCollectParagraphNodesIterative(
                    p,
                    mainTokens,
                    bgTokens,
                    inlineTranslations,
                    inlineRomanizations))
            {
                return null;
            }

            string? translation = inlineTranslations.Count > 0
                ? string.Join(" ", inlineTranslations)
                : (lineKey is not null && externalTranslations.TryGetValue(lineKey, out string? extTrans) ? extTrans : null);

            string? romanization = inlineRomanizations.Count > 0
                ? string.Join(" ", inlineRomanizations)
                : (lineKey is not null && externalRomanizations.TryGetValue(lineKey, out string? extRoma) ? extRoma : null);

            if (mainTokens.Any(t => t.StartMs.HasValue))
            {
                if (BuildSyllableLine(mainTokens, pStart, pEnd, translation, romanization, agent, isBackground: false) is { } mainLine)
                {
                    parsedLines.Add(mainLine);
                }
            }
            else
            {
                string plainMainText = CollapsePlainParagraphText(mainTokens);
                if (plainMainText.Length == 0 && bgTokens.Count == 0 && inlineTranslations.Count == 0 && inlineRomanizations.Count == 0)
                {
                    plainMainText = NormalizeInlineWhitespace(ExtractTextIterative(p)).Trim();
                }

                if (!string.IsNullOrWhiteSpace(plainMainText))
                {
                    parsedLines.Add(new LyricLine(
                        Text: plainMainText,
                        StartMs: pStart,
                        EndMs: pEnd,
                        Syllables: Array.Empty<LyricSyllable>(),
                        Translation: translation,
                        Romanization: romanization,
                        Agent: agent,
                        IsBackgroundVocal: false));
                }
            }

            if (bgTokens.Count > 0)
            {
                if (bgTokens.Any(t => t.StartMs.HasValue))
                {
                    if (BuildSyllableLine(bgTokens, pStart, pEnd, null, null, agent, isBackground: true) is { } bgLine)
                    {
                        parsedLines.Add(bgLine);
                    }
                }
                else
                {
                    string bgPlain = CollapsePlainParagraphText(bgTokens);
                    if (!string.IsNullOrWhiteSpace(bgPlain))
                    {
                        parsedLines.Add(new LyricLine(
                            Text: bgPlain,
                            StartMs: pStart,
                            EndMs: pEnd,
                            Syllables: Array.Empty<LyricSyllable>(),
                            Translation: null,
                            Romanization: null,
                            Agent: agent,
                            IsBackgroundVocal: true));
                    }
                }
            }
        }

        if (parsedLines.Count == 0)
        {
            return null;
        }

        return LyricAligner.FinalizeDocument(source, parsedLines, explicitDurationMs: bodyDurationMs);
    }

    public static bool TryParseTtmlTime(string? value, out long milliseconds)
    {
        milliseconds = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        ReadOnlySpan<char> span = value.AsSpan().Trim();
        if (span.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            if (double.TryParse(span[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double msVal))
            {
                milliseconds = Math.Max(0, (long)Math.Round(msVal));
                return true;
            }

            return false;
        }

        if (span.EndsWith("s", StringComparison.OrdinalIgnoreCase))
        {
            if (double.TryParse(span[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double secVal))
            {
                milliseconds = Math.Max(0, (long)Math.Round(secVal * 1000.0));
                return true;
            }

            return false;
        }

        if (span.EndsWith("m", StringComparison.OrdinalIgnoreCase))
        {
            if (double.TryParse(span[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double minVal))
            {
                milliseconds = Math.Max(0, (long)Math.Round(minVal * 60_000.0));
                return true;
            }

            return false;
        }

        string[] parts = span.ToString().Split(':');
        if (parts.Length is < 1 or > 3)
        {
            return false;
        }

        if (!double.TryParse(parts[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
        {
            return false;
        }

        long minutes = 0;
        long hours = 0;
        if (parts.Length >= 2 && !long.TryParse(parts[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes))
        {
            return false;
        }

        if (parts.Length == 3 && !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out hours))
        {
            return false;
        }

        double totalMs = ((hours * 3600) + (minutes * 60) + seconds) * 1000.0;
        milliseconds = Math.Max(0, (long)Math.Round(totalMs));
        return true;
    }

    private sealed record CollectedSpanToken(string Text, long? StartMs, long? EndMs);

    private readonly record struct TraversalFrame(IEnumerator<XNode> Enumerator, bool InBgContext, int Depth);

    /// <summary>
    /// Explicit heap-stack traversal of <c>&lt;p&gt;</c> nodes with strict <see cref="MaxXmlDepth"/> guard (zero recursion).
    /// </summary>
    private static bool TryCollectParagraphNodesIterative(
        XElement paragraph,
        List<CollectedSpanToken> mainTokens,
        List<CollectedSpanToken> bgTokens,
        List<string> inlineTranslations,
        List<string> inlineRomanizations)
    {
        var stack = new Stack<TraversalFrame>();
        stack.Push(new TraversalFrame(paragraph.Nodes().GetEnumerator(), InBgContext: false, Depth: 1));

        try
        {
            while (stack.Count > 0)
            {
                TraversalFrame current = stack.Peek();
                if (!current.Enumerator.MoveNext())
                {
                    current.Enumerator.Dispose();
                    stack.Pop();
                    continue;
                }

                XNode node = current.Enumerator.Current;
                if (node is XText textNode)
                {
                    string norm = NormalizeInlineWhitespace(textNode.Value);
                    if (norm.Length > 0)
                    {
                        (current.InBgContext ? bgTokens : mainTokens).Add(new CollectedSpanToken(norm, null, null));
                    }

                    continue;
                }

                if (node is not XElement el)
                {
                    continue;
                }

                if (current.Depth + 1 > MaxXmlDepth)
                {
                    return false;
                }

                if (el.Name.LocalName.Equals("br", StringComparison.OrdinalIgnoreCase))
                {
                    (current.InBgContext ? bgTokens : mainTokens).Add(new CollectedSpanToken(" ", null, null));
                    continue;
                }

                string? role = GetAttributeByLocalName(el, "role");
                if (string.Equals(role, "x-translation", StringComparison.OrdinalIgnoreCase))
                {
                    string tr = NormalizeInlineWhitespace(ExtractTextIterative(el)).Trim();
                    if (tr.Length > 0) inlineTranslations.Add(tr);
                    continue;
                }

                if (string.Equals(role, "x-roman", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(role, "x-pronunciation", StringComparison.OrdinalIgnoreCase))
                {
                    string rm = NormalizeInlineWhitespace(ExtractTextIterative(el)).Trim();
                    if (rm.Length > 0) inlineRomanizations.Add(rm);
                    continue;
                }

                bool nextBg = current.InBgContext || string.Equals(role, "x-bg", StringComparison.OrdinalIgnoreCase);

                bool hasChildTimedSpan = el.Elements().Any(child =>
                    child.Name.LocalName.Equals("span", StringComparison.OrdinalIgnoreCase) &&
                    GetAttributeByLocalName(child, "begin") is not null);

                string? beginAttr = GetAttributeByLocalName(el, "begin");
                if (!hasChildTimedSpan && beginAttr is not null && TryParseTtmlTime(beginAttr, out long spanStart))
                {
                    long spanEnd = spanStart;
                    if (TryParseTtmlTime(GetAttributeByLocalName(el, "end"), out long parsedEnd))
                    {
                        spanEnd = Math.Max(spanStart, parsedEnd);
                    }
                    else if (TryParseTtmlTime(GetAttributeByLocalName(el, "dur"), out long parsedDur))
                    {
                        spanEnd = spanStart + Math.Max(0, parsedDur);
                    }

                    var leafBuilder = new StringBuilder();
                    foreach (XNode child in el.Nodes())
                    {
                        if (child is XText ct)
                        {
                            leafBuilder.Append(NormalizeInlineWhitespace(ct.Value));
                        }
                        else if (child is XElement cel)
                        {
                            string? childRole = GetAttributeByLocalName(cel, "role");
                            if (string.Equals(childRole, "x-translation", StringComparison.OrdinalIgnoreCase))
                            {
                                string tr = NormalizeInlineWhitespace(ExtractTextIterative(cel)).Trim();
                                if (tr.Length > 0) inlineTranslations.Add(tr);
                            }
                            else if (string.Equals(childRole, "x-roman", StringComparison.OrdinalIgnoreCase))
                            {
                                string rm = NormalizeInlineWhitespace(ExtractTextIterative(cel)).Trim();
                                if (rm.Length > 0) inlineRomanizations.Add(rm);
                            }
                            else
                            {
                                leafBuilder.Append(NormalizeInlineWhitespace(ExtractTextIterative(cel)));
                            }
                        }
                    }

                    string tokenText = leafBuilder.ToString();
                    if (tokenText.Length > 0)
                    {
                        (nextBg ? bgTokens : mainTokens).Add(new CollectedSpanToken(tokenText, spanStart, spanEnd));
                    }
                }
                else
                {
                    stack.Push(new TraversalFrame(el.Nodes().GetEnumerator(), nextBg, current.Depth + 1));
                }
            }

            return true;
        }
        finally
        {
            while (stack.Count > 0)
            {
                stack.Pop().Enumerator.Dispose();
            }
        }
    }

    private static void CollectStructuralElementsIterative(
        XElement root,
        ref long? bodyDurationMs,
        List<XElement> paragraphs)
    {
        var stack = new Stack<(IEnumerator<XElement> Enumerator, int Depth)>();
        stack.Push((root.Elements().GetEnumerator(), 1));

        try
        {
            while (stack.Count > 0)
            {
                var (enumerator, depth) = stack.Peek();
                if (!enumerator.MoveNext())
                {
                    enumerator.Dispose();
                    stack.Pop();
                    continue;
                }

                XElement el = enumerator.Current;
                if (el.Name.LocalName.Equals("body", StringComparison.OrdinalIgnoreCase) && !bodyDurationMs.HasValue)
                {
                    if (TryParseTtmlTime(GetAttributeByLocalName(el, "dur"), out long dur))
                    {
                        bodyDurationMs = dur;
                    }
                }

                if (el.Name.LocalName.Equals("p", StringComparison.OrdinalIgnoreCase))
                {
                    paragraphs.Add(el);
                    continue;
                }

                if (depth < MaxXmlDepth)
                {
                    stack.Push((el.Elements().GetEnumerator(), depth + 1));
                }
            }
        }
        finally
        {
            while (stack.Count > 0)
            {
                stack.Pop().Enumerator.Dispose();
            }
        }
    }

    private static void ExtractMetadataMapsIterative(
        XElement root,
        out Dictionary<string, string> translations,
        out Dictionary<string, string> romanizations)
    {
        translations = new Dictionary<string, string>(StringComparer.Ordinal);
        romanizations = new Dictionary<string, string>(StringComparer.Ordinal);

        var stack = new Stack<(IEnumerator<XElement> Enumerator, int Depth)>();
        stack.Push((root.Elements().GetEnumerator(), 1));

        try
        {
            while (stack.Count > 0)
            {
                var (enumerator, depth) = stack.Peek();
                if (!enumerator.MoveNext())
                {
                    enumerator.Dispose();
                    stack.Pop();
                    continue;
                }

                XElement el = enumerator.Current;
                bool isTranslation = el.Name.LocalName.Equals("translation", StringComparison.OrdinalIgnoreCase);
                bool isTranslit = el.Name.LocalName.Equals("transliteration", StringComparison.OrdinalIgnoreCase);

                if (isTranslation || isTranslit)
                {
                    string typeAttr = (GetAttributeByLocalName(el, "type") ?? string.Empty).Trim();
                    string langAttr = (GetAttributeByLocalName(el, "lang") ?? string.Empty).Trim();

                    bool isRoman = isTranslit ||
                                   typeAttr.Equals("pronunciation", StringComparison.OrdinalIgnoreCase) ||
                                   typeAttr.Equals("romaji", StringComparison.OrdinalIgnoreCase) ||
                                   typeAttr.Equals("romanization", StringComparison.OrdinalIgnoreCase) ||
                                   langAttr.Contains("Latn", StringComparison.OrdinalIgnoreCase);

                    if (isRoman || !typeAttr.Equals("replacement", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (XElement textNode in el.Elements().Where(e => e.Name.LocalName.Equals("text", StringComparison.OrdinalIgnoreCase)))
                        {
                            string? key = GetAttributeByLocalName(textNode, "for");
                            if (string.IsNullOrWhiteSpace(key))
                            {
                                continue;
                            }

                            string val = NormalizeInlineWhitespace(ExtractTextIterative(textNode)).Trim();
                            if (val.Length == 0)
                            {
                                continue;
                            }

                            Dictionary<string, string> target = isRoman ? romanizations : translations;
                            if (!target.ContainsKey(key) ||
                                langAttr.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
                                langAttr.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase))
                            {
                                target[key] = val;
                            }
                        }
                    }

                    continue;
                }

                // Only descend outside <body> to keep metadata inspection fast and bounded.
                if (!el.Name.LocalName.Equals("body", StringComparison.OrdinalIgnoreCase) && depth < MaxXmlDepth)
                {
                    stack.Push((el.Elements().GetEnumerator(), depth + 1));
                }
            }
        }
        finally
        {
            while (stack.Count > 0)
            {
                stack.Pop().Enumerator.Dispose();
            }
        }
    }

    private static string ExtractTextIterative(XElement element)
    {
        var sb = new StringBuilder();
        var stack = new Stack<(IEnumerator<XNode> Enumerator, int Depth)>();
        stack.Push((element.Nodes().GetEnumerator(), 1));

        try
        {
            while (stack.Count > 0)
            {
                var (enumerator, depth) = stack.Peek();
                if (!enumerator.MoveNext())
                {
                    enumerator.Dispose();
                    stack.Pop();
                    continue;
                }

                XNode node = enumerator.Current;
                if (node is XText xt)
                {
                    sb.Append(xt.Value);
                }
                else if (node is XElement childEl && depth < MaxXmlDepth)
                {
                    stack.Push((childEl.Nodes().GetEnumerator(), depth + 1));
                }
            }
        }
        finally
        {
            while (stack.Count > 0)
            {
                stack.Pop().Enumerator.Dispose();
            }
        }

        return sb.ToString();
    }

    private static LyricLine? BuildSyllableLine(
        List<CollectedSpanToken> tokens,
        long? pStart,
        long? pEnd,
        string? translation,
        string? romanization,
        string? agent,
        bool isBackground)
    {
        var sb = new StringBuilder();
        var syllables = new List<LyricSyllable>();

        foreach (CollectedSpanToken token in tokens)
        {
            if (token.StartMs.HasValue)
            {
                string text = syllables.Count == 0 ? token.Text.TrimStart() : token.Text;
                if (text.Length == 0)
                {
                    continue;
                }

                int startIdx = sb.Length;
                sb.Append(text);
                long sMs = token.StartMs.Value;
                long eMs = Math.Max(sMs, token.EndMs ?? sMs);
                syllables.Add(new LyricSyllable(startIdx, text.Length, sMs, eMs));
            }
            else
            {
                if (syllables.Count == 0)
                {
                    string trimmedLead = token.Text.TrimStart();
                    if (trimmedLead.Length > 0)
                    {
                        sb.Append(trimmedLead);
                    }
                }
                else
                {
                    string inter = string.IsNullOrWhiteSpace(token.Text) ? " " : token.Text;
                    sb.Append(inter);
                    LyricSyllable prev = syllables[^1];
                    syllables[^1] = prev with { Length = prev.Length + inter.Length };
                }
            }
        }

        while (sb.Length > 0 && char.IsWhiteSpace(sb[^1]))
        {
            sb.Length--;
        }

        if (sb.Length == 0 || syllables.Count == 0)
        {
            return null;
        }

        for (int i = syllables.Count - 1; i >= 0; i--)
        {
            LyricSyllable syl = syllables[i];
            if (syl.StartIndex >= sb.Length)
            {
                syllables.RemoveAt(i);
            }
            else if (syl.StartIndex + syl.Length > sb.Length)
            {
                syllables[i] = syl with { Length = sb.Length - syl.StartIndex };
            }
        }

        if (syllables.Count == 0)
        {
            return null;
        }

        long lineStart = pStart.HasValue ? Math.Min(pStart.Value, syllables[0].StartMs) : syllables[0].StartMs;
        long lineEnd = pEnd.HasValue ? Math.Max(pEnd.Value, syllables[^1].EndMs) : syllables[^1].EndMs;

        return new LyricLine(
            Text: sb.ToString(),
            StartMs: lineStart,
            EndMs: lineEnd,
            Syllables: syllables,
            Translation: translation,
            Romanization: romanization,
            Agent: agent,
            IsBackgroundVocal: isBackground);
    }

    private static string CollapsePlainParagraphText(List<CollectedSpanToken> tokens)
    {
        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (CollectedSpanToken t in tokens)
        {
            sb.Append(t.Text);
        }

        return NormalizeInlineWhitespace(sb.ToString()).Trim();
    }

    private static string? GetAttributeByLocalName(XElement element, string localName)
    {
        foreach (XAttribute attr in element.Attributes())
        {
            if (attr.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
            {
                return attr.Value;
            }
        }

        return null;
    }

    private static string NormalizeInlineWhitespace(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        bool prevWs = false;
        foreach (char ch in input)
        {
            if (ch is '\r' or '\n' or '\t' or ' ')
            {
                if (!prevWs)
                {
                    sb.Append(' ');
                    prevWs = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevWs = false;
            }
        }

        return sb.ToString();
    }
}
