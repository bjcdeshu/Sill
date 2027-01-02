#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Sill.Contracts;

namespace Sill.Core.Media;

public readonly record struct SessionCandidate(
    string SessionId,
    string AppId,
    string DisplayName,
    PlayState State,
    bool HasTrackMetadata,
    bool HasReportedTimeline,
    bool IsSystemCurrent);

public static class WildcardMatcher
{
    public static bool IsMatch(string? input, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        ReadOnlySpan<char> text = input.AsSpan().Trim();
        ReadOnlySpan<char> pat = pattern.AsSpan().Trim();

        bool hasWildcard = pat.IndexOfAny('*', '?') >= 0;
        if (!hasWildcard)
        {
            if (text.Equals(pat, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Match stem or executable filename when caller specifies e.g. "cloudmusic" or "cloudmusic.exe"
            ReadOnlySpan<char> fileName = GetAppLeaf(text);
            if (fileName.Equals(pat, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            ReadOnlySpan<char> stem = Path.GetFileNameWithoutExtension(fileName);
            ReadOnlySpan<char> patStem = Path.GetFileNameWithoutExtension(pat);
            return !stem.IsEmpty && stem.Equals(patStem, StringComparison.OrdinalIgnoreCase);
        }

        return GlobMatch(text, pat);
    }

    private static ReadOnlySpan<char> GetAppLeaf(ReadOnlySpan<char> appId)
    {
        int slash = appId.LastIndexOfAny('\\', '/');
        if (slash >= 0 && slash + 1 < appId.Length)
        {
            appId = appId[(slash + 1)..];
        }

        int bang = appId.IndexOf('!');
        if (bang > 0)
        {
            appId = appId[..bang];
        }

        return appId;
    }

    private static bool GlobMatch(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        int ti = 0;
        int pi = 0;
        int starPi = -1;
        int starTi = 0;

        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(text[ti])))
            {
                ti++;
                pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starPi = pi++;
                starTi = ti;
            }
            else if (starPi >= 0)
            {
                pi = starPi + 1;
                ti = ++starTi;
            }
            else
            {
                return false;
            }
        }

        while (pi < pattern.Length && pattern[pi] == '*')
        {
            pi++;
        }

        return pi == pattern.Length;
    }
}

public static class TrackIdentity
{
    private static readonly string[] MultiArtistSeparators = [" / ", "、", "; ", "；"];

    public static IReadOnlyList<string> SplitArtists(string? rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist))
        {
            return Array.Empty<string>();
        }

        string trimmed = rawArtist.Trim();
        foreach (string sep in MultiArtistSeparators)
        {
            if (trimmed.Contains(sep, StringComparison.Ordinal))
            {
                string[] parts = trimmed.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length > 1)
                {
                    return parts;
                }
            }
        }

        // NetEase occasionally uses compact "A/B" without spaces (preserve known single-act slashes like AC/DC)
        if (trimmed.Contains('/', StringComparison.Ordinal) &&
            !trimmed.Equals("AC/DC", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Equals("99/100", StringComparison.OrdinalIgnoreCase))
        {
            string[] slashParts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (slashParts.Length > 1)
            {
                return slashParts;
            }
        }

        return new[] { trimmed };
    }

    public static TrackKey CreateKey(string? title, IReadOnlyList<string>? artists)
    {
        string normTitle = NormalizeToken(title);
        if (normTitle.Length == 0)
        {
            return new TrackKey(string.Empty);
        }

        string joinedArtist = artists is { Count: > 0 }
            ? string.Join("/", artists)
            : string.Empty;
        string normArtist = NormalizeToken(joinedArtist);
        return new TrackKey($"{normTitle}|{normArtist}");
    }

    private static string NormalizeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string normalized = value.Trim().Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(normalized.Length);
        bool prevSpace = false;
        foreach (char c in normalized)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(c));
                prevSpace = false;
            }
        }

        return sb.ToString().Trim();
    }
}

