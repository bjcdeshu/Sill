#nullable enable
using System;

namespace Sill.App.Platform;

public static class WildcardPatternMatcher
{
    /// <summary>
    /// Case-insensitive glob matcher supporting '*' and '?' wildcards with zero regex allocations.
    /// </summary>
    public static bool IsMatch(string? input, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        if (pattern == "*")
        {
            return !string.IsNullOrEmpty(input);
        }

        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        ReadOnlySpan<char> text = input.AsSpan();
        ReadOnlySpan<char> pat = pattern.AsSpan();

        int t = 0;
        int p = 0;
        int starIdx = -1;
        int matchIdx = 0;

        while (t < text.Length)
        {
            if (p < pat.Length && (pat[p] == '?' || char.ToUpperInvariant(pat[p]) == char.ToUpperInvariant(text[t])))
            {
                t++;
                p++;
            }
            else if (p < pat.Length && pat[p] == '*')
            {
                starIdx = p;
                matchIdx = t;
                p++;
            }
            else if (starIdx != -1)
            {
                p = starIdx + 1;
                matchIdx++;
                t = matchIdx;
            }
            else
            {
                return false;
            }
        }

        while (p < pat.Length && pat[p] == '*')
        {
            p++;
        }

        return p == pat.Length;
    }
}
