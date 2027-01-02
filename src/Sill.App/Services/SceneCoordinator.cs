#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sill.App.Platform;
using Sill.Contracts;
using Sill.Core.Lyrics.Matching;
using Sill.Core.Lyrics.Normalization;

namespace Sill.App.Services;

public sealed record LyricifyImportOutcome(
    bool Imported,
    string SourceLabel,
    int MappedCount,
    IReadOnlyList<string> MappedItems,
    IReadOnlyList<string> Warnings,
    string Message);

/// <summary>
/// Central orchestrator connecting IMediaModule, ILyricsModule, and IOverlayModule.
/// Owns OverlayScene state transitions, pause dim/hide (8s/20s), suppression flags,
/// InferredDurationMs feedback into IMediaSessionService, first-run Lyricify Fusion
/// read-only import, spectrum demand gating, and AppCommand routing.
/// </summary>
public sealed class SceneCoordinator : IDisposable
{
    public const string LyricifyStorePackageMarker = "63265WXRIW.193470E81A0DE";
    private const int MinOffsetMs = -30000;
    private const int MaxOffsetMs = 30000;

    private readonly IMediaSessionService _mediaService;
    private readonly IEnvironmentWatcher _environmentWatcher;
    private readonly ISpectrumAnalyzer _spectrumAnalyzer;
    private readonly ILyricsEngine _lyricsEngine;
    private readonly IUserStateStore _stateStore;
    private readonly IHabitImporter _habitImporter;
    private readonly IOverlayController _overlayController;
    private readonly IStartupRegistrationService _startupService;
    private readonly ITimeSource _timeSource;

    private readonly object _stateLock = new();
    private readonly object _publishLock = new();
    private readonly object _spectrumGateLock = new();
    private readonly SemaphoreSlim _commitSemaphore = new(1, 1);

    private UserState _userState = UserState.CreateDefault();
    private MediaSnapshot _media = MediaSnapshot.Empty;
    private EnvironmentSnapshot _environment = EnvironmentSnapshot.Default;
    private LyricDocument? _currentLyrics;
    private TrackKey? _currentLyricsTrackKey;
    private string? _lastLyricsDiagnostic;
    private OverlayActivity _overlayActivity = new(false, false, false, true);

    private bool _manualHidden;
    private bool _interactiveLocked;
    private bool _miniPlayerExpanded;
    private long? _pausedSinceQpc;
    private long? _toastUntilQpc;
    private long _sceneRevision;
    private long _lastPublishedRevision;
    private long _lyricsLookupSequence;

    private IDisposable? _pauseDimTimer;
    private IDisposable? _pauseHideTimer;
    private IDisposable? _toastExpiryTimer;
    private CancellationTokenSource? _lyricsCts;
    private Func<AppearanceSettings, AppearanceSettings>? _transientAppearanceMutator;
    private OverlayScene? _latestScene;
    private bool _lastSpectrumActive;
    private int _lastSpectrumBands = -1;
    private bool _spectrumDisposed;
    private bool _started;
    private bool _disposed;

    public SceneCoordinator(
        IMediaModule mediaModule,
        ILyricsModule lyricsModule,
        IOverlayModule overlayModule,
        string dataRoot,
        IStartupRegistrationService? startupService = null,
        ITimeSource? timeSource = null)
    {
        ArgumentNullException.ThrowIfNull(mediaModule);
        ArgumentNullException.ThrowIfNull(lyricsModule);
        ArgumentNullException.ThrowIfNull(overlayModule);
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            throw new ArgumentException("Data root must not be empty.", nameof(dataRoot));
        }