public static class SessionSelector
{
    private static readonly string[] BuiltInBlockedPatterns =
    [
        "*QuarkCloudDrive*",
        "*WeChatAppEx*",
        "*Telegram*",
        "*OpenAI.Codex*",
        "*Claude*",
        "*Grok*",
        "*minimax*",
        "*wikiadmin*",
        "*无畏契约*",
        "*Valorant*",
        "*msedgewebview2*"
    ];

    private static readonly string[] DefaultMusicPriorityPatterns =
    [
        "cloudmusic*",
        "*NetEase*",
        "*AppleMusic*",
        "*Spotify*",
        "*QQMusic*",
        "*YouTube Music*",
        "*MusicBee*",
        "*foobar2000*",
        "*PotPlayer*",
        "*ZuneMusic*"
    ];

    private static readonly string[] BrowserPatterns =
    [
        "chrome.exe",
        "*Google.Chrome*",
        "*Chrome*",
        "msedge.exe",
        "*Microsoft.MicrosoftEdge*",
        "*MSEdge*",
        "firefox.exe",
        "*Firefox*",
        "brave.exe",
        "*Brave*",
        "vivaldi.exe",
        "*Vivaldi*",
        "opera.exe",
        "*Opera*",
        "arc.exe"
    ];

    public static bool IsSessionAllowed(string? appId, string? displayName, MediaSettings settings)
    {
        if (string.IsNullOrWhiteSpace(appId) && string.IsNullOrWhiteSpace(displayName))
        {
            return false;
        }

        // 1. Pinned app explicitly chosen by user wins unless explicitly denied in AppRules
        bool isPinned = !string.IsNullOrWhiteSpace(settings.PinnedAppId) &&
                        MatchesIdentity(appId, displayName, settings.PinnedAppId);

        // 2. Explicit user AppRules take precedence over built-in heuristics
        if (settings.AppRules is { Count: > 0 })
        {
            foreach (PlayerRule rule in settings.AppRules)
            {
                if (MatchesIdentity(appId, displayName, rule.AppPattern))
                {
                    if (rule.SessionRule == RuleAction.Deny)
                    {
                        return false;
                    }

                    if (rule.SessionRule == RuleAction.Allow)
                    {
                        return true;
                    }
                }
            }
        }

        if (isPinned)
        {
            return true;
        }

        // 3. Built-in noisy SMTC session blocklist
        foreach (string blocked in BuiltInBlockedPatterns)
        {
            if (MatchesIdentity(appId, displayName, blocked))
            {
                return false;
            }
        }

        // 4. Dedicated music apps (e.g. YouTube Music Desktop / Electron PWA) are allowed even if AllowBrowsers == false
        if (GetMusicPriorityIndex(appId, displayName, settings) < int.MaxValue)
        {
            return true;
        }

        // 5. Generic web browser filter when AllowBrowsers == false
        if (!settings.AllowBrowsers && IsGenericBrowser(appId, displayName))
        {
            return false;
        }

        return true;
    }

