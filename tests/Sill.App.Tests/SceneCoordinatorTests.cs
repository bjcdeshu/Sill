#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sill.App.Platform;
using Sill.App.Services;
using Sill.Contracts;
using Xunit;

namespace Sill.App.Tests;

public sealed class SceneCoordinatorTests
{
    private sealed class FakeTimeSource : ITimeSource
    {
        private sealed class ScheduledItem : IDisposable
        {
            public required long DueTick { get; init; }
            public required Action Callback { get; init; }
            public bool Cancelled { get; private set; }
            public void Dispose() => Cancelled = true;
        }

        private readonly List<ScheduledItem> _items = new();
        public long Frequency => 1_000_000; // 1 tick = 1 microsecond (1,000 ticks = 1 ms)
        public long CurrentTick { get; private set; } = 1_000_000;

        public long GetTimestamp() => CurrentTick;

        public IDisposable ScheduleOnce(TimeSpan delay, Action callback)
        {
            long deltaTicks = Math.Max(0, (long)(delay.TotalMilliseconds * 1000.0));
            var item = new ScheduledItem
            {
                DueTick = CurrentTick + deltaTicks,
                Callback = callback
            };
            lock (_items)
            {
                _items.Add(item);
            }
            return item;
        }

        public void AdvanceMs(int milliseconds)
        {
            long target = CurrentTick + milliseconds * 1000L;
            while (true)
            {
                ScheduledItem? next = null;
                lock (_items)
                {
                    next = _items
                        .Where(i => !i.Cancelled && i.DueTick <= target)
                        .OrderBy(i => i.DueTick)
                        .FirstOrDefault();
                    if (next is not null)
                    {
                        _items.Remove(next);
                    }
                }

                if (next is null)
                {
                    break;
                }

                CurrentTick = next.DueTick;
                next.Callback();
            }

            CurrentTick = target;
        }
    }

    private sealed class FakeMediaModule : IMediaModule, IMediaSessionService, IEnvironmentWatcher, ISpectrumAnalyzer
    {
        public MediaSnapshot Current { get; private set; } = MediaSnapshot.Empty;
        EnvironmentSnapshot IEnvironmentWatcher.Current => EnvCurrent;
        public EnvironmentSnapshot EnvCurrent { get; private set; } = EnvironmentSnapshot.Default;

        public event Action<MediaSnapshot>? Changed;
        event Action<EnvironmentSnapshot>? IEnvironmentWatcher.Changed
        {
            add => EnvChanged += value;
            remove => EnvChanged -= value;
        }
        public event Action<EnvironmentSnapshot>? EnvChanged;

        event Action<SpectrumFrame>? ISpectrumAnalyzer.Changed
        {
            add => SpectrumChanged += value;
            remove => SpectrumChanged -= value;
        }
        public event Action<SpectrumFrame>? SpectrumChanged;

        public List<(TrackKey Key, long DurationMs)> NotifiedDurations { get; } = new();
        public List<(string SessionId, MediaCommand Command)> ExecutedCommands { get; } = new();
        public bool SpectrumActive { get; private set; }
        public int SpectrumBands { get; private set; }

        public IMediaSessionService CreateSessionService() => this;
        public IEnvironmentWatcher CreateEnvironmentWatcher() => this;
        public ISpectrumAnalyzer CreateSpectrumAnalyzer() => this;

        public Task StartAsync(MediaSettings settings, CancellationToken cancel) => Task.CompletedTask;
        public Task ConfigureAsync(MediaSettings settings, CancellationToken cancel) => Task.CompletedTask;

        public Task<bool> ExecuteAsync(string sessionId, MediaCommand command, CancellationToken cancel)
        {
            ExecutedCommands.Add((sessionId, command));
            return Task.FromResult(true);
        }

        public void NotifyExternalTrackDuration(TrackKey key, long inferredDurationMs)
        {
            NotifiedDurations.Add((key, inferredDurationMs));
        }

        public void Start(string? targetMonitorId) { }
        public void SelectMonitor(string? targetMonitorId) { }

        public void Configure(bool active, int bandCount)
        {
            SpectrumActive = active;
            SpectrumBands = bandCount;
        }

        public void EmitMedia(MediaSnapshot snapshot)
        {
            Current = snapshot;
            Changed?.Invoke(snapshot);
        }

        public void EmitEnvironment(EnvironmentSnapshot env)
        {
            EnvCurrent = env;
            EnvChanged?.Invoke(env);
        }

        public void EmitSpectrum(SpectrumFrame frame) => SpectrumChanged?.Invoke(frame);
        public void Dispose() { }
    }

    private sealed class FakeLyricsModule : ILyricsModule, ILyricsEngine, IUserStateStore, IHabitImporter
    {
        public UserState StoredState { get; set; } = UserState.CreateDefault();
        public Func<TrackMetadata, TrackPreference, bool, CancellationToken, Task<LyricsResolveResult>>? OnResolve { get; set; }
        public List<ImportCandidateSource> DiscoveredSources { get; } = new();
        public Func<ImportCandidateSource, UserState, ImportPreview>? OnBuildPreview { get; set; }