        DataRoot = System.IO.Path.GetFullPath(dataRoot);
        _mediaService = mediaModule.CreateSessionService();
        _environmentWatcher = mediaModule.CreateEnvironmentWatcher();
        _spectrumAnalyzer = mediaModule.CreateSpectrumAnalyzer();
        _lyricsEngine = lyricsModule.CreateLyricsEngine(dataRoot);
        _stateStore = lyricsModule.CreateStateStore(dataRoot);
        _habitImporter = lyricsModule.CreateHabitImporter();
        _overlayController = overlayModule.CreateOverlayController();
        _startupService = startupService ?? new RegistryStartupRegistrationService();
        _timeSource = timeSource ?? new SystemTimeSource();
    }

    public event Action<OverlayScene>? ScenePublished;
    public event Action<AppSettings>? SettingsChanged;
    public event Action? OpenSettingsRequested;
    public event Action? OpenLyricSearchRequested;
    public event Action? QuitRequested;
    public event Action<LyricifyImportOutcome>? LyricifyImported;

    public OverlayScene CurrentScene
    {
        get
        {
            lock (_stateLock)
            {
                return _latestScene ?? BuildSceneSnapshotNoLock(incrementRevision: false);
            }
        }
    }

    public UserState CurrentUserState
    {
        get
        {
            lock (_stateLock)
            {
                return _userState;
            }
        }
    }

    public string DataRoot { get; }

    public OverlayActivity CurrentOverlayActivity
    {
        get
        {
            lock (_stateLock)
            {
                return _overlayActivity;
            }
        }
    }

    public string? LastLyricsDiagnostic
    {
        get
        {
            lock (_stateLock)
            {
                return _lastLyricsDiagnostic;
            }
        }
    }

    public async Task StartAsync(CancellationToken cancel = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
        {
            return;
        }
        _started = true;

        // 1. Load persisted UserState, apply v1->v2 75%->100% upgrade migration & sanitization, and best-effort persist
        UserState loaded = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
        UserState normalizedStartupState = UpgradeAndSanitizeState(loaded);
        if (loaded.Revision > 0 && normalizedStartupState != loaded)
        {
            try
            {
                if (await _stateStore.TryCommitAsync(loaded.Revision, normalizedStartupState, cancel).ConfigureAwait(false))
                {
                    UserState persisted = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                    normalizedStartupState = UpgradeAndSanitizeState(persisted);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Keep upgraded/sanitized state in memory even if settings.json is temporarily read-only or disk is full
            }
        }

        lock (_stateLock)
        {
            _userState = normalizedStartupState;
        }

        // 2. First-run (or catalog-retry-pending) read-only Lyricify Fusion auto-import if 63265WXRIW.193470E81A0DE is present
        bool retryPending = loaded.AppliedImportFingerprints.Contains("catalog-retry-pending", StringComparer.Ordinal);
        if ((loaded.Revision == 0 && loaded.AppliedImportFingerprints.Count == 0) || retryPending)
        {
            await TryImportLyricifyAsync(customFolder: null, isAutomaticFirstRun: true, cancel).ConfigureAwait(false);
        }

        AppSettings initialSettings;
        lock (_stateLock)
        {
            initialSettings = _userState.Settings;
        }

        // 3. Subscribe to module events before starting services so initial snapshots are never missed
        _mediaService.Changed += OnMediaSnapshotChanged;
        _environmentWatcher.Changed += OnEnvironmentSnapshotChanged;
        _spectrumAnalyzer.Changed += OnSpectrumFrameChanged;
        _overlayController.CommandRequested += OnOverlayCommandRequested;
        _overlayController.ActivityChanged += OnOverlayActivityChanged;

        // 4. Start underlying modules
        _overlayController.Start();
        _environmentWatcher.Start(ResolveEffectiveMonitorId(initialSettings));
        await _mediaService.StartAsync(initialSettings.Media, cancel).ConfigureAwait(false);

        // 5. Capture initial snapshots, arm timers/lyrics if a track is already playing, and publish Scene #1
        TrackMetadata? initialTrack = null;
        bool shouldResolveInitialTrack = false;
        lock (_stateLock)
        {
            _environment = _environmentWatcher.Current;
            MediaSnapshot initialMedia = _mediaService.Current;
            ApplyMediaTransitionNoLock(initialMedia, out initialTrack, out shouldResolveInitialTrack, out _);
        }

        PublishSceneAndSyncSpectrum();

        if (shouldResolveInitialTrack && initialTrack is not null)
        {
            _ = ResolveLyricsForTrackAsync(initialTrack, forceBypassCache: false);
        }
    }

    public async Task HandleCommandAsync(AppCommand command, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_disposed)
        {
            return;
        }

        switch (command.Kind)
        {
            case AppCommandKind.ToggleVisible:
                lock (_stateLock)
                {
                    _manualHidden = !_manualHidden;
                    if (_manualHidden)
                    {
                        _miniPlayerExpanded = false;
                        _interactiveLocked = false;
                    }
                }
                PublishSceneAndSyncSpectrum();
                break;

            case AppCommandKind.ToggleInteractiveLock:
                lock (_stateLock)
                {
                    _interactiveLocked = !_interactiveLocked;
                    if (!_interactiveLocked)
                    {
                        _miniPlayerExpanded = false;
                    }
                    else
                    {
                        _manualHidden = false;
                    }
                }
                PublishSceneAndSyncSpectrum();
                break;

            case AppCommandKind.ExpandMiniPlayer:
                lock (_stateLock)
                {
                    _miniPlayerExpanded = true;
                }
                PublishSceneAndSyncSpectrum();
                break;

            case AppCommandKind.CollapseMiniPlayer:
                lock (_stateLock)
                {
                    if (!_interactiveLocked)
                    {
                        _miniPlayerExpanded = false;
                    }
                }
                PublishSceneAndSyncSpectrum();
                break;

            case AppCommandKind.RefreshLyrics:
            {
                TrackMetadata? track;
                lock (_stateLock)
                {
                    track = _media.Track;
                }
                if (track is not null)
                {
                    await ResolveLyricsForTrackAsync(track, forceBypassCache: true).ConfigureAwait(false);
                }
                break;
            }

            case AppCommandKind.OffsetMinus100:
                await AdjustCurrentTrackOffsetAsync(deltaMs: -100, reset: false, cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.OffsetPlus100:
                await AdjustCurrentTrackOffsetAsync(deltaMs: +100, reset: false, cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.OffsetMinus500:
                await AdjustCurrentTrackOffsetAsync(deltaMs: -500, reset: false, cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.OffsetPlus500:
                await AdjustCurrentTrackOffsetAsync(deltaMs: +500, reset: false, cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.OffsetReset:
                await AdjustCurrentTrackOffsetAsync(deltaMs: 0, reset: true, cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.PlayPause:
                await ExecuteMediaTransportAsync(new MediaCommand(MediaAction.PlayPause), cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.Next:
                await ExecuteMediaTransportAsync(new MediaCommand(MediaAction.Next), cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.Previous:
                await ExecuteMediaTransportAsync(new MediaCommand(MediaAction.Previous), cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.Seek:
                if (command.ArgumentMs is long seekMs and >= 0)
                {
                    await ExecuteMediaTransportAsync(new MediaCommand(MediaAction.Seek, seekMs), cancel).ConfigureAwait(false);
                }
                break;

            case AppCommandKind.UpdateFloatingPosition:
                if (command.NormalizedX is double nx && !double.IsNaN(nx) && !double.IsInfinity(nx) &&
                    command.NormalizedY is double ny && !double.IsNaN(ny) && !double.IsInfinity(ny))
                {
                    await UpdateSettingsAsync(s => s with
                    {
                        Appearance = s.Appearance with
                        {
                            FloatingNormalizedX = Math.Clamp(nx, 0.0, 1.0),
                            FloatingNormalizedY = Math.Clamp(ny, 0.0, 1.0),
                            FloatingMonitorId = string.IsNullOrWhiteSpace(command.MonitorId)
                                ? s.Appearance.FloatingMonitorId
                                : command.MonitorId
                        }
                    }, cancel).ConfigureAwait(false);
                }
                break;

            case AppCommandKind.ResetFloatingPosition:
                await UpdateSettingsAsync(s => s with
                {
                    Appearance = s.Appearance with
                    {
                        FloatingNormalizedX = AppearanceSettings.DefaultFloatingNormalizedX,
                        FloatingNormalizedY = AppearanceSettings.DefaultFloatingNormalizedY,
                        FloatingMonitorId = null
                    }
                }, cancel).ConfigureAwait(false);
                break;

            case AppCommandKind.ImportLyricifyBaseline:
            {
                LyricifyImportOutcome outcome = await TryImportLyricifyAsync(customFolder: null, isAutomaticFirstRun: false, cancel).ConfigureAwait(false);
                LyricifyImported?.Invoke(outcome);
                break;
            }

            case AppCommandKind.OpenSettings:
                OpenSettingsRequested?.Invoke();
                break;

            case AppCommandKind.OpenLyricSearch:
                OpenLyricSearchRequested?.Invoke();
                break;

            case AppCommandKind.Quit:
                QuitRequested?.Invoke();
                break;
        }
    }

    /// <summary>
    /// Applies or clears an in-memory transient appearance override (e.g. live Tray Flyout glass opacity drag)
    /// without triggering disk fsyncs until the final value is committed via <see cref="UpdateSettingsAsync"/>.
    /// </summary>
    public void SetTransientAppearance(Func<AppearanceSettings, AppearanceSettings>? previewMutator)
    {
        if (_disposed)
        {
            return;
        }

        bool changed = false;
        lock (_stateLock)
        {
            if (!ReferenceEquals(_transientAppearanceMutator, previewMutator))
            {
                _transientAppearanceMutator = previewMutator;
                changed = true;
            }
        }

        if (changed)
        {
            PublishSceneAndSyncSpectrum();
        }
    }

    /// <summary>
    /// Clears the in-memory transient appearance override only if <paramref name="expectedMutator"/> is still
    /// the active mutator, preventing a closed flyout's late async commit from wiping a newer flyout's live drag.
    /// </summary>
    public bool ClearTransientAppearanceIfCurrent(Func<AppearanceSettings, AppearanceSettings>? expectedMutator)
    {
        if (_disposed || expectedMutator is null)
        {
            return false;
        }

        bool cleared = false;
        lock (_stateLock)
        {
            if (ReferenceEquals(_transientAppearanceMutator, expectedMutator))
            {
                _transientAppearanceMutator = null;
                cleared = true;
            }
        }

        if (cleared)
        {
            PublishSceneAndSyncSpectrum();
        }
        return cleared;
    }

    public async Task<AppSettings> UpdateSettingsAsync(Func<AppSettings, AppSettings> mutator, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        ObjectDisposedException.ThrowIf(_disposed, this);

        AppSettings previousSettings;
        AppSettings committedSettings;

        await _commitSemaphore.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            while (true)
            {
                UserState current = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                UserState normalizedCurrent = UpgradeAndSanitizeState(current);
                previousSettings = normalizedCurrent.Settings;
                AppSettings updatedSettings = SanitizeSettings(mutator(previousSettings));
                UserState nextState = normalizedCurrent with { Settings = updatedSettings };

                if (await _stateStore.TryCommitAsync(current.Revision, nextState, cancel).ConfigureAwait(false))
                {
                    UserState persisted = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        _userState = UpgradeAndSanitizeState(persisted);
                        RearmPauseTimersNoLock();
                    }
                    committedSettings = _userState.Settings;
                    break;
                }
            }
        }
        finally
        {
            _commitSemaphore.Release();
        }

        if (previousSettings.Behavior.LaunchAtLogin != committedSettings.Behavior.LaunchAtLogin)
        {
            _startupService.ApplyLaunchAtLogin(committedSettings.Behavior.LaunchAtLogin);
        }

        string? prevMonitor = ResolveEffectiveMonitorId(previousSettings);
        string? nextMonitor = ResolveEffectiveMonitorId(committedSettings);
        if (!string.Equals(prevMonitor, nextMonitor, StringComparison.Ordinal))
        {
            _environmentWatcher.SelectMonitor(nextMonitor);
        }

        if (!Equals(previousSettings.Media, committedSettings.Media))
        {
            await _mediaService.ConfigureAsync(committedSettings.Media, cancel).ConfigureAwait(false);
        }

        bool preferWordOrProvidersChanged =
            previousSettings.Lyrics.PreferWordSynced != committedSettings.Lyrics.PreferWordSynced ||
            !previousSettings.Lyrics.EnabledProviders.SequenceEqual(committedSettings.Lyrics.EnabledProviders);
        bool lyricsPrefsChanged =
            previousSettings.Lyrics.PreferSimplifiedChinese != committedSettings.Lyrics.PreferSimplifiedChinese ||
            preferWordOrProvidersChanged;

        PublishSceneAndSyncSpectrum();
        SettingsChanged?.Invoke(committedSettings);

        if (lyricsPrefsChanged)
        {
            TrackMetadata? track;
            bool hasManualBinding = false;
            lock (_stateLock)
            {
                track = _media.Track;
                if (track is not null &&
                    TryLookupTrackPreference(_userState.TrackOverrides, track, out TrackPreference pref, out _) &&
                    pref.ManualBinding is not null)
                {
                    hasManualBinding = true;
                }
            }
            if (track is not null)
            {
                _ = ResolveLyricsForTrackAsync(track, forceBypassCache: preferWordOrProvidersChanged && !hasManualBinding);
            }
        }

        return committedSettings;
    }

    public async Task BindManualLyricAsync(TrackKey trackKey, SourceRef? manualSource, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(trackKey);
        ObjectDisposedException.ThrowIf(_disposed, this);

        TrackMetadata? activeTrackSnapshot;
        lock (_stateLock)
        {
            activeTrackSnapshot = Equals(_media.Track?.Key, trackKey) ? _media.Track : null;
        }

        await _commitSemaphore.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            while (true)
            {
                UserState current = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                var nextOverrides = new Dictionary<string, TrackPreference>(current.TrackOverrides, StringComparer.Ordinal);

                TrackPreference existing;
                string? matchedAliasKey = null;
                if (activeTrackSnapshot is not null &&
                    TryLookupTrackPreference(nextOverrides, activeTrackSnapshot, out TrackPreference aliasPref, out matchedAliasKey))
                {
                    existing = aliasPref;
                }
                else if (nextOverrides.TryGetValue(trackKey.Value, out TrackPreference? exactFound))
                {
                    existing = exactFound;
                    matchedAliasKey = trackKey.Value;
                }
                else
                {
                    existing = new TrackPreference(null, 0);
                }

                string targetBindKey = matchedAliasKey is not null && matchedAliasKey.Contains("|d:", StringComparison.Ordinal)
                    ? matchedAliasKey
                    : (activeTrackSnapshot is { DurationMs: > 0 }
                        ? TrackMatcher.BuildNormalizedTrackLookupKey(activeTrackSnapshot)
                        : trackKey.Value);

                if (matchedAliasKey is not null &&
                    !matchedAliasKey.Contains("|d:", StringComparison.Ordinal) &&
                    !string.Equals(matchedAliasKey, targetBindKey, StringComparison.Ordinal))
                {
                    nextOverrides.Remove(matchedAliasKey);
                }

                TrackPreference updated = existing with { ManualBinding = manualSource };
                if (updated.ManualBinding is null && updated.OffsetMs == 0)
                {
                    nextOverrides.Remove(targetBindKey);
                }
                else
                {
                    nextOverrides[targetBindKey] = updated;
                }

                UserState nextState = UpgradeAndSanitizeState(current) with { TrackOverrides = nextOverrides };
                if (await _stateStore.TryCommitAsync(current.Revision, nextState, cancel).ConfigureAwait(false))
                {
                    UserState persisted = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        _userState = UpgradeAndSanitizeState(persisted);
                    }
                    break;
                }
            }
        }
        finally
        {
            _commitSemaphore.Release();
        }

        TrackMetadata? activeTrack;
        lock (_stateLock)
        {
            activeTrack = _media.Track;
        }

        if (activeTrack is not null && Equals(activeTrack.Key, trackKey))
        {
            // Route exclusively through ResolveLyricsForTrackAsync so _lyricsLookupSequence serializes rapid A -> B bindings cleanly.
            await ResolveLyricsForTrackAsync(activeTrack, forceBypassCache: true).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<LyricCandidate>> SearchLyricsAsync(TrackMetadata track, string customQuery, CancellationToken cancel = default)
    {
        AppSettings settings;
        lock (_stateLock)
        {
            settings = _userState.Settings;
        }
        return _lyricsEngine.SearchAsync(track, customQuery, settings.Lyrics, cancel);
    }

    public async Task<LyricifyImportOutcome> TryImportLyricifyAsync(
        string? customFolder,
        bool isAutomaticFirstRun,
        CancellationToken cancel = default)
    {
        try
        {
            IReadOnlyList<ImportCandidateSource> sources = await _habitImporter.DiscoverAsync(customFolder, cancel).ConfigureAwait(false);
            if (sources.Count == 0)
            {
                return new LyricifyImportOutcome(
                    Imported: false,
                    SourceLabel: string.Empty,
                    MappedCount: 0,
                    MappedItems: Array.Empty<string>(),
                    Warnings: Array.Empty<string>(),
                    Message: "未检测到 Lyricify Fusion 本地配置目录。");
            }

            // Prefer the Microsoft Store Lyricify Fusion package (63265WXRIW.193470E81A0DE) when present
            ImportCandidateSource selected = sources.FirstOrDefault(s =>
                s.RootFolder.Contains(LyricifyStorePackageMarker, StringComparison.OrdinalIgnoreCase) ||
                s.DisplayLabel.Contains(LyricifyStorePackageMarker, StringComparison.OrdinalIgnoreCase))
                ?? sources[0];

            await _commitSemaphore.WaitAsync(cancel).ConfigureAwait(false);
            ImportPreview preview;
            AppSettings? committedSettings = null;
            bool catalogIncomplete = false;
            bool settingsActuallyUpdated = false;
            try
            {
                UserState baseline = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                bool hasRetryPending = baseline.AppliedImportFingerprints.Contains("catalog-retry-pending", StringComparer.Ordinal);
                bool catalogOnlyRetry = isAutomaticFirstRun && hasRetryPending && baseline.Revision > 0;
                if (isAutomaticFirstRun && !hasRetryPending && (baseline.Revision > 0 || baseline.AppliedImportFingerprints.Count > 0))
                {
                    return new LyricifyImportOutcome(false, selected.DisplayLabel, 0, Array.Empty<string>(), Array.Empty<string>(), "已存在本地配置，跳过自动导入。");
                }

                UserState sanitizedBaseline = UpgradeAndSanitizeState(baseline);
                preview = await _habitImporter.BuildPreviewAsync(selected, sanitizedBaseline, cancel).ConfigureAwait(false);
                catalogIncomplete = string.IsNullOrWhiteSpace(preview.Fingerprint) ||
                    preview.Warnings.Any(w => w.StartsWith("[CATALOG_INCOMPLETE]", StringComparison.Ordinal));

                if (isAutomaticFirstRun &&
                    !catalogIncomplete &&
                    !string.IsNullOrWhiteSpace(preview.Fingerprint) &&
                    baseline.AppliedImportFingerprints.Contains(preview.Fingerprint, StringComparer.Ordinal))
                {
                    return new LyricifyImportOutcome(false, selected.DisplayLabel, 0, Array.Empty<string>(), Array.Empty<string>(), "该 Lyricify 配置快照已导入过。");
                }

                // On deferred catalog-only retry (baseline.Revision > 0), NEVER overwrite user settings/hotkeys modified since first launch!
                AppSettings proposedSettings;
                IReadOnlyDictionary<string, TrackPreference> proposedOverrides;
                if (catalogOnlyRetry)
                {
                    proposedSettings = sanitizedBaseline.Settings;
                    var mergedOverrides = new Dictionary<string, TrackPreference>(baseline.TrackOverrides, StringComparer.Ordinal);
                    foreach (KeyValuePair<string, TrackPreference> kv in preview.ProposedState.TrackOverrides)
                    {
                        if (!mergedOverrides.TryGetValue(kv.Key, out TrackPreference? curPref))
                        {
                            mergedOverrides[kv.Key] = kv.Value;
                        }
                        else if (curPref.ManualBinding is null && kv.Value.ManualBinding is not null)
                        {
                            mergedOverrides[kv.Key] = curPref with { ManualBinding = kv.Value.ManualBinding };
                        }
                    }
                    proposedOverrides = mergedOverrides;
                }
                else
                {
                    proposedSettings = SanitizeSettings(preview.ProposedState.Settings);
                    if (isAutomaticFirstRun)
                    {
                        proposedSettings = proposedSettings with
                        {
                            Behavior = proposedSettings.Behavior with
                            {
                                HoverHide = true,
                                LaunchAtLogin = false,
                                MiniPlayerModifier = proposedSettings.Behavior.MiniPlayerModifier == HotModifiers.None
                                    ? HotModifiers.Control
                                    : proposedSettings.Behavior.MiniPlayerModifier
                            }
                        };
                    }
                    proposedOverrides = preview.ProposedState.TrackOverrides;
                    settingsActuallyUpdated = true;
                }

                var fingerprints = new List<string>(baseline.AppliedImportFingerprints);
                fingerprints.RemoveAll(f => string.Equals(f, "catalog-retry-pending", StringComparison.Ordinal));

                if (catalogIncomplete)
                {
                    fingerprints.Add("catalog-retry-pending");
                }
                else
                {
                    string fp = preview.Fingerprint;
                    if (!fingerprints.Contains(fp, StringComparer.Ordinal))
                    {
                        fingerprints.Add(fp);
                    }
                }

                UserState nextState = preview.ProposedState with
                {
                    SchemaVersion = Math.Max(preview.ProposedState.SchemaVersion, UserState.CurrentSchemaVersion),
                    Settings = SanitizeSettings(proposedSettings),
                    TrackOverrides = proposedOverrides,
                    AppliedImportFingerprints = fingerprints
                };

                if (await _stateStore.TryCommitAsync(baseline.Revision, nextState, cancel).ConfigureAwait(false))
                {
                    UserState persisted = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        _userState = UpgradeAndSanitizeState(persisted);
                    }
                    committedSettings = _userState.Settings;
                }
            }
            finally
            {
                _commitSemaphore.Release();
            }

            if (committedSettings is not null && _started)
            {
                if (settingsActuallyUpdated)
                {
                    await _mediaService.ConfigureAsync(committedSettings.Media, cancel).ConfigureAwait(false);
                    PublishSceneAndSyncSpectrum();
                    SettingsChanged?.Invoke(committedSettings);
                }
                else
                {
                    PublishSceneAndSyncSpectrum();
                }

                TrackMetadata? track;
                lock (_stateLock)
                {
                    track = _media.Track;
                }
                if (track is not null)
                {
                    _ = ResolveLyricsForTrackAsync(track, forceBypassCache: false);
                }
            }

            return new LyricifyImportOutcome(
                Imported: committedSettings is not null && !catalogIncomplete,
                SourceLabel: selected.DisplayLabel,
                MappedCount: preview.MappedItems.Count,
                MappedItems: preview.MappedItems,
                Warnings: preview.Warnings,
                Message: catalogIncomplete
                    ? $"已从 {selected.DisplayLabel} 同步基础设置，但歌词库快照暂未完成（将在下次启动自动重试）。"
                    : $"已从 {selected.DisplayLabel} 只读同步 {preview.MappedItems.Count} 项习惯与歌词缓存。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new LyricifyImportOutcome(
                Imported: false,
                SourceLabel: string.Empty,
                MappedCount: 0,
                MappedItems: Array.Empty<string>(),
                Warnings: new[] { ex.Message },
                Message: $"导入失败：{ex.Message}");
        }
    }

    private void OnMediaSnapshotChanged(MediaSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        TrackMetadata? trackToResolve;
        bool shouldResolve;
        bool forceBypassCache;
        lock (_stateLock)
        {
            // Drop stale out-of-order MediaSnapshots so an older generation never rolls back track/play state.
            if (snapshot.Generation < _media.Generation)
            {
                return;
            }

            ApplyMediaTransitionNoLock(snapshot, out trackToResolve, out shouldResolve, out forceBypassCache);
        }

        PublishSceneAndSyncSpectrum();

        if (shouldResolve && trackToResolve is not null)
        {
            _ = ResolveLyricsForTrackAsync(trackToResolve, forceBypassCache: forceBypassCache);
        }
    }

    private void OnEnvironmentSnapshotChanged(EnvironmentSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            _environment = snapshot;
        }

        PublishSceneAndSyncSpectrum();
    }

    private void OnSpectrumFrameChanged(SpectrumFrame frame)
    {
        if (_disposed)
        {
            return;
        }

        bool active;
        lock (_spectrumGateLock)
        {
            active = !_spectrumDisposed && _lastSpectrumActive;
        }

        if (active)
        {
            _overlayController.UpdateSpectrum(frame);
        }
    }

    private void OnOverlayCommandRequested(AppCommand command)
    {
        if (_disposed)
        {
            return;
        }

        _ = HandleCommandAsync(command);
    }

    private void OnOverlayActivityChanged(OverlayActivity activity)
    {
        if (_disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            _overlayActivity = activity;
        }

        SyncSpectrumDemandGate();
    }

    private void ApplyMediaTransitionNoLock(
        MediaSnapshot nextMedia,
        out TrackMetadata? trackToResolve,
        out bool shouldResolve,
        out bool forceBypassCache)
    {
        TrackKey? prevKey = _media.Track?.Key;
        long? prevDurationMs = _media.Track?.DurationMs;
        SourceRef? prevNativeSource = _media.Track?.NativeRecordingSource;
        PlayState prevPlayState = _media.Clock.State;
        _media = nextMedia;

        TrackKey? nextKey = nextMedia.Track?.Key;
        bool trackChanged = !Equals(prevKey, nextKey);

        trackToResolve = null;
        shouldResolve = false;
        forceBypassCache = false;

        if (trackChanged)
        {
            CancelLyricsLookupNoLock();
            _currentLyrics = null;
            _currentLyricsTrackKey = nextKey;
            _lastLyricsDiagnostic = null;

            if (nextMedia.Track is not null && !string.IsNullOrWhiteSpace(nextMedia.Track.Title))
            {
                trackToResolve = nextMedia.Track;
                shouldResolve = true;

                if (_userState.Settings.Behavior.TrackChangeToast && _userState.Settings.Behavior.ToastDurationMs > 0)
                {
                    long now = _timeSource.GetTimestamp();
                    int toastMs = _userState.Settings.Behavior.ToastDurationMs;
                    _toastUntilQpc = now + MsToTicks(toastMs);
                    _toastExpiryTimer?.Dispose();
                    _toastExpiryTimer = _timeSource.ScheduleOnce(TimeSpan.FromMilliseconds(toastMs), OnToastTimerElapsed);
                }
            }
            else
            {
                _toastExpiryTimer?.Dispose();
                _toastExpiryTimer = null;
                _toastUntilQpc = null;
            }
        }
        else if (nextMedia.Track is { } updatedTrack &&
                 !string.IsNullOrWhiteSpace(updatedTrack.Title))
        {
            bool nativeSourceUpdated = updatedTrack.NativeRecordingSource is not null &&
                                       !Equals(prevNativeSource, updatedTrack.NativeRecordingSource);

            if (nativeSourceUpdated)
            {
                // Exact recording identity (e.g. NetEase songId from elog/webdb or InfLink-rs SMTC) arrived for the current track:
                // re-resolve immediately so native-first + cross-source auto-alignment runs (honoring ManualBinding & <5ms native cache).
                trackToResolve = updatedTrack;
                shouldResolve = true;
                forceBypassCache = false;
            }
            else if (updatedTrack.DurationMs is long newlyKnownDurationMs and > 0 &&
                     prevDurationMs is null or <= 0)
            {
                // When NetEase probe discovers real DurationMs mid-song on a previously duration-less track,
                // re-resolve if no lyrics were found yet OR if an earlier duration-less guess mismatched by > 12s!
                bool durationMismatched = _currentLyrics?.InferredDurationMs is long inferredMs &&
                                          Math.Abs(inferredMs - newlyKnownDurationMs) > 12_000;
                if (_currentLyrics is null || durationMismatched)
                {
                    trackToResolve = updatedTrack;
                    shouldResolve = true;
                    forceBypassCache = false; // LyricsEngine checks exact |d:<bucket> cache first, then rejects conflicting raw-key hits!
                }
            }
        }

        PlayState nextPlayState = nextMedia.Clock.State;
        if (nextPlayState == PlayState.Paused && nextMedia.Track is not null)
        {
            if (prevPlayState != PlayState.Paused || trackChanged || _pausedSinceQpc is null)
            {
                _pausedSinceQpc = _timeSource.GetTimestamp();
                RearmPauseTimersNoLock();
            }
        }
        else
        {
            if (_pausedSinceQpc is not null)
            {
                _pausedSinceQpc = null;
                ClearPauseTimersNoLock();
            }
        }
    }

    private void RearmPauseTimersNoLock()
    {
        ClearPauseTimersNoLock();
        if (_pausedSinceQpc is not long pausedStart || _media.Clock.State != PlayState.Paused || _media.Track is null)
        {
            return;
        }

        double elapsedMs = TicksToMs(_timeSource.GetTimestamp() - pausedStart);
        int dimDelayMs = Math.Max(0, _userState.Settings.Behavior.PauseDimDelayMs);
        int hideDelayMs = Math.Max(dimDelayMs, _userState.Settings.Behavior.PauseHideDelayMs);

        if (elapsedMs < dimDelayMs)
        {
            _pauseDimTimer = _timeSource.ScheduleOnce(
                TimeSpan.FromMilliseconds(dimDelayMs - elapsedMs),
                OnPauseThresholdTimerElapsed);
        }

        if (_userState.Settings.Behavior.OnPause == PauseMode.HideAfterDelay && elapsedMs < hideDelayMs)
        {
            _pauseHideTimer = _timeSource.ScheduleOnce(
                TimeSpan.FromMilliseconds(hideDelayMs - elapsedMs),
                OnPauseThresholdTimerElapsed);
        }
    }

    private void ClearPauseTimersNoLock()
    {
        _pauseDimTimer?.Dispose();
        _pauseDimTimer = null;
        _pauseHideTimer?.Dispose();
        _pauseHideTimer = null;
    }

    private void OnPauseThresholdTimerElapsed()
    {
        if (_disposed)
        {
            return;
        }
        PublishSceneAndSyncSpectrum();
    }

    private void OnToastTimerElapsed()
    {
        if (_disposed)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_toastUntilQpc.HasValue && _timeSource.GetTimestamp() >= _toastUntilQpc.Value)
            {
                _toastUntilQpc = null;
            }
        }

        PublishSceneAndSyncSpectrum();
    }

    private async Task ResolveLyricsForTrackAsync(TrackMetadata track, bool forceBypassCache)
    {
        CancellationTokenSource cts;
        long lookupSeq;
        TrackPreference pref;
        LyricSettings lyricSettings;

        lock (_stateLock)
        {
            // Guard BEFORE CancelLyricsLookupNoLock so a delayed stale task never cancels a newer track's active lookup!
            if (_disposed || !Equals(_media.Track?.Key, track.Key))
            {
                return;
            }

            CancelLyricsLookupNoLock();
            cts = new CancellationTokenSource();
            _lyricsCts = cts;
            lookupSeq = ++_lyricsLookupSequence;
            _currentLyricsTrackKey = track.Key;
            pref = TryLookupTrackPreference(_userState.TrackOverrides, track, out TrackPreference found, out _)
                ? found
                : new TrackPreference(null, 0);
            lyricSettings = _userState.Settings.Lyrics;
        }

        try
        {
            LyricsResolveResult resolved = await _lyricsEngine
                .ResolveAsync(track, pref, lyricSettings, forceBypassCache, cts.Token)
                .ConfigureAwait(false);

            if (cts.IsCancellationRequested || _disposed)
            {
                return;
            }

            bool applied = false;
            lock (_stateLock)
            {
                if (lookupSeq == _lyricsLookupSequence && Equals(_media.Track?.Key, resolved.Key))
                {
                    _currentLyrics = resolved.Document;
                    _lastLyricsDiagnostic = resolved.DiagnosticStatus;
                    applied = true;
                }
            }

            if (applied)
            {
                if (track.DurationMs is null or <= 0 &&
                    resolved.Document?.InferredDurationMs is long inferredMs and > 0)
                {
                    _mediaService.NotifyExternalTrackDuration(resolved.Key, inferredMs);
                }

                PublishSceneAndSyncSpectrum();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                if (lookupSeq == _lyricsLookupSequence && Equals(_media.Track?.Key, track.Key))
                {
                    _lastLyricsDiagnostic = $"Error: {ex.Message}";
                }
            }
        }
    }

    private async Task AdjustCurrentTrackOffsetAsync(int deltaMs, bool reset, CancellationToken cancel)
    {
        TrackMetadata? activeTrack;
        lock (_stateLock)
        {
            activeTrack = _media.Track;
        }

        if (activeTrack is null)
        {
            await UpdateSettingsAsync(s => s with
            {
                Lyrics = s.Lyrics with
                {
                    GlobalOffsetMs = reset ? 0 : Math.Clamp(s.Lyrics.GlobalOffsetMs + deltaMs, MinOffsetMs, MaxOffsetMs)
                }
            }, cancel).ConfigureAwait(false);
            return;
        }

        TrackKey activeKey = activeTrack.Key;

        await _commitSemaphore.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            while (true)
            {
                UserState current = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                var nextOverrides = new Dictionary<string, TrackPreference>(current.TrackOverrides, StringComparer.Ordinal);
                TrackPreference existing = TryLookupTrackPreference(nextOverrides, activeTrack, out TrackPreference found, out string? matchedKey)
                    ? found
                    : new TrackPreference(null, 0);

                string targetKey = matchedKey is not null && matchedKey.Contains("|d:", StringComparison.Ordinal)
                    ? matchedKey
                    : (activeTrack.DurationMs is > 0
                        ? TrackMatcher.BuildNormalizedTrackLookupKey(activeTrack)
                        : activeKey.Value);

                if (matchedKey is not null &&
                    !matchedKey.Contains("|d:", StringComparison.Ordinal) &&
                    !string.Equals(matchedKey, targetKey, StringComparison.Ordinal))
                {
                    nextOverrides.Remove(matchedKey);
                }

                int nextOffset = reset ? 0 : Math.Clamp(existing.OffsetMs + deltaMs, MinOffsetMs, MaxOffsetMs);
                TrackPreference updated = existing with { OffsetMs = nextOffset };
                if (updated.ManualBinding is null && updated.OffsetMs == 0)
                {
                    nextOverrides.Remove(targetKey);
                }
                else
                {
                    nextOverrides[targetKey] = updated;
                }

                UserState nextState = UpgradeAndSanitizeState(current) with { TrackOverrides = nextOverrides };
                if (await _stateStore.TryCommitAsync(current.Revision, nextState, cancel).ConfigureAwait(false))
                {
                    UserState persisted = await _stateStore.ReadAsync(cancel).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        _userState = UpgradeAndSanitizeState(persisted);
                    }
                    break;
                }
            }
        }
        finally
        {
            _commitSemaphore.Release();
        }

        PublishSceneAndSyncSpectrum();
    }

    private async Task ExecuteMediaTransportAsync(MediaCommand command, CancellationToken cancel)
    {
        string? sessionId;
        lock (_stateLock)
        {
            sessionId = _media.SelectedSessionId;
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        try
        {
            await _mediaService.ExecuteAsync(sessionId, command, cancel).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void PublishSceneAndSyncSpectrum()
    {
        OverlayScene? toPublish = null;
        lock (_publishLock)
        {
            OverlayScene candidate;
            lock (_stateLock)
            {
                candidate = BuildSceneSnapshotNoLock(incrementRevision: true);
                _latestScene = candidate;
            }

            if (candidate.Revision > _lastPublishedRevision)
            {
                _lastPublishedRevision = candidate.Revision;
                _overlayController.ApplyScene(candidate);
                toPublish = candidate;
            }
        }

        SyncSpectrumDemandGate();

        if (toPublish is not null)
        {
            ScenePublished?.Invoke(toPublish);
        }
    }

    /// <summary>
    /// Serializes demand evaluation, state tracking, and ISpectrumAnalyzer.Configure under _spectrumGateLock
    /// so racing play/pause/hover threads can never leave WASAPI loopback active after pause or dispose.
    /// </summary>
    private void SyncSpectrumDemandGate()
    {
        lock (_spectrumGateLock)
        {
            if (_spectrumDisposed || _disposed)
            {
                return;
            }

            bool shouldCapture;
            int bands;
            lock (_stateLock)
            {
                OverlayScene scene = _latestScene ?? BuildSceneSnapshotNoLock(incrementRevision: false);
                bands = Math.Clamp(scene.Settings.Appearance.SpectrumBands, 3, 5);
                shouldCapture =
                    !_disposed &&
                    scene.Media.Clock.State == PlayState.Playing &&
                    scene.Suppression == SuppressionFlags.None &&
                    scene.Environment.IsDisplayOn &&
                    !scene.Environment.IsSessionLocked &&
                    scene.Settings.Appearance.ShowSpectrum &&
                    _overlayActivity.IsVisible &&
                    _overlayActivity.WantsSpectrum &&
                    !_overlayActivity.IsHoverHidden;
            }

            if (shouldCapture != _lastSpectrumActive || bands != _lastSpectrumBands)
            {
                _lastSpectrumActive = shouldCapture;
                _lastSpectrumBands = bands;
                _spectrumAnalyzer.Configure(shouldCapture, bands);
            }
        }
    }

    private OverlayScene BuildSceneSnapshotNoLock(bool incrementRevision)
    {
        long nowQpc = _timeSource.GetTimestamp();
        AppSettings settings = _userState.Settings;
        if (_transientAppearanceMutator is not null)
        {
            try
            {
                settings = SanitizeSettings(settings with
                {
                    Appearance = _transientAppearanceMutator(settings.Appearance)
                });
            }
            catch
            {
            }
        }
        SuppressionFlags suppression = SuppressionFlags.None;

        if (_manualHidden)
        {
            suppression |= SuppressionFlags.ManualHidden;
        }

        if (IsPlayerVisibilityBlocked(settings.Media.AppRules, _media.AppId))
        {
            suppression |= SuppressionFlags.PlayerBlocked;
        }

        if (settings.Behavior.HideInFullscreen && _environment.IsTargetFullscreen)
        {
            suppression |= SuppressionFlags.FullscreenApp;
        }

        if (!_environment.IsDisplayOn)
        {
            suppression |= SuppressionFlags.DisplayOff;
        }

        if (_environment.IsSessionLocked)
        {
            suppression |= SuppressionFlags.SessionLocked;
        }

        bool hasTrack = _media.Track is not null && !string.IsNullOrWhiteSpace(_media.Track.Title);
        if (!hasTrack || _media.Clock.State is PlayState.Stopped or PlayState.Unknown)
        {
            suppression |= SuppressionFlags.NoActiveTrack;
        }

        bool dimmedPaused = false;
        bool compactMode = false;

        if (hasTrack && _media.Clock.State == PlayState.Paused && _pausedSinceQpc is long pausedStart)
        {
            double pausedMs = TicksToMs(nowQpc - pausedStart);
            int dimDelayMs = Math.Max(0, settings.Behavior.PauseDimDelayMs);
            int hideDelayMs = Math.Max(dimDelayMs, settings.Behavior.PauseHideDelayMs);

            if (pausedMs >= dimDelayMs)
            {
                dimmedPaused = true;
                if (settings.Behavior.OnPause == PauseMode.CollapseCompact)
                {
                    compactMode = true;
                }
            }

            if (settings.Behavior.OnPause == PauseMode.HideAfterDelay && pausedMs >= hideDelayMs)
            {
                suppression |= SuppressionFlags.PausedTimeout;
            }
        }

        int trackOffsetMs = 0;
        if (_media.Track is not null &&
            TryLookupTrackPreference(_userState.TrackOverrides, _media.Track, out TrackPreference pref, out _))
        {
            trackOffsetMs = pref.OffsetMs;
        }

        long? toastUntil = _toastUntilQpc.HasValue && nowQpc < _toastUntilQpc.Value
            ? _toastUntilQpc
            : null;

        long rev = incrementRevision ? ++_sceneRevision : Math.Max(1, _sceneRevision);
        LyricDocument? matchingLyrics = Equals(_media.Track?.Key, _currentLyricsTrackKey)
            ? _currentLyrics
            : null;

        return new OverlayScene(
            Revision: rev,
            Media: _media,
            Environment: _environment,
            Lyrics: matchingLyrics,
            Settings: settings,
            TrackOffsetMs: trackOffsetMs,
            Suppression: suppression,
            InteractiveLocked: _interactiveLocked,
            MiniPlayerExpanded: _miniPlayerExpanded || _interactiveLocked,
            CompactMode: compactMode,
            DimmedPaused: dimmedPaused,
            ToastUntilQpc: toastUntil);
    }

    public static bool TryLookupTrackPreference(
        IReadOnlyDictionary<string, TrackPreference> overrides,
        TrackMetadata track,
        out TrackPreference preference,
        out string? matchedKey)
    {
        preference = default!;
        matchedKey = null;

        if (overrides is null || overrides.Count == 0 || track is null)
        {
            return false;
        }

        // 1. Exact TrackKey match (if offset-only, still inherit any secondary/duration-qualified ManualBinding!)
        if (overrides.TryGetValue(track.Key.Value, out TrackPreference? exact))
        {
            if (exact.ManualBinding is null &&
                TryLookupSecondaryTrackPreference(overrides, track, out TrackPreference secondary, out _) &&
                secondary.ManualBinding is not null)
            {
                preference = exact with { ManualBinding = secondary.ManualBinding };
            }
            else
            {
                preference = exact;
            }
            matchedKey = track.Key.Value;
            return true;
        }

        return TryLookupSecondaryTrackPreference(overrides, track, out preference, out matchedKey);
    }

    private static bool TryLookupSecondaryTrackPreference(
        IReadOnlyDictionary<string, TrackPreference> overrides,
        TrackMetadata track,
        out TrackPreference preference,
        out string? matchedKey)
    {
        preference = default!;
        matchedKey = null;

        // 2. Normalized TrackMatcher lookup key (including duration-less variant for stock cloudmusic.exe)
        string normKey = TrackMatcher.BuildNormalizedTrackLookupKey(track);
        if (overrides.TryGetValue(normKey, out TrackPreference? normFound))
        {
            preference = normFound;
            matchedKey = normKey;
            return true;
        }

        string normNoDuration = track.DurationMs is > 0
            ? TrackMatcher.BuildNormalizedTrackLookupKey(track with { DurationMs = null })
            : normKey;
        if (!string.Equals(normNoDuration, normKey, StringComparison.Ordinal) &&
            overrides.TryGetValue(normNoDuration, out TrackPreference? normNoDurFound))
        {
            preference = normNoDurFound;
            matchedKey = normNoDuration;
            return true;
        }

        // 3. Folded title|artist alias fallback (uses '/' separator matching GsmtcMediaSessionService & LyricifyHabitImporter)
        string joinedArtists = track.Artists.Count > 0
            ? string.Join("/", track.Artists.Select(a => CollapseSpaces(ChineseTextConverter.FoldForMatch(a))))
            : CollapseSpaces(ChineseTextConverter.FoldForMatch(track.PrimaryArtist)).Replace(" / ", "/", StringComparison.Ordinal);
        string foldedAlias = $"{CollapseSpaces(ChineseTextConverter.FoldForMatch(track.Title))}|{joinedArtists}";
        if (overrides.TryGetValue(foldedAlias, out TrackPreference? directFolded))
        {
            preference = directFolded;
            matchedKey = foldedAlias;
            return true;
        }

        string spacedAlias = BuildFoldedTitleArtistAlias(track.Title, track.PrimaryArtist);
        if (!string.Equals(spacedAlias, foldedAlias, StringComparison.Ordinal) &&
            overrides.TryGetValue(spacedAlias, out TrackPreference? spacedFolded))
        {
            preference = spacedFolded;
            matchedKey = spacedAlias;
            return true;
        }

        // Only match a duration-qualified "|d:<bucket>" entry when live DurationMs is omitted (stock cloudmusic.exe)
        // AND there is unambiguously one recording bucket for this normalized title+artist!
        if (track.DurationMs is null or <= 0)
        {
            string durationBucketPrefix = normNoDuration + "|d:";
            string? singleBucketKey = null;
            TrackPreference singleBucketVal = default!;
            int bucketMatches = 0;

            foreach (KeyValuePair<string, TrackPreference> kvp in overrides)
            {
                if (kvp.Key.StartsWith(durationBucketPrefix, StringComparison.Ordinal))
                {
                    singleBucketKey = kvp.Key;
                    singleBucketVal = kvp.Value;
                    bucketMatches++;
                    if (bucketMatches > 1) break;
                }
            }

            if (bucketMatches == 1 && singleBucketKey is not null)
            {
                preference = singleBucketVal;
                matchedKey = singleBucketKey;
                return true;
            }
        }

        // Unqualified (non-duration-bucketed) folded alias scan
        foreach (KeyValuePair<string, TrackPreference> kvp in overrides)
        {
            if (!kvp.Key.Contains("|d:", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(FoldRawOverrideKey(kvp.Key), foldedAlias, StringComparison.Ordinal))
            {
                preference = kvp.Value;
                matchedKey = kvp.Key;
                return true;
            }
        }

        return false;
    }

    public static string BuildFoldedTitleArtistAlias(string? title, string? primaryArtist)
    {
        string t = CollapseSpaces(ChineseTextConverter.FoldForMatch(title));
        string a = CollapseSpaces(ChineseTextConverter.FoldForMatch(primaryArtist));
        return $"{t}|{a}";
    }

    private static string FoldRawOverrideKey(string rawKey)
    {
        int bar = rawKey.IndexOf('|');
        if (bar < 0)
        {
            return CollapseSpaces(ChineseTextConverter.FoldForMatch(rawKey));
        }

        string left = rawKey[..bar];
        string right = rawKey[(bar + 1)..];
        if (right.StartsWith("a:", StringComparison.OrdinalIgnoreCase))
        {
            right = right[2..];
            int durTag = right.IndexOf("|d:", StringComparison.OrdinalIgnoreCase);
            if (durTag >= 0)
            {
                right = right[..durTag];
            }
        }

        return BuildFoldedTitleArtistAlias(left, right);
    }

    private static string CollapseSpaces(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        bool prevSpace = true;
        foreach (char ch in input)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    public static bool IsPlayerVisibilityBlocked(IReadOnlyList<PlayerRule> rules, string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId) || rules is null || rules.Count == 0)
        {
            return false;
        }

        foreach (PlayerRule rule in rules)
        {
            if (!WildcardPatternMatcher.IsMatch(appId, rule.AppPattern))
            {
                continue;
            }

            if (rule.VisibilityRule == RuleAction.Allow)
            {
                return false;
            }

            if (rule.VisibilityRule == RuleAction.Deny || rule.SessionRule == RuleAction.Deny)
            {
                return true;
            }
        }

        return false;
    }

    private static AppSettings SanitizeSettings(AppSettings settings)
    {
        GlassShape shape = Enum.IsDefined(settings.Appearance.Shape)
            ? settings.Appearance.Shape
            : GlassShape.FlushBottomTab;
        VanishStyle vanish = Enum.IsDefined(settings.Appearance.Vanish)
            ? settings.Appearance.Vanish
            : VanishStyle.SlideIntoBezel;
        IslandDockMode dockMode = Enum.IsDefined(settings.Appearance.DockMode)
            ? settings.Appearance.DockMode
            : IslandDockMode.Bottom;
        ThemeMode theme = Enum.IsDefined(settings.Appearance.Theme)
            ? settings.Appearance.Theme
            : ThemeMode.System;
        double? floatX = settings.Appearance.FloatingNormalizedX is double fx && !double.IsNaN(fx) && !double.IsInfinity(fx)
            ? Math.Clamp(fx, 0.0, 1.0)
            : null;
        double? floatY = settings.Appearance.FloatingNormalizedY is double fy && !double.IsNaN(fy) && !double.IsInfinity(fy)
            ? Math.Clamp(fy, 0.0, 1.0)
            : null;

        return settings with
        {
            Appearance = settings.Appearance with
            {
                Shape = shape,
                Vanish = vanish,
                DockMode = dockMode,
                Theme = theme,
                FloatingNormalizedX = floatX,
                FloatingNormalizedY = floatY,
                ScalePercent = Math.Clamp(settings.Appearance.ScalePercent, 85, 160),
                MaxIslandWidthDip = Math.Clamp(settings.Appearance.MaxIslandWidthDip, 320, 720),
                SpectrumBands = Math.Clamp(settings.Appearance.SpectrumBands, 3, 5)
            },
            Behavior = settings.Behavior with
            {
                HoverEnterDelayMs = Math.Clamp(settings.Behavior.HoverEnterDelayMs, 0, 1000),
                HoverRestoreDelayMs = Math.Clamp(settings.Behavior.HoverRestoreDelayMs, 0, 2000),
                PauseDimDelayMs = Math.Clamp(settings.Behavior.PauseDimDelayMs, 1000, 300000),
                PauseHideDelayMs = Math.Clamp(settings.Behavior.PauseHideDelayMs, 2000, 600000)
            },
            Lyrics = settings.Lyrics with
            {
                GlobalOffsetMs = Math.Clamp(settings.Lyrics.GlobalOffsetMs, MinOffsetMs, MaxOffsetMs)
            }
        };
    }

    public static UserState UpgradeAndSanitizeState(UserState state)
    {
        AppSettings settings = state.Settings;
        int nextSchema = Math.Max(state.SchemaVersion, UserState.CurrentSchemaVersion);

        // Migrate v0.1.0 SchemaVersion 1 -> 2: upgrade only the old 75% untouched default to 100% (explicit 65% clamps to 85%)
        if (state.SchemaVersion < 2 && state.Revision > 0 && settings.Appearance.ScalePercent == 75)
        {
            settings = settings with
            {
                Appearance = settings.Appearance with { ScalePercent = 100 }
            };
        }

        // Migrate SchemaVersion < 3 (or untouched Revision == 0 default):
        // upgrade LegacyDefaultGlassTintArgb (0x8A16161A, 54%) -> DefaultGlassTintArgb (0x5916161A, 35% see-through default)
        // while preserving any custom user opacity or custom RGB verbatim.
        if ((state.SchemaVersion < 3 || state.Revision == 0) &&
            settings.Appearance.GlassTintArgb == AppearanceSettings.LegacyDefaultGlassTintArgb)
        {
            settings = settings with
            {
                Appearance = settings.Appearance with { GlassTintArgb = AppearanceSettings.DefaultGlassTintArgb }
            };
        }

        return state with
        {
            SchemaVersion = nextSchema,
            Settings = SanitizeSettings(settings)
        };
    }

    public static string? ResolveEffectiveMonitorId(AppSettings settings) =>
        settings.Appearance.DockMode == IslandDockMode.Floating
            ? settings.Appearance.FloatingMonitorId ?? settings.Behavior.TargetMonitorId
            : settings.Behavior.TargetMonitorId;

    private void CancelLyricsLookupNoLock()
    {
        if (_lyricsCts is not null)
        {
            try { _lyricsCts.Cancel(); } catch { }
            _lyricsCts.Dispose();
            _lyricsCts = null;
        }
    }

    private long MsToTicks(int ms) => (long)(ms * (_timeSource.Frequency / 1000.0));
    private double TicksToMs(long ticks) => Math.Max(0.0, ticks * 1000.0 / _timeSource.Frequency);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _mediaService.Changed -= OnMediaSnapshotChanged;
        _environmentWatcher.Changed -= OnEnvironmentSnapshotChanged;
        _spectrumAnalyzer.Changed -= OnSpectrumFrameChanged;
        _overlayController.CommandRequested -= OnOverlayCommandRequested;
        _overlayController.ActivityChanged -= OnOverlayActivityChanged;

        ScenePublished = null;
        SettingsChanged = null;
        OpenSettingsRequested = null;
        OpenLyricSearchRequested = null;
        QuitRequested = null;
        LyricifyImported = null;

        lock (_stateLock)
        {
            ClearPauseTimersNoLock();
            _toastExpiryTimer?.Dispose();
            _toastExpiryTimer = null;
            CancelLyricsLookupNoLock();
        }

        lock (_spectrumGateLock)
        {
            _spectrumDisposed = true;
            _lastSpectrumActive = false;
            try { _spectrumAnalyzer.Configure(false, 5); } catch { }
        }

        _overlayController.Dispose();
        _spectrumAnalyzer.Dispose();
        _environmentWatcher.Dispose();
        _mediaService.Dispose();
        _lyricsEngine.Dispose();
        _stateStore.Dispose();
        _commitSemaphore.Dispose();
    }
}