    public static int GetMusicPriorityIndex(string? appId, string? displayName, MediaSettings settings)
    {
        IReadOnlyList<string> patterns = settings.PriorityAppPatterns is { Count: > 0 }
            ? settings.PriorityAppPatterns
            : DefaultMusicPriorityPatterns;

        for (int i = 0; i < patterns.Count; i++)
        {
            if (MatchesIdentity(appId, displayName, patterns[i]))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    public static SessionCandidate? SelectBest(
        IReadOnlyList<SessionCandidate> candidates,
        MediaSettings settings,
        string? previousSelectedSessionId = null)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        SessionCandidate? best = null;
        SessionScore bestScore = default;

        foreach (SessionCandidate candidate in candidates)
        {
            if (!IsSessionAllowed(candidate.AppId, candidate.DisplayName, settings))
            {
                continue;
            }

            // Ignore completely empty stopped/unknown sessions so idle background shells don't hijack selection
            if (!candidate.HasTrackMetadata && candidate.State is PlayState.Stopped or PlayState.Unknown)
            {
                continue;
            }

            SessionScore score = ComputeScore(candidate, settings, previousSelectedSessionId);
            if (best is null || score.CompareTo(bestScore) > 0)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return best;
    }

    private static SessionScore ComputeScore(
        SessionCandidate candidate,
        MediaSettings settings,
        string? previousSelectedSessionId)
    {
        bool isPinned = !string.IsNullOrWhiteSpace(settings.PinnedAppId) &&
                        MatchesIdentity(candidate.AppId, candidate.DisplayName, settings.PinnedAppId);

        int stateTier = candidate.State switch
        {
            PlayState.Playing => 3,
            PlayState.Paused => 2,
            PlayState.Stopped => 1,
            _ => 0
        };

        int priorityIndex = GetMusicPriorityIndex(candidate.AppId, candidate.DisplayName, settings);
        bool isSticky = !string.IsNullOrEmpty(previousSelectedSessionId) &&
                        string.Equals(candidate.SessionId, previousSelectedSessionId, StringComparison.Ordinal);

        return new SessionScore(
            IsPinned: isPinned,
            StateTier: stateTier,
            HasMetadata: candidate.HasTrackMetadata,
            InvertedPriorityRank: int.MaxValue - priorityIndex,
            HasReportedTimeline: candidate.HasReportedTimeline,
            IsStickyPrevious: isSticky,
            IsSystemCurrent: candidate.IsSystemCurrent);
    }

    private static bool IsGenericBrowser(string? appId, string? displayName)
    {
        foreach (string pattern in BrowserPatterns)
        {
            if (MatchesIdentity(appId, displayName, pattern))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesIdentity(string? appId, string? displayName, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        return WildcardMatcher.IsMatch(appId, pattern) ||
               WildcardMatcher.IsMatch(displayName, pattern);
    }

    private readonly record struct SessionScore(
        bool IsPinned,
        int StateTier,
        bool HasMetadata,
        int InvertedPriorityRank,
        bool HasReportedTimeline,
        bool IsStickyPrevious,
        bool IsSystemCurrent) : IComparable<SessionScore>
    {
        public int CompareTo(SessionScore other)
        {
            // 1. Explicit pinned app overrides others (as long as it is active/has metadata)
            int cmp = IsPinned.CompareTo(other.IsPinned);
            if (cmp != 0) return cmp;

            // 2. Playing always beats Paused, which beats Stopped/Unknown
            cmp = StateTier.CompareTo(other.StateTier);
            if (cmp != 0) return cmp;

            // 3. Sessions with actual track metadata beat empty sessions
            cmp = HasMetadata.CompareTo(other.HasMetadata);
            if (cmp != 0) return cmp;

            // 4. Music-First priority order (cloudmusic > AppleMusic > Spotify > QQMusic > ... > PotPlayer)
            // Note: When both are Paused, prefer sticky previous session if both are recognized music players
            // or rank by PriorityAppPatterns first? PriorityAppPatterns ensures cloudmusic beats PotPlayer deterministically;
            // within equal priority rank, sticky previous session prevents oscillation.
            cmp = InvertedPriorityRank.CompareTo(other.InvertedPriorityRank);
            if (cmp != 0) return cmp;

            // Prefer a timeline-capable session (e.g. InfLink) over its metadata-only twin.
            cmp = HasReportedTimeline.CompareTo(other.HasReportedTimeline);
            if (cmp != 0) return cmp;

            // Sticky previous session avoids jarring jumps on tie
            cmp = IsStickyPrevious.CompareTo(other.IsStickyPrevious);
            if (cmp != 0) return cmp;

            // 6. OS CurrentSession tie-breaker
            return IsSystemCurrent.CompareTo(other.IsSystemCurrent);
        }
    }
}