        public ILyricsEngine CreateLyricsEngine(string dataRoot) => this;
        public IUserStateStore CreateStateStore(string dataRoot) => this;
        public IHabitImporter CreateHabitImporter() => this;

        public Task<LyricsResolveResult> ResolveAsync(
            TrackMetadata track,
            TrackPreference preference,
            LyricSettings settings,
            bool forceBypassCache,
            CancellationToken cancel)
        {
            if (preference.ManualBinding is not null)
            {
                var boundDoc = new LyricDocument(
                    preference.ManualBinding,
                    SyncLevel.SyllableSynced,
                    195_000,
                    new[] { new LyricLine("Bound Line", 0, 3000, Array.Empty<LyricSyllable>()) });
                return Task.FromResult(new LyricsResolveResult(track.Key, boundDoc, $"ManualBinding:{preference.ManualBinding.Provider}"));
            }

            if (OnResolve is not null)
            {
                return OnResolve(track, preference, forceBypassCache, cancel);
            }
            return Task.FromResult(new LyricsResolveResult(track.Key, null, "NoMatch"));
        }

        public Task<IReadOnlyList<LyricCandidate>> SearchAsync(
            TrackMetadata track,
            string customQuery,
            LyricSettings settings,
            CancellationToken cancel) =>
            Task.FromResult<IReadOnlyList<LyricCandidate>>(Array.Empty<LyricCandidate>());

        public Task<LyricDocument?> FetchBySourceAsync(
            SourceRef source,
            bool preferSimplifiedChinese,
            CancellationToken cancel) =>
            Task.FromResult<LyricDocument?>(new LyricDocument(
                source,
                SyncLevel.SyllableSynced,
                195_000,
                new[] { new LyricLine("Bound Line", 0, 3000, Array.Empty<LyricSyllable>()) }));

        public Task<UserState> ReadAsync(CancellationToken cancel) => Task.FromResult(StoredState);

        public Task<bool> TryCommitAsync(long expectedRevision, UserState nextState, CancellationToken cancel)
        {
            if (StoredState.Revision != expectedRevision)
            {
                return Task.FromResult(false);
            }
            StoredState = nextState with { Revision = expectedRevision + 1 };
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ImportCandidateSource>> DiscoverAsync(string? customFolder, CancellationToken cancel) =>
            Task.FromResult<IReadOnlyList<ImportCandidateSource>>(DiscoveredSources);

        public Task<ImportPreview> BuildPreviewAsync(ImportCandidateSource source, UserState baseline, CancellationToken cancel)
        {
            if (OnBuildPreview is not null)
            {
                return Task.FromResult(OnBuildPreview(source, baseline));
            }
            return Task.FromResult(new ImportPreview("fp-1", baseline.Revision, baseline, new[] { "scale=75" }, Array.Empty<string>(), Array.Empty<string>()));
        }

        public void Dispose() { }
    }

    private sealed class FakeOverlayModule : IOverlayModule, IOverlayController
    {
        public event Action<AppCommand>? CommandRequested;
        public event Action<OverlayActivity>? ActivityChanged;
        public List<OverlayScene> AppliedScenes { get; } = new();
        public List<SpectrumFrame> ReceivedSpectrum { get; } = new();

        public IOverlayController CreateOverlayController() => this;

        public void Start() => ActivityChanged?.Invoke(new OverlayActivity(true, true, false, true));

        public void ApplyScene(OverlayScene scene)
        {
            lock (AppliedScenes)
            {
                AppliedScenes.Add(scene);
            }
        }

        public void UpdateSpectrum(SpectrumFrame frame) => ReceivedSpectrum.Add(frame);
        public void EmitActivity(OverlayActivity activity) => ActivityChanged?.Invoke(activity);
        public void EmitOverlayCommand(AppCommand cmd) => CommandRequested?.Invoke(cmd);
        public void Dispose() { }
    }

    private static MediaSnapshot MakeMedia(
        string key,
        string title,
        PlayState state,
        string appId = "cloudmusic.exe",
        long? durationMs = null)
    {
        var track = new TrackMetadata(new TrackKey(key), title, new[] { "Laufey" }, string.Empty, durationMs);
        var clock = new ClockAnchor(1, 1_000_000, 0, state == PlayState.Playing ? 1.0 : 0.0, 0, 0, state, ClockQuality.StopwatchAnchored);
        return new MediaSnapshot(1, "session-ncm", appId, track, null, clock, TransportCapabilities.Play | TransportCapabilities.Pause | TransportCapabilities.Next | TransportCapabilities.Previous, Array.Empty<SessionSummary>());
    }

    [Fact]
    public async Task TrackChange_ResolvesLyricsAndFeedsInferredDurationBackIntoMediaService()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();
        var startup = new NoOpStartupRegistrationService();

        var resolvedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lyrics.OnResolve = (track, _, _, _) =>
        {
            var doc = new LyricDocument(
                new SourceRef(LyricProvider.NetEase, "12345"),
                SyncLevel.SyllableSynced,
                InferredDurationMs: 169_500,
                Lines: new[] { new LyricLine("Don't you notice how", 0, 4000, Array.Empty<LyricSyllable>()) });
            return Task.FromResult(new LyricsResolveResult(track.Key, doc, "CacheHit"));
        };

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillTest", startup, time);
        coordinator.ScenePublished += scene =>
        {
            if (scene.Lyrics is not null)
            {
                resolvedGate.TrySetResult();
            }
        };

