#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Sill.Contracts;

/// <summary>
/// Bottom-anchored or top-anchored Liquid Glass silhouettes (Candidate A flush tab &amp; Candidate B magnetic micro-gap pill).
/// </summary>
public enum GlassShape
{
    FlushBottomTab = 0,
    MicroGapPill = 1
}

/// <summary>
/// Tri-mode island docking anchor on the target monitor.
/// </summary>
public enum IslandDockMode
{
    Bottom = 0,
    Top = 1,
    Floating = 2
}

/// <summary>
/// Unified application &amp; island theme mode ("跟随系统" / "浅色" / "深色").
/// </summary>
public enum ThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

/// <summary>
/// Identifies which UI surface is resolving its effective Light/Dark theme under <see cref="ThemeMode.System"/>.
/// </summary>
public enum ThemeSurface
{
    Island = 0,
    Studio = 1,
    Flyout = 2
}

public enum VanishStyle
{
    SlideIntoBezel = 0,
    OpticalDissolve = 1
}

public enum PauseMode
{
    KeepVisible = 0,
    CollapseCompact = 1,
    HideAfterDelay = 2
}

public enum SecondLineMode
{
    None = 0,
    Translation = 1,
    Romanization = 2,
    NextLyricLine = 3
}

public enum AccentMode
{
    CoverAccent = 0,
    NeutralGlass = 1,
    CustomArgb = 2
}

public enum RuleAction
{
    Default = 0,
    Allow = 1,
    Deny = 2
}

public enum PlayState
{
    Unknown = 0,
    Stopped = 1,
    Paused = 2,
    Playing = 3
}

public enum ClockQuality
{
    Unknown = 0,
    StopwatchAnchored = 1,
    Probed = 2,
    Reported = 3,
    Bridge = 4,
    EventLog = 5
}

public enum LyricProvider
{
    Local = 0,
    NetEase = 1,
    QQMusic = 2,
    Kugou = 3,
    LRCLIB = 4
}

public enum SyncLevel
{
    Plain = 0,
    LineSynced = 1,
    SyllableSynced = 2,
    Instrumental = 3
}

public enum MediaAction
{
    PlayPause = 0,
    Next = 1,
    Previous = 2,
    Seek = 3
}

public enum AppCommandKind
{
    ToggleVisible,
    ToggleInteractiveLock,
    RefreshLyrics,
    OpenSettings,
    OpenLyricSearch,
    ImportLyricifyBaseline,
    Quit,
    OffsetMinus100,
    OffsetPlus100,
    OffsetMinus500,
    OffsetPlus500,
    OffsetReset,
    PlayPause,
    Next,
    Previous,
    ExpandMiniPlayer,
    CollapseMiniPlayer,
    Seek,
    UpdateFloatingPosition,
    ResetFloatingPosition
}

[Flags]
public enum TransportCapabilities
{
    None = 0,
    Play = 1,
    Pause = 2,
    Next = 4,
    Previous = 8,
    Seek = 16
}

[Flags]
public enum SuppressionFlags
{
    None = 0,
    ManualHidden = 1,
    PlayerBlocked = 2,
    FullscreenApp = 4,
    DisplayOff = 8,
    SessionLocked = 16,
    NoActiveTrack = 32,
    PausedTimeout = 64
}

[Flags]
public enum HotModifiers
{
    None = 0,
    Alt = 1,
    Control = 2,
    Shift = 4,
    Win = 8
}

public sealed record TrackKey(string Value);

public sealed record SourceRef(LyricProvider Provider, string Id);

public sealed record TrackMetadata(
    TrackKey Key,
    string Title,
    IReadOnlyList<string> Artists,
    string Album,
    long? DurationMs,
    SourceRef? ExactSource = null,
    string? LocalMediaPath = null,
    SourceRef? NativeRecordingSource = null,
    string? PlaybackInstanceId = null)
{
    public string PrimaryArtist => Artists.Count > 0 ? string.Join(" / ", Artists) : string.Empty;
}