        await coordinator.StartAsync();

        // Stock cloudmusic.exe v3.1.43 reports DurationMs = null
        media.EmitMedia(MakeMedia("ncm:from-the-start", "From The Start", PlayState.Playing, durationMs: null));
        await resolvedGate.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Single(media.NotifiedDurations);
        Assert.Equal((new TrackKey("ncm:from-the-start"), 169_500L), media.NotifiedDurations[0]);
        Assert.NotNull(coordinator.CurrentScene.Lyrics);
        Assert.Equal(SuppressionFlags.None, coordinator.CurrentScene.Suppression);
        Assert.True(media.SpectrumActive);
    }

    [Fact]
    public async Task PauseThresholds_Enforce8sDimAnd20sHideAndStopSpectrum()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillTest", new NoOpStartupRegistrationService(), time);
        await coordinator.StartAsync();

        media.EmitMedia(MakeMedia("track-1", " Nocturne ", PlayState.Playing));
        Assert.False(coordinator.CurrentScene.DimmedPaused);
        Assert.Equal(SuppressionFlags.None, coordinator.CurrentScene.Suppression);
        Assert.True(media.SpectrumActive);

        // Enter Paused state
        media.EmitMedia(MakeMedia("track-1", " Nocturne ", PlayState.Paused));
        Assert.False(coordinator.CurrentScene.DimmedPaused);
        Assert.Equal(SuppressionFlags.None, coordinator.CurrentScene.Suppression);
        Assert.False(media.SpectrumActive);

        // At 7.9s: not dimmed yet, not hidden
        time.AdvanceMs(7900);
        Assert.False(coordinator.CurrentScene.DimmedPaused);
        Assert.Equal(SuppressionFlags.None, coordinator.CurrentScene.Suppression);

        // Cross 8.0s threshold: DimmedPaused = true, still visible
        time.AdvanceMs(150);
        Assert.True(coordinator.CurrentScene.DimmedPaused);
        Assert.Equal(SuppressionFlags.None, coordinator.CurrentScene.Suppression);

        // Cross 20.0s threshold: PausedTimeout suppression activates!
        time.AdvanceMs(12_000);
        Assert.True(coordinator.CurrentScene.DimmedPaused);
        Assert.Equal(SuppressionFlags.PausedTimeout, coordinator.CurrentScene.Suppression);

        // Resume Playing: clears both DimmedPaused and PausedTimeout immediately
        media.EmitMedia(MakeMedia("track-1", " Nocturne ", PlayState.Playing));
        Assert.False(coordinator.CurrentScene.DimmedPaused);
        Assert.Equal(SuppressionFlags.None, coordinator.CurrentScene.Suppression);
        Assert.True(media.SpectrumActive);
    }

    [Fact]
    public async Task SuppressionFlags_CoverFullscreenBlockedPlayerDisplaySessionAndHoverSpectrumGate()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillTest", new NoOpStartupRegistrationService(), time);
        await coordinator.StartAsync();

        // Initially no active track -> NoActiveTrack
        Assert.Equal(SuppressionFlags.NoActiveTrack, coordinator.CurrentScene.Suppression);

        // Playing track on cloudmusic.exe -> None
        media.EmitMedia(MakeMedia("track-a", " Track A ", PlayState.Playing, appId: "cloudmusic.exe"));
        Assert.Equal(SuppressionFlags.None, coordinator.CurrentScene.Suppression);

        // Hover-hidden from Overlay -> pauses WASAPI spectrum immediately
        overlay.EmitActivity(new OverlayActivity(IsVisible: true, WantsSpectrum: false, IsHoverHidden: true, HasLiveHostBackdrop: true));
        Assert.False(media.SpectrumActive);
        overlay.EmitActivity(new OverlayActivity(IsVisible: true, WantsSpectrum: true, IsHoverHidden: false, HasLiveHostBackdrop: true));
        Assert.True(media.SpectrumActive);

        // Fullscreen game (e.g. Valorant) + locked session + display off
        media.EmitEnvironment(EnvironmentSnapshot.Default with
        {
            ForegroundAppId = "Valorant-Win64-Shipping.exe",
            IsTargetFullscreen = true,
            IsDisplayOn = false,
            IsSessionLocked = true
        });
        SuppressionFlags envFlags = coordinator.CurrentScene.Suppression;
        Assert.True(envFlags.HasFlag(SuppressionFlags.FullscreenApp));
        Assert.True(envFlags.HasFlag(SuppressionFlags.DisplayOff));
        Assert.True(envFlags.HasFlag(SuppressionFlags.SessionLocked));
        Assert.False(media.SpectrumActive);

        // Restore normal desktop environment
        media.EmitEnvironment(EnvironmentSnapshot.Default);
        Assert.Equal(SuppressionFlags.None, coordinator.CurrentScene.Suppression);

        // Blocked noisy SMTC app (QuarkCloudDrive)
        media.EmitMedia(MakeMedia("noise-1", "video.mp4", PlayState.Playing, appId: "QuarkCloudDrive.exe"));
        Assert.True(coordinator.CurrentScene.Suppression.HasFlag(SuppressionFlags.PlayerBlocked));
    }

    [Fact]
    public async Task FirstRunAutoImport_DiscoversLyricifyStorePackageReadOnlyAndEnforcesSafeDockedDefaults()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();
        var startup = new NoOpStartupRegistrationService();

        var storeSource = new ImportCandidateSource(
            RootFolder: @"C:\Users\TestUser\AppData\Local\Packages\63265WXRIW.193470E81A0DE_8ybqz4qm5hwha\LocalCache\Roaming\Lyricify\Lyricify Lite",
            SettingsJsonPath: @"C:\fake\Settings.json",
            HotKeyJsonPath: @"C:\fake\HotKey.json",
            CatalogDbPath: @"C:\fake\LyricsCatalog.db",
            DisplayLabel: "Lyricify Fusion (63265WXRIW.193470E81A0DE)");
        lyrics.DiscoveredSources.Add(storeSource);

        lyrics.OnBuildPreview = (_, baseline) =>
        {
            // Simulate Lyricify free-island having HoverHide=false and StartupTask=true
            AppSettings imported = baseline.Settings with
            {
                Appearance = baseline.Settings.Appearance with { ScalePercent = 100, HideTranslation = true },
                Behavior = baseline.Settings.Behavior with { HoverHide = false, LaunchAtLogin = true }
            };
            return new ImportPreview(
                Fingerprint: "sha256:lyricify-baseline-v1",
                BasedOnRevision: baseline.Revision,
                ProposedState: baseline with { Settings = imported },
                MappedItems: new[] { "scale=0.75", "hide_translation=true" },
                SkippedItems: Array.Empty<string>(),
                Warnings: Array.Empty<string>());
        };

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillTest", startup, time);
        await coordinator.StartAsync();

        // Imported fingerprint persisted, HoverHide kept true for bottom-docked island, LaunchAtLogin kept false!
        Assert.Contains("sha256:lyricify-baseline-v1", coordinator.CurrentUserState.AppliedImportFingerprints);
        Assert.True(coordinator.CurrentScene.Settings.Behavior.HoverHide);
        Assert.False(coordinator.CurrentScene.Settings.Behavior.LaunchAtLogin);
        Assert.Equal(0, startup.ApplyCallCount);
    }

    [Fact]
    public async Task AppCommands_RouteTransportOffsetsToggleAndManualBindingsCleanly()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillTest", new NoOpStartupRegistrationService(), time);
        await coordinator.StartAsync();

        media.EmitMedia(MakeMedia("track-offset", "月光", PlayState.Playing));

        // Offset nudges: -500ms then +100ms = -400ms
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetMinus500));
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus100));
        Assert.Equal(-400, coordinator.CurrentScene.TrackOffsetMs);

        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetReset));
        Assert.Equal(0, coordinator.CurrentScene.TrackOffsetMs);

        // Transport commands routed to IMediaSessionService
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.PlayPause));
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Next));
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Previous));
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.Seek, 55_000));

        Assert.Equal(4, media.ExecutedCommands.Count);
        Assert.Equal(MediaAction.PlayPause, media.ExecutedCommands[0].Command.Action);
        Assert.Equal(MediaAction.Next, media.ExecutedCommands[1].Command.Action);
        Assert.Equal(MediaAction.Previous, media.ExecutedCommands[2].Command.Action);
        Assert.Equal(new MediaCommand(MediaAction.Seek, 55_000), media.ExecutedCommands[3].Command);

        // Manual visibility toggle
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ToggleVisible));
        Assert.True(coordinator.CurrentScene.Suppression.HasFlag(SuppressionFlags.ManualHidden));
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ToggleVisible));
        Assert.False(coordinator.CurrentScene.Suppression.HasFlag(SuppressionFlags.ManualHidden));

        // Manual lyric binding feeds duration & updates scene
        await coordinator.BindManualLyricAsync(new TrackKey("track-offset"), new SourceRef(LyricProvider.QQMusic, "qq-99"));
        Assert.Contains((new TrackKey("track-offset"), 195_000L), media.NotifiedDurations);
        Assert.Equal("Bound Line", coordinator.CurrentScene.Lyrics?.Lines[0].Text);

        // Verify strictly monotonic OverlayScene revisions across all publications
        long prevRev = 0;
        foreach (OverlayScene s in overlay.AppliedScenes)
        {
            Assert.True(s.Revision > prevRev);
            prevRev = s.Revision;
        }
    }

    [Fact]
    public async Task RapidTrackSkip_CancelsInFlightStaleLyricsAndAppliesOnlyLatestTrack()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();

        var trackAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTrackA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trackBApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool trackACancelled = false;

        lyrics.OnResolve = async (track, _, _, ct) =>
        {
            if (track.Key.Value == "track-A")
            {
                trackAEntered.TrySetResult();
                try
                {
                    await releaseTrackA.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    trackACancelled = true;
                }
                // Even if a provider ignored cancellation and returned late, SceneCoordinator must drop it!
                return new LyricsResolveResult(
                    track.Key,
                    new LyricDocument(new SourceRef(LyricProvider.NetEase, "stale-A"), SyncLevel.LineSynced, 111_000, new[] { new LyricLine("Stale A", 0, 1000, Array.Empty<LyricSyllable>()) }),
                    "LateStale");
            }

            return new LyricsResolveResult(
                track.Key,
                new LyricDocument(new SourceRef(LyricProvider.NetEase, "fresh-B"), SyncLevel.SyllableSynced, 222_000, new[] { new LyricLine("Fresh B", 0, 1000, Array.Empty<LyricSyllable>()) }),
                "FreshHit");
        };

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillTest", new NoOpStartupRegistrationService(), time);
        coordinator.ScenePublished += s =>
        {
            if (s.Lyrics?.Source.Id == "fresh-B")
            {
                trackBApplied.TrySetResult();
            }
        };

        await coordinator.StartAsync();

        media.EmitMedia(MakeMedia("track-A", "Song A", PlayState.Playing));
        await trackAEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Rapid skip to Song B while Song A lookup is still in flight
        media.EmitMedia(MakeMedia("track-B", "Song B", PlayState.Playing));
        releaseTrackA.TrySetResult();

        await trackBApplied.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(30); // Let late Track A task finish and ensure it is ignored

        Assert.True(trackACancelled);
        Assert.Equal("fresh-B", coordinator.CurrentScene.Lyrics?.Source.Id);
        Assert.DoesNotContain((new TrackKey("track-A"), 111_000L), media.NotifiedDurations);
        Assert.Contains((new TrackKey("track-B"), 222_000L), media.NotifiedDurations);
    }

    [Fact]
    public async Task OutOfOrderGenerations_NormalizedOverrideAliases_MaxWidthClamp_AndConcurrentSpectrumGate()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();

        // Pre-seed TrackOverrides with an imported normalized Traditional/bucketed key
        var importedOverrides = new Dictionary<string, TrackPreference>(StringComparer.Ordinal)
        {
            ["落日飞车|a:sunset rollercoaster|d:70"] = new(new SourceRef(LyricProvider.NetEase, "imported-888"), OffsetMs: -250)
        };
        lyrics.StoredState = UserState.CreateDefault() with
        {
            Revision = 1,
            TrackOverrides = importedOverrides
        };

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillTest", new NoOpStartupRegistrationService(), time);
        await coordinator.StartAsync();

        // 1. MaxIslandWidthDip clamps strictly to <= 720 DIP
        AppSettings clamped = await coordinator.UpdateSettingsAsync(s => s with
        {
            Appearance = s.Appearance with { MaxIslandWidthDip = 1280 }
        });
        Assert.Equal(720, clamped.Appearance.MaxIslandWidthDip);

        // 2. Live SMTC track with Traditional casing & omitted DurationMs matches imported normalized override!
        var trackGen5 = new TrackMetadata(new TrackKey("smtc:cloudmusic:live-99"), "落日飛車", new[] { "Sunset Rollercoaster" }, string.Empty, null);
        var clockPlaying = new ClockAnchor(1, 1_000_000, 0, 1.0, 0, 0, PlayState.Playing, ClockQuality.StopwatchAnchored);
        var snapGen5 = new MediaSnapshot(5, "session-ncm", "cloudmusic.exe", trackGen5, null, clockPlaying, TransportCapabilities.Play | TransportCapabilities.Pause, Array.Empty<SessionSummary>());

        var resolvedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.ScenePublished += s =>
        {
            if (s.Lyrics?.Source.Id == "imported-888")
            {
                resolvedTcs.TrySetResult();
            }
        };

        media.EmitMedia(snapGen5);
        await resolvedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(-250, coordinator.CurrentScene.TrackOffsetMs);
        Assert.Equal("imported-888", coordinator.CurrentScene.Lyrics?.Source.Id);

        // 3. Stale out-of-order Generation 4 snapshot must be ignored!
        var staleTrackGen4 = new TrackMetadata(new TrackKey("smtc:stale-4"), "Old Song", new[] { "Old" }, string.Empty, null);
        var staleSnapGen4 = snapGen5 with { Generation = 4, Track = staleTrackGen4 };
        media.EmitMedia(staleSnapGen4);
        Assert.Equal("smtc:cloudmusic:live-99", coordinator.CurrentScene.Media.Track?.Key.Value);

        // 4. Concurrent play/pause/hover storm ends paused -> spectrum guaranteed inactive, and stays inactive on Dispose
        var tasks = new List<Task>();
        for (int i = 0; i < 8; i++)
        {
            int idx = i;
            tasks.Add(Task.Run(() =>
            {
                overlay.EmitActivity(new OverlayActivity(true, idx % 2 == 0, idx % 2 != 0, true));
                var st = idx % 2 == 0 ? PlayState.Playing : PlayState.Paused;
                var clk = clockPlaying with { State = st };
                media.EmitMedia(snapGen5 with { Generation = 10 + idx, Clock = clk });
            }));
        }
        await Task.WhenAll(tasks);

        media.EmitMedia(snapGen5 with { Generation = 100, Clock = clockPlaying with { State = PlayState.Paused } });
        Assert.False(media.SpectrumActive);

        coordinator.Dispose();
        Assert.False(media.SpectrumActive);
    }

    [Fact]
    public async Task MidSongCoverUpdate_ProbedDurationHealing_AndTriModeFloatingCommands_WorkEndToEnd()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();

        var fullStudioGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lyrics.OnResolve = (track, _, _, _) =>
        {
            // Simulate duration-less initial query picking a 59s ringtone, then healing once UIA probe discovers 534s!
            if (track.DurationMs is null or <= 0)
            {
                var shortClip = new LyricDocument(
                    new SourceRef(LyricProvider.Kugou, "ringtone-59s"),
                    SyncLevel.SyllableSynced,
                    InferredDurationMs: 59_000,
                    Lines: new[] { new LyricLine("Short clip", 0, 2000, Array.Empty<LyricSyllable>()) });
                return Task.FromResult(new LyricsResolveResult(track.Key, shortClip, "RingtoneGuess"));
            }

            var studioDoc = new LyricDocument(
                new SourceRef(LyricProvider.NetEase, "426881503"),
                SyncLevel.LineSynced,
                InferredDurationMs: 534_000,
                Lines: new[] { new LyricLine("まだこの世界は", 0, 5000, Array.Empty<LyricSyllable>()) });
            return Task.FromResult(new LyricsResolveResult(track.Key, studioDoc, "StudioMatch"));
        };

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillTest", new NoOpStartupRegistrationService(), time);
        var initialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.ScenePublished += scene =>
        {
            if (scene.Lyrics?.Source.Id == "ringtone-59s") initialGate.TrySetResult();
            if (scene.Lyrics?.Source.Id == "426881503") fullStudioGate.TrySetResult();
        };

        await coordinator.StartAsync();

        // 1. Track starts with Cover = null and DurationMs = null
        var snap1 = MakeMedia("sparkle|radwimps", "スパークル (movie ver.)", PlayState.Playing, durationMs: null) with { Generation = 1 };
        media.EmitMedia(snap1);
        await initialGate.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 2. Delayed SMTC cover arrives mid-song on same TrackKey -> Scene republishes immediately with new Cover
        var coverB = new ArtworkPayload("hash-sparkle-cover", "image/jpeg", new byte[] { 1, 2, 3, 4 }, 0xFF88BBEE);
        var snap2 = snap1 with { Generation = 2, Cover = coverB };
        media.EmitMedia(snap2);
        Assert.Equal("hash-sparkle-cover", coordinator.CurrentScene.Media.Cover?.IdentityHash);

        // 3. NetEase UIA probe discovers real 534,000ms duration -> heals mismatched 59s lyrics automatically!
        var snap3 = snap2 with
        {
            Generation = 3,
            Track = snap2.Track! with { DurationMs = 534_000 }
        };
        media.EmitMedia(snap3);
        await fullStudioGate.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("426881503", coordinator.CurrentScene.Lyrics?.Source.Id);
        Assert.Equal(534_000L, coordinator.CurrentScene.Media.Track?.DurationMs);

        // 4. Scale clamping [85..160] & v0.2.0 Tri-Mode Floating commands + IPC WireEnvelope round-trip
        AppSettings lowScale = await coordinator.UpdateSettingsAsync(s => s with { Appearance = s.Appearance with { ScalePercent = 60 } });
        Assert.Equal(85, lowScale.Appearance.ScalePercent);
        AppSettings highScale = await coordinator.UpdateSettingsAsync(s => s with { Appearance = s.Appearance with { ScalePercent = 210 } });
        Assert.Equal(160, highScale.Appearance.ScalePercent);

        var moveCmd = new AppCommand(AppCommandKind.UpdateFloatingPosition, NormalizedX: 0.22, NormalizedY: 0.78, MonitorId: "DISPLAY2");
        byte[] wire = Sill.App.Ipc.PipeCommandProtocol.SerializeToFrame(moveCmd);
        Assert.True(Sill.App.Ipc.PipeCommandProtocol.TryDeserializeFrame(wire, out AppCommand? roundTripped));
        Assert.Equal(moveCmd, roundTripped);

        await coordinator.HandleCommandAsync(roundTripped!);
        Assert.Equal(0.22, coordinator.CurrentScene.Settings.Appearance.FloatingNormalizedX);
        Assert.Equal(0.78, coordinator.CurrentScene.Settings.Appearance.FloatingNormalizedY);
        Assert.Equal("DISPLAY2", coordinator.CurrentScene.Settings.Appearance.FloatingMonitorId);

        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.ResetFloatingPosition));
        Assert.Equal(AppearanceSettings.DefaultFloatingNormalizedX, coordinator.CurrentScene.Settings.Appearance.FloatingNormalizedX);
        Assert.Equal(AppearanceSettings.DefaultFloatingNormalizedY, coordinator.CurrentScene.Settings.Appearance.FloatingNormalizedY);
        Assert.Null(coordinator.CurrentScene.Settings.Appearance.FloatingMonitorId);
    }

    [Fact]
    public async Task SetTransientAppearance_UpdatesLiveSceneWithoutDiskWrites_AndSchemaV3MigratesCleanly()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule
        {
            // Simulate v0.2.0 SchemaVersion 2 user with untouched 54% default tint (0x8A16161A), custom 115% scale, and MicroGapPill
            StoredState = new UserState(
                SchemaVersion: 2,
                Revision: 4,
                Settings: AppSettings.CreateDefault() with
                {
                    Appearance = new AppearanceSettings(
                        Shape: GlassShape.MicroGapPill,
                        ScalePercent: 115,
                        GlassTintArgb: AppearanceSettings.LegacyDefaultGlassTintArgb)
                },
                TrackOverrides: new Dictionary<string, TrackPreference>(StringComparer.Ordinal),
                AppliedImportFingerprints: new[] { "v2-fp" })
        };
        var overlay = new FakeOverlayModule();

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillSchemaV3Test", new NoOpStartupRegistrationService(), time);
        await coordinator.StartAsync();

        // Startup upgrades SchemaVersion 2 -> 3, upgrades untouched 0x8A16161A -> 0x5916161A (35%), and preserves ScalePercent=115 & Shape=MicroGapPill!
        Assert.Equal(3, coordinator.CurrentUserState.SchemaVersion);
        Assert.Equal(AppearanceSettings.DefaultGlassTintArgb, coordinator.CurrentScene.Settings.Appearance.GlassTintArgb);
        Assert.Equal(35, SillTheme.GlassOpacityPercent(coordinator.CurrentScene.Settings.Appearance.GlassTintArgb));
        Assert.Equal(115, coordinator.CurrentScene.Settings.Appearance.ScalePercent);
        Assert.Equal(GlassShape.MicroGapPill, coordinator.CurrentScene.Settings.Appearance.Shape);

        long persistedRevBeforeDrag = lyrics.StoredState.Revision;

        // Live slider drag via SetTransientAppearance updates CurrentScene immediately with ZERO disk commits
        coordinator.SetTransientAppearance(a => a with { GlassTintArgb = SillTheme.WithGlassOpacityPercent(a.GlassTintArgb, 75) });
        Assert.Equal(75, SillTheme.GlassOpacityPercent(coordinator.CurrentScene.Settings.Appearance.GlassTintArgb));
        Assert.Equal(35, SillTheme.GlassOpacityPercent(coordinator.CurrentUserState.Settings.Appearance.GlassTintArgb));
        Assert.Equal(persistedRevBeforeDrag, lyrics.StoredState.Revision);

        // Clearing transient preview restores persisted 35%
        coordinator.SetTransientAppearance(null);
        Assert.Equal(35, SillTheme.GlassOpacityPercent(coordinator.CurrentScene.Settings.Appearance.GlassTintArgb));
        Assert.Equal(persistedRevBeforeDrag, lyrics.StoredState.Revision);

        // Owner-scoped ClearTransientAppearanceIfCurrent protects a newer flyout's active mutator from stale cleanup!
        Func<AppearanceSettings, AppearanceSettings> flyoutAMutator = a => a with { GlassTintArgb = SillTheme.WithGlassOpacityPercent(a.GlassTintArgb, 60) };
        Func<AppearanceSettings, AppearanceSettings> flyoutBMutator = a => a with { GlassTintArgb = SillTheme.WithGlassOpacityPercent(a.GlassTintArgb, 82) };
        coordinator.SetTransientAppearance(flyoutAMutator);
        coordinator.SetTransientAppearance(flyoutBMutator);
        Assert.False(coordinator.ClearTransientAppearanceIfCurrent(flyoutAMutator));
        Assert.Equal(82, SillTheme.GlassOpacityPercent(coordinator.CurrentScene.Settings.Appearance.GlassTintArgb));
        Assert.True(coordinator.ClearTransientAppearanceIfCurrent(flyoutBMutator));
        Assert.Equal(35, SillTheme.GlassOpacityPercent(coordinator.CurrentScene.Settings.Appearance.GlassTintArgb));

        // Verify custom user opacity (e.g. 72%) and custom RGB (0x8A223344) on SchemaVersion 2 are preserved verbatim!
        UserState customOpacityV2 = SceneCoordinator.UpgradeAndSanitizeState(new UserState(
            SchemaVersion: 2,
            Revision: 5,
            Settings: AppSettings.CreateDefault() with
            {
                Appearance = new AppearanceSettings(GlassTintArgb: SillTheme.WithGlassOpacityPercent(AppearanceSettings.LegacyDefaultGlassTintArgb, 72))
            },
            TrackOverrides: new Dictionary<string, TrackPreference>(),
            AppliedImportFingerprints: Array.Empty<string>()));
        Assert.Equal(3, customOpacityV2.SchemaVersion);
        Assert.Equal(72, SillTheme.GlassOpacityPercent(customOpacityV2.Settings.Appearance.GlassTintArgb));

        UserState customRgbV2 = SceneCoordinator.UpgradeAndSanitizeState(new UserState(
            SchemaVersion: 2,
            Revision: 5,
            Settings: AppSettings.CreateDefault() with
            {
                Appearance = new AppearanceSettings(GlassTintArgb: 0x8A223344u)
            },
            TrackOverrides: new Dictionary<string, TrackPreference>(),
            AppliedImportFingerprints: Array.Empty<string>()));
        Assert.Equal(0x8A223344u, customRgbV2.Settings.Appearance.GlassTintArgb);

        // Verify SchemaVersion 3 user who explicitly chooses 54% (0x8A16161A) keeps 54%!
        UserState explicit54OnV3 = SceneCoordinator.UpgradeAndSanitizeState(new UserState(
            SchemaVersion: 3,
            Revision: 2,
            Settings: AppSettings.CreateDefault() with
            {
                Appearance = new AppearanceSettings(GlassTintArgb: AppearanceSettings.LegacyDefaultGlassTintArgb)
            },
            TrackOverrides: new Dictionary<string, TrackPreference>(),
            AppliedImportFingerprints: Array.Empty<string>()));
        Assert.Equal(AppearanceSettings.LegacyDefaultGlassTintArgb, explicit54OnV3.Settings.Appearance.GlassTintArgb);
    }

    [Fact]
    public async Task LateArrivingNativeRecordingSource_TriggersReresolution_AndPreservesAuthoritativeDuration()
    {
        var time = new FakeTimeSource();
        var media = new FakeMediaModule();
        var lyrics = new FakeLyricsModule();
        var overlay = new FakeOverlayModule();

        var observedNativeIds = new List<string?>();
        var secondResolveGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        lyrics.OnResolve = (track, _, _, _) =>
        {
            observedNativeIds.Add(track.NativeRecordingSource?.Id);
            if (track.NativeRecordingSource is { Provider: LyricProvider.NetEase, Id: "28566363" })
            {
                var alignedDoc = new LyricDocument(
                    new SourceRef(LyricProvider.Kugou, "136799229:aligned"),
                    SyncLevel.SyllableSynced,
                    289_149,
                    new[] { new LyricLine("夕闇迫る雲の上", 330, 6500, Array.Empty<LyricSyllable>()) });
                secondResolveGate.TrySetResult(true);
                return Task.FromResult(new LyricsResolveResult(track.Key, alignedDoc, "NativeAligned:Kugou<-NetEase"));
            }

            var initialDoc = new LyricDocument(
                new SourceRef(LyricProvider.Kugou, "136799229:raw"),
                SyncLevel.SyllableSynced,
                289_149,
                new[] { new LyricLine("夕闇迫る雲の上", 1761, 6711, Array.Empty<LyricSyllable>()) });
            return Task.FromResult(new LyricsResolveResult(track.Key, initialDoc, "OnlineRace:Kugou"));
        };

        using var coordinator = new SceneCoordinator(media, lyrics, overlay, @"C:\Temp\SillV040NativeSourceTest", new NoOpStartupRegistrationService(), time);
        await coordinator.StartAsync();

        var trackKey = new TrackKey("テルーの唄|手嶌葵");
        var initialTrack = new TrackMetadata(trackKey, "テルーの唄", new[] { "手嶌葵" }, string.Empty, DurationMs: null);
        media.EmitMedia(new MediaSnapshot(
            Generation: 1,
            SelectedSessionId: "cloudmusic.exe",
            AppId: "cloudmusic.exe",
            Track: initialTrack,
            Cover: null,
            Clock: new ClockAnchor(1, time.GetTimestamp(), 0, 1.0, 0, 0, PlayState.Playing, ClockQuality.StopwatchAnchored),
            Controls: TransportCapabilities.Play | TransportCapabilities.Pause,
            Sessions: Array.Empty<SessionSummary>()));

        await Task.Delay(50);
        Assert.Single(observedNativeIds);
        Assert.Null(observedNativeIds[0]);
        Assert.Single(media.NotifiedDurations); // External duration notified while track.DurationMs was null

        // Late-arriving elog/webdb enrichment attaches NativeRecordingSource + authoritative DurationMs + EventLog clock
        var enrichedTrack = initialTrack with
        {
            DurationMs = 289_120,
            NativeRecordingSource = new SourceRef(LyricProvider.NetEase, "28566363"),
            PlaybackInstanceId = "28566363_0SWWZ9"
        };
        media.EmitMedia(new MediaSnapshot(
            Generation: 2,
            SelectedSessionId: "cloudmusic.exe",
            AppId: "cloudmusic.exe",
            Track: enrichedTrack,
            Cover: null,
            Clock: new ClockAnchor(2, time.GetTimestamp(), 0, 1.0, 0, 0, PlayState.Playing, ClockQuality.EventLog),
            Controls: TransportCapabilities.Play | TransportCapabilities.Pause,
            Sessions: Array.Empty<SessionSummary>()));

        await secondResolveGate.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(40);

        Assert.Equal(2, observedNativeIds.Count);
        Assert.Equal("28566363", observedNativeIds[1]);
        Assert.Equal(330, coordinator.CurrentScene.Lyrics?.Lines[0].StartMs);
        // Authoritative track.DurationMs was already known on second resolve -> MUST NOT push foreign inferred duration to clock!
        Assert.Single(media.NotifiedDurations);
        Assert.Equal("网易云事件轴", Sill.App.UI.Pages.PlayersAndFilteringPage.FormatClockQuality(ClockQuality.EventLog));
    }
}