public sealed record ArtworkPayload(
    string IdentityHash,
    string MimeType,
    byte[] EncodedBytes,
    uint? SuggestedAccentArgb = null);

public sealed record SessionSummary(
    string SessionId,
    string AppId,
    string DisplayName,
    PlayState State,
    bool HasReportedTimeline);

public sealed record MediaCommand(MediaAction Action, long? PositionMs = null);

public sealed record AppCommand(
    AppCommandKind Kind,
    long? ArgumentMs = null,
    double? NormalizedX = null,
    double? NormalizedY = null,
    string? MonitorId = null);

/// <summary>
/// Monotonic QPC-anchored playback clock supporting SMTC PLL, stock NetEase time-boxed UIA probe,
/// and zero-timeline Stopwatch fallback (when cloudmusic.exe v3.1.43 reports EndTime == 0).
/// </summary>
public sealed record ClockAnchor(
    long Revision,
    long AtQpc,
    double PositionMs,
    double Rate,
    double SlewRate,
    double SlewForMs,
    PlayState State,
    ClockQuality Quality)
{
    public static ClockAnchor Empty { get; } = new(0, Stopwatch.GetTimestamp(), 0, 0, 0, 0, PlayState.Unknown, ClockQuality.Unknown);

    public bool CanDriveTimedLyrics => Quality != ClockQuality.Unknown;

    public double EvaluateMs(long nowQpc, long? clampDurationMs = null)
    {
        double dtMs = State == PlayState.Playing
            ? Math.Max(0.0, (nowQpc - AtQpc) * 1000.0 / Stopwatch.Frequency)
            : 0.0;
        double pos = PositionMs + dtMs * Rate + Math.Min(dtMs, Math.Max(0.0, SlewForMs)) * SlewRate;
        return Math.Max(0.0, clampDurationMs.HasValue && clampDurationMs.Value > 0
            ? Math.Min(pos, clampDurationMs.Value)
            : pos);
    }
}

public sealed record MediaSnapshot(
    long Generation,
    string? SelectedSessionId,
    string? AppId,
    TrackMetadata? Track,
    ArtworkPayload? Cover,
    ClockAnchor Clock,
    TransportCapabilities Controls,
    IReadOnlyList<SessionSummary> Sessions)
{
    public static MediaSnapshot Empty { get; } = new(
        0, null, null, null, null, ClockAnchor.Empty, TransportCapabilities.None, Array.Empty<SessionSummary>());
}

/// <summary>
/// Normalized [0..1] perceptual audio spectrum frame (5 symmetric bars by default).
/// </summary>
public sealed record SpectrumFrame(
    long AtQpc,
    int BandCount,
    float B0,
    float B1,
    float B2,
    float B3,
    float B4)
{
    public static SpectrumFrame Silent(int bandCount = 5) => new(Stopwatch.GetTimestamp(), bandCount, 0f, 0f, 0f, 0f, 0f);
}

public sealed record RectPx(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

public sealed record MonitorDescriptor(
    string Id,
    string Label,
    RectPx MonitorBoundsPx,
    RectPx WorkBoundsPx,
    uint Dpi,
    bool IsPrimary)
{
    public double ScaleFactor => Dpi > 0 ? Dpi / 96.0 : 1.0;
}

public sealed record EnvironmentSnapshot(
    long Revision,
    IReadOnlyList<MonitorDescriptor> Monitors,
    MonitorDescriptor? TargetMonitor,
    string? ForegroundAppId,
    bool IsTargetFullscreen,
    bool IsDisplayOn,
    bool IsSessionLocked,
    bool TransparencyEffectsAllowed,
    bool AppsUseLightTheme = false,
    bool SystemUsesLightTheme = false)
{
    public static EnvironmentSnapshot Default { get; } = new(
        0,
        new[] { new MonitorDescriptor("PRIMARY", "Primary Display", new RectPx(0, 0, 2560, 1440), new RectPx(0, 0, 2560, 1440), 120, true) },
        new MonitorDescriptor("PRIMARY", "Primary Display", new RectPx(0, 0, 2560, 1440), new RectPx(0, 0, 2560, 1440), 120, true),
        null,
        false,
        true,
        false,
        true);
}

public sealed record LyricSyllable(int StartIndex, int Length, long StartMs, long EndMs);

public sealed record LyricLine(
    string Text,
    long? StartMs,
    long? EndMs,
    IReadOnlyList<LyricSyllable> Syllables,
    string? Translation = null,
    string? Romanization = null,
    string? Agent = null,
    bool IsBackgroundVocal = false);

public sealed record LyricDocument(
    SourceRef Source,
    SyncLevel Sync,
    long? InferredDurationMs,
    IReadOnlyList<LyricLine> Lines);

public sealed record LyricCandidate(
    SourceRef Source,
    string Title,
    string Artist,
    string Album,
    long? DurationMs,
    SyncLevel Sync,
    double MatchScore,
    string EditionTag);

public sealed record TrackPreference(SourceRef? ManualBinding, int OffsetMs);

public sealed record LyricsResolveResult(
    TrackKey Key,
    LyricDocument? Document,
    string? DiagnosticStatus);

public readonly record struct IslandTextColors(
    uint SungArgb,
    uint UnsungArgb,
    uint SecondaryArgb);

public static class SillPalette
{
    public const uint DarkGlassRgb = 0x141418;
    public const uint LightGlassRgb = 0xF6F8FC;
    public const uint LightSolidRgb = 0xEDEFF3;          // >= 98% solid light island, WOLED peak <= 0xF5
    public const uint LegacyGlassRgb = 0x16161A;         // v0.1/v0.2 default == auto sentinel
    public const uint LegacyAdaptiveGlassRgb = 0x18181C;

    public const uint DarkSungTextArgb = 0xFFF2F2F5;
    public const uint DarkUnsungTextArgb = 0x94F2F2F5;
    public const uint DarkSecondaryTextArgb = 0xFFC5C5C5;
    public const uint LightSungTextArgb = 0xFF14161C;
    public const uint LightUnsungTextArgb = 0x9414161C;
    public const uint LightSecondaryTextArgb = 0xFF3C4150;
    public const uint LegacyUnsungTextArgb = 0x73F2F2F5;

    public const uint DarkAccentArgb = 0xFF7DD3FC;
    public const uint LightAccentArgb = 0xFF0B7FC7;
}

public static class SillTheme
{
    public static bool IsLight(
        ThemeMode mode,
        bool appsUseLightTheme,
        bool systemUsesLightTheme,
        ThemeSurface surface = ThemeSurface.Island) => mode switch
    {
        ThemeMode.Light => true,
        ThemeMode.Dark => false,
        _ => surface == ThemeSurface.Flyout ? systemUsesLightTheme : appsUseLightTheme
    };

    public static bool IsLight(
        AppearanceSettings appearance,
        EnvironmentSnapshot environment,
        ThemeSurface surface = ThemeSurface.Island) =>
        IsLight(appearance.Theme, environment.AppsUseLightTheme, environment.SystemUsesLightTheme, surface);

    public static bool IsAutoGlassRgb(uint argb)
    {
        uint rgb = argb & 0x00FFFFFFu;
        return argb == 0u
            || rgb is SillPalette.LegacyGlassRgb
                or SillPalette.LegacyAdaptiveGlassRgb
                or SillPalette.DarkGlassRgb
                or SillPalette.LightGlassRgb
                or SillPalette.LightSolidRgb;
    }

    /// <summary>
    /// Preserves the stored glass alpha while mapping default/auto RGB sentinels to the resolved Light or Dark glass RGB.
    /// Custom user RGB values pass through verbatim.
    /// </summary>
    public static uint ResolveGlassTintArgb(AppearanceSettings appearance, bool isLight)
    {
        uint raw = appearance.GlassTintArgb;
        uint alpha = raw >> 24;
        uint rgb = raw & 0x00FFFFFFu;
        if (IsAutoGlassRgb(raw))
        {
            rgb = isLight
                ? (alpha >= 250 ? SillPalette.LightSolidRgb : SillPalette.LightGlassRgb)
                : SillPalette.DarkGlassRgb;
        }
        return (alpha << 24) | rgb;
    }

    public static IslandTextColors ResolveIslandTextColors(AppearanceSettings appearance, bool isLight) => new(
        SungArgb: AutoText(appearance.PrimaryTextArgb, SillPalette.DarkSungTextArgb, SillPalette.LightSungTextArgb, SillPalette.DarkSungTextArgb, isLight),
        UnsungArgb: AutoText(appearance.UnsungTextArgb, SillPalette.DarkUnsungTextArgb, SillPalette.LightUnsungTextArgb, SillPalette.LegacyUnsungTextArgb, isLight),
        SecondaryArgb: AutoText(appearance.SecondaryTextArgb, SillPalette.DarkSecondaryTextArgb, SillPalette.LightSecondaryTextArgb, SillPalette.DarkSecondaryTextArgb, isLight));

    public static int GlassOpacityPercent(uint argb) =>
        Math.Clamp((int)Math.Round(((argb >> 24) & 0xFFu) * 100.0 / 255.0), 0, 100);

    public static uint WithGlassOpacityPercent(uint argb, int percent)
    {
        uint alpha = (uint)Math.Clamp((int)Math.Round(Math.Clamp(percent, 0, 100) * 255.0 / 100.0), 0, 255);
        uint rgb = argb == 0u ? SillPalette.LegacyGlassRgb : (argb & 0x00FFFFFFu);
        if (alpha == 0u && rgb == 0u)
        {
            rgb = SillPalette.LegacyGlassRgb;
        }
        return (alpha << 24) | rgb;
    }

    private static uint AutoText(uint value, uint dark, uint light, uint legacy, bool isLight) =>
        value == dark || value == light || value == legacy
            ? (isLight ? light : dark)
            : value;
}

public sealed record AppearanceSettings(
    GlassShape Shape = GlassShape.FlushBottomTab,
    VanishStyle Vanish = VanishStyle.SlideIntoBezel,
    int ScalePercent = 100,
    bool TwoLines = false,
    SecondLineMode Secondary = SecondLineMode.None,
    bool HideTranslation = true,
    bool HideRomanization = true,
    bool ShowTrackInfoOnly = false,
    int MaxIslandWidthDip = 720,
    string FontFamily = "",
    double BaseFontSizeDip = 14.5,
    int FontWeight = 400,
    bool KaraokeEnabled = true,
    bool KaraokeFloat = true,
    double KaraokeFloatDip = -1.0,
    bool KaraokeWordShine = true,
    bool KaraokeChineseEasing = true,
    AccentMode SpectrumAccent = AccentMode.CoverAccent,
    uint PrimaryTextArgb = 0xFFF2F2F5,
    uint UnsungTextArgb = 0x73F2F2F5,
    uint SecondaryTextArgb = 0xFFC5C5C5,
    uint GlassTintArgb = AppearanceSettings.DefaultGlassTintArgb,
    bool BezelReflectionLine = true,
    bool ShowCoverArt = true,
    bool ShowSpectrum = true,
    int SpectrumBands = 5,
    IslandDockMode DockMode = IslandDockMode.Bottom,
    double? FloatingNormalizedX = null,
    double? FloatingNormalizedY = null,
    string? FloatingMonitorId = null,
    bool GlassBlurEnabled = true,
    ThemeMode Theme = ThemeMode.System)
{
    public const double DefaultFloatingNormalizedX = 0.5;
    public const double DefaultFloatingNormalizedY = 0.85;
    public const uint LegacyDefaultGlassTintArgb = 0x8A16161A;
    public const int DefaultGlassOpacityPercent = 35;
    public const uint DefaultGlassTintArgb = 0x5916161A;
}

public sealed record BehaviorSettings(
    bool HoverHide = true,
    int HoverEnterDelayMs = 0,
    int HoverRestoreDelayMs = 160,
    HotModifiers MiniPlayerModifier = HotModifiers.Control,
    int MiniPlayerHoldMs = 120,
    int MiniPlayerMinMovePx = 8,
    PauseMode OnPause = PauseMode.HideAfterDelay,
    int PauseDimDelayMs = 8000,
    int PauseHideDelayMs = 20000,
    bool TrackChangeToast = true,
    int ToastDurationMs = 3500,
    bool HideInFullscreen = true,
    bool WoledPixelDrift = true,
    bool SilentHotkeys = true,
    bool LaunchAtLogin = false,
    string? TargetMonitorId = null);

public sealed record PlayerRule(string AppPattern, RuleAction SessionRule, RuleAction VisibilityRule);

public sealed record MediaSettings(
    string? PinnedAppId,
    bool AllowBrowsers,
    bool EnableNetEaseUiaProbe,
    IReadOnlyList<string> PriorityAppPatterns,
    IReadOnlyList<PlayerRule> AppRules)
{
    public static MediaSettings CreateDefault() => new(
        PinnedAppId: null,
        AllowBrowsers: false,
        EnableNetEaseUiaProbe: true,
        PriorityAppPatterns: new[]
        {
            "cloudmusic*",
            "*AppleMusic*",
            "*Spotify*",
            "*QQMusic*",
            "*YouTube Music*",
            "*MusicBee*",
            "*foobar2000*",
            "*PotPlayer*",
            "*ZuneMusic*"
        },
        AppRules: new[]
        {
            new PlayerRule("*QuarkCloudDrive*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*WeChatAppEx*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*Telegram*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*OpenAI.Codex*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*Claude*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*Grok*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*minimax*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*wikiadmin*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*无畏契约*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*Valorant*", RuleAction.Deny, RuleAction.Deny),
            new PlayerRule("*msedgewebview2*", RuleAction.Deny, RuleAction.Deny)
        });
}

public sealed record LyricSettings(
    IReadOnlyList<LyricProvider> EnabledProviders,
    IReadOnlyList<string> LocalSearchFolders,
    bool PreferWordSynced = true,
    bool PreferSimplifiedChinese = true,
    int GlobalOffsetMs = 0,
    int ProviderTimeoutMs = 4000)
{
    public static LyricSettings CreateDefault() => new(
        EnabledProviders: new[]
        {
            LyricProvider.NetEase,
            LyricProvider.QQMusic,
            LyricProvider.Kugou,
            LyricProvider.LRCLIB
        },
        LocalSearchFolders: Array.Empty<string>(),
        PreferWordSynced: true,
        PreferSimplifiedChinese: true,
        GlobalOffsetMs: 0,
        ProviderTimeoutMs: 4000);
}

public sealed record HotkeyBinding(AppCommandKind Command, HotModifiers Modifiers, int VirtualKey);

public sealed record AppSettings(
    AppearanceSettings Appearance,
    BehaviorSettings Behavior,
    MediaSettings Media,
    LyricSettings Lyrics,
    IReadOnlyList<HotkeyBinding> Hotkeys)
{
    public static AppSettings CreateDefault() => new(
        Appearance: new AppearanceSettings(),
        Behavior: new BehaviorSettings(),
        Media: MediaSettings.CreateDefault(),
        Lyrics: LyricSettings.CreateDefault(),
        Hotkeys: new[]
        {
            // Alt + Shift + D (0x44) — Toggle Island Visibility
            new HotkeyBinding(AppCommandKind.ToggleVisible, HotModifiers.Alt | HotModifiers.Shift, 0x44),
            // Alt + Shift + R (0x52) — Refresh / Re-match Lyrics
            new HotkeyBinding(AppCommandKind.RefreshLyrics, HotModifiers.Alt | HotModifiers.Shift, 0x52)
        });
}

public sealed record UserState(
    int SchemaVersion,
    long Revision,
    AppSettings Settings,
    IReadOnlyDictionary<string, TrackPreference> TrackOverrides,
    IReadOnlyList<string> AppliedImportFingerprints)
{
    public const int CurrentSchemaVersion = 3;
    public const int SchemaVersionV030 = CurrentSchemaVersion;

    public static UserState CreateDefault() => new(
        SchemaVersion: CurrentSchemaVersion,
        Revision: 0,
        Settings: AppSettings.CreateDefault(),
        TrackOverrides: new Dictionary<string, TrackPreference>(StringComparer.Ordinal),
        AppliedImportFingerprints: Array.Empty<string>());
}

public sealed record ImportCandidateSource(
    string RootFolder,
    string SettingsJsonPath,
    string? HotKeyJsonPath,
    string? CatalogDbPath,
    string DisplayLabel);

public sealed record ImportPreview(
    string Fingerprint,
    long BasedOnRevision,
    UserState ProposedState,
    IReadOnlyList<string> MappedItems,
    IReadOnlyList<string> SkippedItems,
    IReadOnlyList<string> Warnings);

public sealed record OverlayScene(
    long Revision,
    MediaSnapshot Media,
    EnvironmentSnapshot Environment,
    LyricDocument? Lyrics,
    AppSettings Settings,
    int TrackOffsetMs,
    SuppressionFlags Suppression,
    bool InteractiveLocked,
    bool MiniPlayerExpanded,
    bool CompactMode,
    bool DimmedPaused,
    long? ToastUntilQpc);

public sealed record OverlayActivity(
    bool IsVisible,
    bool WantsSpectrum,
    bool IsHoverHidden,
    bool HasLiveHostBackdrop);

public interface IMediaSessionService : IDisposable
{
    MediaSnapshot Current { get; }
    event Action<MediaSnapshot>? Changed;
    Task StartAsync(MediaSettings settings, CancellationToken cancel);
    Task ConfigureAsync(MediaSettings settings, CancellationToken cancel);
    Task<bool> ExecuteAsync(string sessionId, MediaCommand command, CancellationToken cancel);
    void NotifyExternalTrackDuration(TrackKey key, long inferredDurationMs);
}

public interface IEnvironmentWatcher : IDisposable
{
    EnvironmentSnapshot Current { get; }
    event Action<EnvironmentSnapshot>? Changed;
    void Start(string? targetMonitorId);
    void SelectMonitor(string? targetMonitorId);
}

public interface ISpectrumAnalyzer : IDisposable
{
    event Action<SpectrumFrame>? Changed;
    void Configure(bool active, int bandCount);
}

public interface ILyricsEngine : IDisposable
{
    Task<LyricsResolveResult> ResolveAsync(
        TrackMetadata track,
        TrackPreference preference,
        LyricSettings settings,
        bool forceBypassCache,
        CancellationToken cancel);

    Task<IReadOnlyList<LyricCandidate>> SearchAsync(
        TrackMetadata track,
        string customQuery,
        LyricSettings settings,
        CancellationToken cancel);

    Task<LyricDocument?> FetchBySourceAsync(
        SourceRef source,
        bool preferSimplifiedChinese,
        CancellationToken cancel);
}

public interface IUserStateStore : IDisposable
{
    Task<UserState> ReadAsync(CancellationToken cancel);
    Task<bool> TryCommitAsync(long expectedRevision, UserState nextState, CancellationToken cancel);
}

public interface IHabitImporter
{
    Task<IReadOnlyList<ImportCandidateSource>> DiscoverAsync(string? customFolder, CancellationToken cancel);
    Task<ImportPreview> BuildPreviewAsync(ImportCandidateSource source, UserState baseline, CancellationToken cancel);
}

public interface IOverlayController : IDisposable
{
    event Action<AppCommand>? CommandRequested;
    event Action<OverlayActivity>? ActivityChanged;
    void Start();
    void ApplyScene(OverlayScene scene);
    void UpdateSpectrum(SpectrumFrame frame);
}

public interface IMediaModule
{
    IMediaSessionService CreateSessionService();
    IEnvironmentWatcher CreateEnvironmentWatcher();
    ISpectrumAnalyzer CreateSpectrumAnalyzer();
}

public interface ILyricsModule
{
    ILyricsEngine CreateLyricsEngine(string dataRoot);
    IUserStateStore CreateStateStore(string dataRoot);
    IHabitImporter CreateHabitImporter();
}

public interface IOverlayModule
{
    IOverlayController CreateOverlayController();
}
