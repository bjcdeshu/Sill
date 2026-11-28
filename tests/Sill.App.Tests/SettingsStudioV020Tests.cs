#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Sill.App.Hotkeys;
using Sill.App.Platform;
using Sill.App.Services;
using Sill.App.UI;
using Sill.App.UI.Controls;
using Sill.App.UI.Pages;
using Sill.App.UI.Stage;
using Sill.Contracts;
using Xunit;

namespace Sill.App.Tests;

public sealed class SettingsStudioV020Tests
{
    private sealed class StubHotkeyBackend : IWin32HotkeyBackend
    {
        public event Action<int>? HotkeyPressed { add { } remove { } }
        public HashSet<int> RegisteredIds { get; } = new();
        public int RegisterCalls { get; private set; }
        public int UnregisterCalls { get; private set; }

        public bool TryRegister(int id, HotModifiers modifiers, int virtualKey, out int win32Error)
        {
            RegisterCalls++;
            RegisteredIds.Add(id);
            win32Error = 0;
            return true;
        }

        public void Unregister(int id)
        {
            UnregisterCalls++;
            RegisteredIds.Remove(id);
        }

        public T InvokeOnHotkeyThread<T>(Func<T> action) => action();
        public void Dispose() { }
    }

    private sealed class StubCoordinatorDeps :
        IMediaModule, IMediaSessionService, IEnvironmentWatcher, ISpectrumAnalyzer,
        ILyricsModule, ILyricsEngine, IUserStateStore, IHabitImporter,
        IOverlayModule, IOverlayController
    {
        public MediaSnapshot Current { get; set; } = MediaSnapshot.Empty;
        EnvironmentSnapshot IEnvironmentWatcher.Current => EnvCurrent;
        public EnvironmentSnapshot EnvCurrent { get; set; } = EnvironmentSnapshot.Default;
        public UserState Stored { get; set; } = UserState.CreateDefault();
        public string? LastSelectedMonitorId { get; private set; }

        public event Action<MediaSnapshot>? Changed;
        event Action<EnvironmentSnapshot>? IEnvironmentWatcher.Changed { add { } remove { } }
        event Action<SpectrumFrame>? ISpectrumAnalyzer.Changed { add { } remove { } }
        public event Action<AppCommand>? CommandRequested { add { } remove { } }
        public event Action<OverlayActivity>? ActivityChanged;

        public IMediaSessionService CreateSessionService() => this;
        public IEnvironmentWatcher CreateEnvironmentWatcher() => this;
        public ISpectrumAnalyzer CreateSpectrumAnalyzer() => this;
        public ILyricsEngine CreateLyricsEngine(string dataRoot) => this;
        public IUserStateStore CreateStateStore(string dataRoot) => this;
        public IHabitImporter CreateHabitImporter() => this;
        public IOverlayController CreateOverlayController() => this;

        public Task StartAsync(MediaSettings settings, CancellationToken cancel) => Task.CompletedTask;
        public Task ConfigureAsync(MediaSettings settings, CancellationToken cancel) => Task.CompletedTask;
        public Task<bool> ExecuteAsync(string sessionId, MediaCommand command, CancellationToken cancel) => Task.FromResult(true);
        public void NotifyExternalTrackDuration(TrackKey key, long inferredDurationMs) { }

        public void Start(string? targetMonitorId) => LastSelectedMonitorId = targetMonitorId;
        public void SelectMonitor(string? targetMonitorId) => LastSelectedMonitorId = targetMonitorId;
        public void Configure(bool active, int bandCount) { }

        public Func<TrackMetadata, string, CancellationToken, Task<IReadOnlyList<LyricCandidate>>>? OnSearch { get; set; }
        public Func<TrackMetadata, TrackPreference, LyricSettings, bool, CancellationToken, Task<LyricsResolveResult>>? OnResolve { get; set; }

        public Task<LyricsResolveResult> ResolveAsync(TrackMetadata track, TrackPreference preference, LyricSettings settings, bool forceBypassCache, CancellationToken cancel) =>
            OnResolve is not null
                ? OnResolve(track, preference, settings, forceBypassCache, cancel)
                : Task.FromResult(new LyricsResolveResult(track.Key, null, "None"));
        public Task<IReadOnlyList<LyricCandidate>> SearchAsync(TrackMetadata track, string customQuery, LyricSettings settings, CancellationToken cancel) =>
            OnSearch is not null
                ? OnSearch(track, customQuery, cancel)
                : Task.FromResult<IReadOnlyList<LyricCandidate>>(Array.Empty<LyricCandidate>());
        public Task<LyricDocument?> FetchBySourceAsync(SourceRef source, bool preferSimplifiedChinese, CancellationToken cancel) =>
            Task.FromResult<LyricDocument?>(null);

        public Task<UserState> ReadAsync(CancellationToken cancel) => Task.FromResult(Stored);
        public Task<bool> TryCommitAsync(long expectedRevision, UserState nextState, CancellationToken cancel)
        {
            if (Stored.Revision != expectedRevision) return Task.FromResult(false);
            Stored = nextState with { Revision = expectedRevision + 1 };
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ImportCandidateSource>> DiscoverAsync(string? customFolder, CancellationToken cancel) =>
            Task.FromResult<IReadOnlyList<ImportCandidateSource>>(Array.Empty<ImportCandidateSource>());
        public Task<ImportPreview> BuildPreviewAsync(ImportCandidateSource source, UserState baseline, CancellationToken cancel) =>
            Task.FromResult(new ImportPreview("fp", 0, baseline, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()));

        void IOverlayController.Start() => ActivityChanged?.Invoke(new OverlayActivity(true, true, false, true));
        public void ApplyScene(OverlayScene scene) { }
        public void UpdateSpectrum(SpectrumFrame frame) { }
        public void EmitMedia(MediaSnapshot m) { Current = m; Changed?.Invoke(m); }
        public void Dispose() { }
    }

    [Fact]
    public void MiniStageMath_AndGlassOpacityHelpers_RoundTripAccurately()
    {
        double islandW = 140.0;
        double islandH = 20.0;

        // Default null -> (0.5, 0.85)
        (double defX, double defY) = MiniStageMath.ToStage(null, null, islandW, islandH);
        (double rtNx, double rtNy) = MiniStageMath.ToNormalized(defX, defY, islandW, islandH);
        Assert.Equal(0.5, rtNx);
        Assert.Equal(0.85, rtNy);

        // Edge extremes (0,0) and (1,1) stay inside SafeMarginDip
        (double x0, double y0) = MiniStageMath.ToStage(0.0, 0.0, islandW, islandH);
        Assert.Equal(MiniStageMath.SafeMarginDip, x0, 3);
        Assert.Equal(MiniStageMath.SafeMarginDip, y0, 3);

        (double x1, double y1) = MiniStageMath.ToStage(1.0, 1.0, islandW, islandH);
        Assert.Equal(MiniStageMath.ScreenWidthDip - islandW - MiniStageMath.SafeMarginDip, x1, 3);
        Assert.Equal(MiniStageMath.ScreenHeightDip - islandH - MiniStageMath.SafeMarginDip, y1, 3);

        // Horizontal growth anchor descriptions
        Assert.Equal("左锚向右延展", MiniStageMath.DescribeHorizontalGrowthAnchor(0.12));
        Assert.Equal("居中对称延展", MiniStageMath.DescribeHorizontalGrowthAnchor(0.50));
        Assert.Equal("右锚向左延展", MiniStageMath.DescribeHorizontalGrowthAnchor(0.88));

        // Glass opacity 0%..100% round-trip preserving #16161A base RGB
        foreach (int pct in new[] { 0, 20, 35, 54, 78, 100 })
        {
            uint argb = WinShunStudioTokens.WithOpacityPercent(0x8A16161A, pct);
            Assert.Equal(0x0016161Au, argb & 0x00FFFFFFu);
            Assert.Equal(pct, WinShunStudioTokens.ArgbToOpacityPercent(argb));
        }

        // Effective shape/vanish & hover-evade rules in Floating mode
        AppearanceSettings floatingUnlocked = new AppearanceSettings(
            Shape: GlassShape.FlushBottomTab,
            Vanish: VanishStyle.SlideIntoBezel,
            DockMode: IslandDockMode.Floating,
            FloatingLocked: false);
        BehaviorSettings beh = new BehaviorSettings(HoverHide: true);

        Assert.Equal(GlassShape.MicroGapPill, MiniStageMath.ResolveEffectiveShape(floatingUnlocked));
        Assert.Equal(VanishStyle.OpticalDissolve, MiniStageMath.ResolveEffectiveVanish(floatingUnlocked));
        Assert.True(MiniStageMath.IsHoverEvadeActive(floatingUnlocked, beh));
        Assert.False(MiniStageMath.IsHoverEvadeActive(floatingUnlocked, beh with { HoverHide = false }));
    }

    [Fact]
    public async Task StudioPalette_FallbackIsFrozenAndMultiStaLiveApplyThemeMutatesSafely()
    {
        // 1. On an uninitialized background thread, StudioPalette.Current returns a strictly frozen fallback snapshot
        Exception? bgErr = null;
        var bgThread = new Thread(() =>
        {
            try
            {
                Assert.False(StudioPalette.HasCurrentThreadPalette);
                Assert.True(StudioPalette.Current.IsFrozen);
                foreach (PropertyInfo p in typeof(WinShunStudioTokens).GetProperties(BindingFlags.Public | BindingFlags.Static))
                {
                    if (typeof(Freezable).IsAssignableFrom(p.PropertyType))
                    {
                        var freezable = (Freezable?)p.GetValue(null);
                        Assert.NotNull(freezable);
                        Assert.True(freezable!.IsFrozen, $"Fallback WinShunStudioTokens.{p.Name} must be frozen on uninitialized threads.");
                    }
                }
            }
            catch (Exception ex)
            {
                bgErr = ex;
            }
        });
        bgThread.Start();
        Assert.True(bgThread.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(bgErr);

        foreach (FieldInfo f in typeof(StudioIcons).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (typeof(Freezable).IsAssignableFrom(f.FieldType))
            {
                var freezable = (Freezable?)f.GetValue(null);
                Assert.NotNull(freezable);
                Assert.True(freezable!.IsFrozen, $"StudioIcons.{f.Name} must be frozen.");
            }
        }

        // 2. Reopen SettingsStudioWindow across two distinct STA threads and flip Dark <-> Light live on all 6 pages!
        var deps = new StubCoordinatorDeps();
        using var coordinator = new SceneCoordinator(deps, deps, deps, @"C:\Temp\SillPaletteLiveThemeTest", new NoOpStartupRegistrationService());
        await coordinator.StartAsync();

        var backend = new StubHotkeyBackend();
        using var hotkeyManager = new GlobalHotkeyManager(backend, reclaimInterval: Timeout.InfiniteTimeSpan);
        hotkeyManager.ApplyBindings(coordinator.CurrentScene.Settings.Hotkeys);

        for (int staRun = 0; staRun < 2; staRun++)
        {
            Exception? staErr = null;
            var sta = new Thread(() =>
            {
                try
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

                    var window = new SettingsStudioWindow(coordinator, hotkeyManager, StudioInitialTab.Appearance);
                    foreach (StudioInitialTab tab in Enum.GetValues<StudioInitialTab>())
                    {
                        window.SelectTab(tab);
                    }

                    // Ensure per-STA palette brushes and pens were NEVER frozen by ControlTemplate sealing or Pen creation
                    Assert.False(StudioPalette.Current.IsFrozen);
                    Assert.False(WinShunStudioTokens.WindowBackgroundBrush.IsFrozen);
                    Assert.False(WinShunStudioTokens.PopupSurfaceBrush.IsFrozen);
                    Assert.False(WinShunStudioTokens.FocusRingPen.IsFrozen);
                    Assert.False(WinShunStudioTokens.PillActiveBorderPen.IsFrozen);

                    // Live switch Dark -> Light -> Dark -> Light
                    window.ApplyTheme(isLight: true);
                    Assert.True(window.IsLightTheme);
                    Assert.Equal(StudioPaletteColors.Light.WindowBackground, WinShunStudioTokens.WindowBackgroundBrush.Color);
                    Assert.Equal(StudioPaletteColors.Light.CardSurface, WinShunStudioTokens.CardSurfaceBrush.Color);
                    Assert.Equal(StudioPaletteColors.Light.PrimaryText, WinShunStudioTokens.PrimaryTextBrush.Color);
                    Assert.Equal(StudioPaletteColors.Light.Accent, WinShunStudioTokens.AccentCyanBrush.Color);

                    window.ApplyTheme(isLight: false);
                    Assert.False(window.IsLightTheme);
                    Assert.Equal(StudioPaletteColors.Dark.WindowBackground, WinShunStudioTokens.WindowBackgroundBrush.Color);
                    Assert.Equal(StudioPaletteColors.Dark.CardSurface, WinShunStudioTokens.CardSurfaceBrush.Color);
                    Assert.Equal(StudioPaletteColors.Dark.PrimaryText, WinShunStudioTokens.PrimaryTextBrush.Color);
                    Assert.Equal(StudioPaletteColors.Dark.Accent, WinShunStudioTokens.AccentCyanBrush.Color);

                    window.ApplyTheme(isLight: true);
                    Assert.True(window.IsLightTheme);

                    window.DisposeBindings();
                    dispatcher.InvokeShutdown();
                }
                catch (Exception ex)
                {
                    staErr = ex;
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            Assert.True(sta.Join(TimeSpan.FromSeconds(10)));
            Assert.Null(staErr);
        }
    }

    [Fact]
    public void HotkeySuspendForCapture_AndChordValidation_EnforceSafetyRules()
    {
        var backend = new StubHotkeyBackend();
        using var mgr = new GlobalHotkeyManager(backend, reclaimInterval: Timeout.InfiniteTimeSpan);

        var defaults = AppSettings.CreateDefault().Hotkeys;
        mgr.ApplyBindings(defaults);
        Assert.Equal(2, backend.RegisteredIds.Count);

        int statusEventsDuringSuspend = 0;
        mgr.StatusChanged += _ => statusEventsDuringSuspend++;

        using (IDisposable token = mgr.SuspendForCapture())
        {
            // While suspended, native hotkeys are unregistered so WPF PreviewKeyDown receives the chord
            Assert.Empty(backend.RegisteredIds);
            Assert.Equal(0, statusEventsDuringSuspend);

            // Updating bindings while suspended defers registration until token disposal
            var custom = new[]
            {
                new HotkeyBinding(AppCommandKind.ToggleVisible, HotModifiers.Control | HotModifiers.Alt, 0x4B),
                defaults[1]
            };
            mgr.ApplyBindings(custom);
            Assert.Empty(backend.RegisteredIds);
        }

        Assert.Equal(2, backend.RegisteredIds.Count);
        Assert.Equal(1, statusEventsDuringSuspend);
        Assert.Equal("Ctrl+Alt+K", mgr.GetStatusFor(AppCommandKind.ToggleVisible)?.EffectiveChordText);

        // Chord validation checks
        Assert.NotNull(StudioHotkeyRecorder.ValidateChord(HotModifiers.Win | HotModifiers.Shift, 0x44));
        Assert.NotNull(StudioHotkeyRecorder.ValidateChord(HotModifiers.Shift, 0x44)); // Shift+D hijacks typing
        Assert.NotNull(StudioHotkeyRecorder.ValidateChord(HotModifiers.Alt, 0x73));   // Alt+F4 OS reserved
        Assert.Null(StudioHotkeyRecorder.ValidateChord(HotModifiers.None, 0x77));     // Standalone F8 allowed
        Assert.Null(StudioHotkeyRecorder.ValidateChord(HotModifiers.Alt | HotModifiers.Shift, 0x44));

        var other = new HotkeyBinding(AppCommandKind.RefreshLyrics, HotModifiers.Alt | HotModifiers.Shift, 0x52);
        Assert.NotNull(StudioHotkeyRecorder.ValidateChord(HotModifiers.Alt | HotModifiers.Shift, 0x52, other, "重新匹配歌词"));

        // Standalone F1..F24 (e.g. F8 = 0x77) registers in GlobalHotkeyManager while bare letters (0x44) are skipped
        var fKeyBindings = new[]
        {
            new HotkeyBinding(AppCommandKind.ToggleVisible, HotModifiers.None, 0x77), // F8
            new HotkeyBinding(AppCommandKind.RefreshLyrics, HotModifiers.None, 0x44)  // Bare 'D' -> ignored
        };
        IReadOnlyList<HotkeyBindingStatus> fKeyStatus = mgr.ApplyBindings(fKeyBindings);
        Assert.Single(fKeyStatus);
        Assert.Equal("F8", fKeyStatus[0].EffectiveChordText);
        Assert.Equal(HotkeyRegistrationState.RegisteredPreferred, fKeyStatus[0].State);
    }

    [Fact]
    public async Task SearchRace_ClockTickRowPreservation_DefaultResetConflict_AndDoubleOpenGuard_Hold()
    {
        var deps = new StubCoordinatorDeps();
        using var coordinator = new SceneCoordinator(deps, deps, deps, @"C:\Temp\SillStudioRaceTest", new NoOpStartupRegistrationService());
        await coordinator.StartAsync();

        var backend = new StubHotkeyBackend();
        using var hotkeyManager = new GlobalHotkeyManager(backend, reclaimInterval: Timeout.InfiniteTimeSpan);
        hotkeyManager.ApplyBindings(coordinator.CurrentScene.Settings.Hotkeys);

        // 1. Rapid double-open guard on LazyStudioHost (headlessTestMode: true so zero focus steal!):
        // OpenSettings + OpenLyricSearch within 0ms spawns ONLY 1 STA thread and lands on SearchAndMigration!
        using (var host = new LazyStudioHost(coordinator, hotkeyManager, headlessTestMode: true))
        {
            host.OpenSettings();
            host.OpenLyricSearch();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (host.CurrentTabSnapshot is null && sw.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(15);
            }

            Assert.True(host.IsStudioOpen);
            Assert.Equal(1, host.SpawnedThreadCount);
            Assert.Equal(StudioInitialTab.SearchAndMigration, host.CurrentTabSnapshot);
        }

        // 2. Verify STA page behaviors: Search race + cancelled search finally guard + clock-tick row preservation + default-reset conflict
        Exception? staError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

                static void WaitWithDispatcherPump(Task task)
                {
                    if (task.IsCompleted)
                    {
                        task.GetAwaiter().GetResult();
                        return;
                    }
                    var frame = new DispatcherFrame();
                    _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                    Dispatcher.PushFrame(frame);
                    task.GetAwaiter().GetResult();
                }

                using var writer = new StudioSettingsWriter(coordinator, dispatcher, () => { }, _ => { });

                // 2a. StudioHotkeyRecorder.RestoreDefaultFromUser refuses duplicate if other command took Alt+Shift+D
                var customCurrent = new HotkeyBinding(AppCommandKind.ToggleVisible, HotModifiers.Control | HotModifiers.Alt, 0x4B);
                var defaultToggle = new HotkeyBinding(AppCommandKind.ToggleVisible, HotModifiers.Alt | HotModifiers.Shift, 0x44);
                var conflictingOther = new HotkeyBinding(AppCommandKind.RefreshLyrics, HotModifiers.Alt | HotModifiers.Shift, 0x44);

                using var recorder = new StudioHotkeyRecorder(
                    hotkeyManager,
                    AppCommandKind.ToggleVisible,
                    customCurrent,
                    defaultToggle,
                    (m, vk) => StudioHotkeyRecorder.ValidateChord(m, vk, conflictingOther, "重新匹配歌词"));

                bool capturedFired = false;
                recorder.UserCaptured += _ => capturedFired = true;
                recorder.RestoreDefaultFromUser();
                Assert.False(capturedFired);
                Assert.Equal(customCurrent, recorder.Binding);

                // 2b. PlayersAndFilteringPage preserves Session row UIElement across clock-only MediaSnapshot ticks
                var trackA = new TrackMetadata(new TrackKey("jay|晴天"), "晴天", new[] { "周杰伦" }, "叶惠美", 269_000);
                var sess = new[] { new SessionSummary("ncm", "cloudmusic.exe", "网易云音乐", PlayState.Playing, true) };
                var mediaTick1 = new MediaSnapshot(10, "ncm", "cloudmusic.exe", trackA, null, new ClockAnchor(1, 100, 1000, 1.0, 0, 0, PlayState.Playing, ClockQuality.Reported), TransportCapabilities.Play, sess);
                deps.EmitMedia(mediaTick1);

                using var playersPage = new PlayersAndFilteringPage(writer, coordinator.CurrentScene);
                playersPage.Apply(new Sill.App.UI.Pages.StudioSceneSnapshot(coordinator.CurrentScene, hotkeyManager.GetStatuses(), null), Sill.App.UI.Pages.StudioDirtyFlags.All);
                UIElement? rowBeforeTick = playersPage.FirstRenderedSessionRow;
                Assert.NotNull(rowBeforeTick);

                // Emit clock-only tick (Generation 11, PositionMs 2000, identical session state)
                var mediaTick2 = mediaTick1 with { Generation = 11, Clock = mediaTick1.Clock with { Revision = 2, PositionMs = 2000 } };
                deps.EmitMedia(mediaTick2);
                playersPage.Apply(new Sill.App.UI.Pages.StudioSceneSnapshot(coordinator.CurrentScene, hotkeyManager.GetStatuses(), null), Sill.App.UI.Pages.StudioDirtyFlags.Media);
                Assert.Same(rowBeforeTick, playersPage.FirstRenderedSessionRow);

                // 2c. SearchAndMigrationPage purges Track A results on Track B search & guards cancelled search finally
                deps.OnSearch = (_, q, _) =>
                {
                    if (q.Contains("晴天"))
                    {
                        IReadOnlyList<LyricCandidate> resA = new[]
                        {
                            new LyricCandidate(new SourceRef(LyricProvider.QQMusic, "97773"), "晴天", "周杰伦", "叶惠美", 269_000, SyncLevel.SyllableSynced, 1.0, "")
                        };
                        return Task.FromResult(resA);
                    }
                    return Task.FromResult<IReadOnlyList<LyricCandidate>>(Array.Empty<LyricCandidate>());
                };

                using var searchPage = new Sill.App.UI.Pages.SearchAndMigrationPage(coordinator, writer, coordinator.CurrentScene);
                searchPage.TriggerSearchAsync("晴天 周杰伦").GetAwaiter().GetResult();
                Assert.Equal(1, searchPage.RenderedCandidateCount);
                UIElement? candRow1 = searchPage.FirstRenderedCandidateRow;
                Assert.NotNull(candRow1);

                // Clock-only tick preserves candidate row button instance!
                var mediaTick3 = mediaTick2 with { Generation = 12, Clock = mediaTick2.Clock with { Revision = 3, PositionMs = 3000 } };
                deps.EmitMedia(mediaTick3);
                searchPage.Apply(new Sill.App.UI.Pages.StudioSceneSnapshot(coordinator.CurrentScene, hotkeyManager.GetStatuses(), null), Sill.App.UI.Pages.StudioDirtyFlags.Media);
                Assert.Same(candRow1, searchPage.FirstRenderedCandidateRow);

                // Switch to Track B and start slow Search B1 -> Track A's rows MUST be cleared and stay 0 during mid-flight media ticks!
                var trackB = new TrackMetadata(new TrackKey("jay|搁浅"), "搁浅", new[] { "周杰伦" }, "七里香", 240_000);
                deps.EmitMedia(mediaTick3 with { Generation = 13, Track = trackB });

                var b1Gate = new TaskCompletionSource<IReadOnlyList<LyricCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
                var b2Gate = new TaskCompletionSource<IReadOnlyList<LyricCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
                int searchCall = 0;
                deps.OnSearch = (_, _, _) => Interlocked.Increment(ref searchCall) == 1 ? b1Gate.Task : b2Gate.Task;

                Task searchB1 = searchPage.TriggerSearchAsync("搁浅 周杰伦");
                Assert.Equal(0, searchPage.RenderedCandidateCount);
                Assert.False(searchPage.IsSearchButtonEnabled);

                // Mid-flight media tick while B1 is pending MUST NOT resurrect Track A's rows!
                deps.EmitMedia(mediaTick3 with { Generation = 14, Track = trackB, Clock = mediaTick3.Clock with { Revision = 4, PositionMs = 4000 } });
                searchPage.Apply(new Sill.App.UI.Pages.StudioSceneSnapshot(coordinator.CurrentScene, hotkeyManager.GetStatuses(), null), Sill.App.UI.Pages.StudioDirtyFlags.Media);
                Assert.Equal(0, searchPage.RenderedCandidateCount);

                // Start Search B2 (cancels B1), then let B1 finish -> button must remain disabled while B2 is still running!
                Task searchB2 = searchPage.TriggerSearchAsync("搁浅 周杰伦 完整版");
                b1Gate.TrySetResult(Array.Empty<LyricCandidate>());
                WaitWithDispatcherPump(searchB1);
                Assert.False(searchPage.IsSearchButtonEnabled);

                b2Gate.TrySetResult(new[]
                {
                    new LyricCandidate(new SourceRef(LyricProvider.QQMusic, "102065750"), "搁浅", "周杰伦", "七里香", 240_000, SyncLevel.SyllableSynced, 1.0, "")
                });
                WaitWithDispatcherPump(searchB2);
                Assert.True(searchPage.IsSearchButtonEnabled);
                Assert.Equal(1, searchPage.RenderedCandidateCount);

                dispatcher.InvokeShutdown();
            }
            catch (Exception ex)
            {
                staError = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(staError);
    }

    [Fact]
    public async Task SettingsStudioWindow_ConstructsNavigatesAllSixPagesAndReopensOnSecondStaThreadCleanly()
    {
        var deps = new StubCoordinatorDeps();
        using var coordinator = new SceneCoordinator(deps, deps, deps, @"C:\Temp\SillStudioV020Test", new NoOpStartupRegistrationService());
        await coordinator.StartAsync();

        var backend = new StubHotkeyBackend();
        using var hotkeyManager = new GlobalHotkeyManager(backend, reclaimInterval: Timeout.InfiniteTimeSpan);
        hotkeyManager.ApplyBindings(coordinator.CurrentScene.Settings.Hotkeys);

        // Verify effective monitor resolution when Floating pill moves to DISPLAY2
        await coordinator.UpdateSettingsAsync(s => s with
        {
            Appearance = s.Appearance with { DockMode = IslandDockMode.Floating, FloatingMonitorId = "DISPLAY2" }
        });
        Assert.Equal("DISPLAY2", deps.LastSelectedMonitorId);

        // Open, exercise all 6 pages, pump a live scene, and close on STA Thread #1, then repeat on STA Thread #2!
        for (int run = 0; run < 2; run++)
        {
            Exception? staError = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var window = new SettingsStudioWindow(coordinator, hotkeyManager, StudioInitialTab.Appearance);
                    foreach (StudioInitialTab tab in Enum.GetValues<StudioInitialTab>())
                    {
                        window.SelectTab(tab);
                    }

                    // Trigger live MediaSnapshot while Studio is open
                    var track = new TrackMetadata(new TrackKey("jay|搁浅"), "搁浅", new[] { "周杰伦" }, "七里香", 240_000);
                    deps.EmitMedia(new MediaSnapshot(
                        run + 1,
                        "cloudmusic.exe",
                        "cloudmusic.exe",
                        track,
                        null,
                        new ClockAnchor(1, 100, 12_000, 1.0, 0, 0, PlayState.Playing, ClockQuality.Probed),
                        TransportCapabilities.Play | TransportCapabilities.Pause,
                        new[] { new SessionSummary("cloudmusic.exe", "cloudmusic.exe", "网易云音乐", PlayState.Playing, false) }));

                    // Flush queued Background dispatcher operations
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

                    window.DisposeBindings();
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
            Assert.Null(staError);
        }
    }

    private sealed class SelectiveConflictHotkeyBackend : IWin32HotkeyBackend
    {
        public event Action<int>? HotkeyPressed { add { } remove { } }
        public HashSet<(HotModifiers Modifiers, int Vk)> OccupiedExternally { get; } = new();
        public HashSet<(HotModifiers Modifiers, int Vk)> ClaimedBySill { get; } = new();

        public bool TryRegister(int id, HotModifiers modifiers, int virtualKey, out int win32Error)
        {
            if (OccupiedExternally.Contains((modifiers, virtualKey)) || !ClaimedBySill.Add((modifiers, virtualKey)))
            {
                win32Error = GlobalHotkeyManager.ErrorHotkeyAlreadyRegistered;
                return false;
            }
            win32Error = 0;
            return true;
        }

        public void Unregister(int id) { }
        public T InvokeOnHotkeyThread<T>(Func<T> action) => action();
        public void Dispose() { }
    }

    [Fact]
    public async Task DualAuditRegressions_StageContinuousThresholds_SchemaV2Migration_CacheHealBypass_AndHotkeyTwoPass()
    {
        // 1. MiniStageMath threshold continuity across 0.24 and 0.76 + wide centered pill (> 166.4 DIP) preserving 0.5 center anchor
        double pillW = 128.0;
        double pillH = 18.0;
        for (double stageX = 10.0; stageX <= MiniStageMath.ScreenWidthDip - pillW - 10.0; stageX += 4.0)
        {
            (double nx, double ny) = MiniStageMath.ToNormalized(stageX, 81.0, pillW, pillH);
            (double rtX, double rtY) = MiniStageMath.ToStage(nx, ny, pillW, pillH);
            Assert.True(Math.Abs(rtX - stageX) <= 0.6, $"Expected smooth stage X round-trip at {stageX}, got {rtX} (nx={nx})");
            Assert.True(Math.Abs(rtY - 81.0) <= 0.6, $"Expected smooth stage Y round-trip at 81.0, got {rtY} (ny={ny})");
        }

        double widePillW = 190.0; // > 166.4 DIP (at 135%..150% scale)
        (double wideCenterNx, _) = MiniStageMath.ToNormalized((MiniStageMath.ScreenWidthDip - widePillW) * 0.5, 81.0, widePillW, pillH);
        Assert.Equal(0.5, wideCenterNx);

        // Explicit legacy 65% clamps to 85% instead of 100%
        UserState explicit65 = SceneCoordinator.UpgradeAndSanitizeState(new UserState(
            1, 2, AppSettings.CreateDefault() with { Appearance = new AppearanceSettings(ScalePercent: 65) },
            new Dictionary<string, TrackPreference>(), Array.Empty<string>()));
        Assert.Equal(85, explicit65.Settings.Appearance.ScalePercent);

        // 2. GlobalHotkeyManager two-pass registration: ToggleVisible fallback (Alt+Shift+L) must NOT steal RefreshLyrics's preferred Alt+Shift+L
        var conflictBackend = new SelectiveConflictHotkeyBackend();
        conflictBackend.OccupiedExternally.Add((HotModifiers.Alt | HotModifiers.Shift, 0x44)); // Alt+Shift+D occupied externally
        using var hkMgr = new GlobalHotkeyManager(conflictBackend, reclaimInterval: Timeout.InfiniteTimeSpan);
        IReadOnlyList<HotkeyBindingStatus> hkStatuses = hkMgr.ApplyBindings(new[]
        {
            new HotkeyBinding(AppCommandKind.ToggleVisible, HotModifiers.Alt | HotModifiers.Shift, 0x44),
            new HotkeyBinding(AppCommandKind.RefreshLyrics, HotModifiers.Alt | HotModifiers.Shift, 0x4C) // User bound Refresh to Alt+Shift+L
        });
        Assert.Equal(HotkeyRegistrationState.Unavailable, hkStatuses[0].State);
        Assert.Equal(HotkeyRegistrationState.RegisteredPreferred, hkStatuses[1].State);
        Assert.Equal(0x4C, hkStatuses[1].EffectiveVirtualKey);

        // 3. SchemaVersion 1 -> 2 ScalePercent 75 -> 100 startup migration persisted & preserved across OffsetPlus100,
        //    plus forceBypassCache=true on mid-song duration mismatch heal and PreferWordSynced toggle!
        var bypassFlags = new List<bool>();
        var deps = new StubCoordinatorDeps
        {
            Stored = new UserState(
                SchemaVersion: 1,
                Revision: 3,
                Settings: AppSettings.CreateDefault() with
                {
                    Appearance = new AppearanceSettings(ScalePercent: 75),
                    Lyrics = LyricSettings.CreateDefault() with { PreferWordSynced = false }
                },
                TrackOverrides: new Dictionary<string, TrackPreference>(StringComparer.Ordinal),
                AppliedImportFingerprints: new[] { "v1" }),
            OnResolve = (track, _, _, forceBypass, _) =>
            {
                lock (bypassFlags) { bypassFlags.Add(forceBypass); }
                long dur = track.DurationMs ?? 59_000L;
                var doc = new LyricDocument(
                    new SourceRef(LyricProvider.Kugou, "k1"),
                    SyncLevel.LineSynced,
                    dur,
                    new[] { new LyricLine("test", 0, 2000, Array.Empty<LyricSyllable>()) });
                return Task.FromResult(new LyricsResolveResult(track.Key, doc, "Test"));
            }
        };

        using var coordinator = new SceneCoordinator(deps, deps, deps, @"C:\Temp\SillDualAuditV020", new NoOpStartupRegistrationService());
        await coordinator.StartAsync();

        Assert.Equal(UserState.CurrentSchemaVersion, deps.Stored.SchemaVersion);
        Assert.Equal(100, coordinator.CurrentScene.Settings.Appearance.ScalePercent);
        Assert.Equal(100, deps.Stored.Settings.Appearance.ScalePercent);

        // Start duration-less track -> resolves with forceBypassCache = false (59s clip)
        var tKey = new TrackKey("cloudmusic|搁浅|周杰伦");
        deps.EmitMedia(new MediaSnapshot(
            1, "s1", "cloudmusic.exe",
            new TrackMetadata(tKey, "搁浅", new[] { "周杰伦" }, "", DurationMs: null),
            null,
            new ClockAnchor(1, 100, 0, 1.0, 0, 0, PlayState.Playing, ClockQuality.Probed),
            TransportCapabilities.Play,
            Array.Empty<SessionSummary>()));
        await Task.Delay(50);
        lock (bypassFlags) { Assert.Contains(false, bypassFlags); }

        // Offset nudge must preserve migrated 100% ScalePercent
        await coordinator.HandleCommandAsync(new AppCommand(AppCommandKind.OffsetPlus100));
        Assert.Equal(100, coordinator.CurrentScene.Settings.Appearance.ScalePercent);

        // UIA discovers real 240,000ms duration (> 12s mismatch vs 59,000ms) -> re-resolves allowing |d:<bucket> cache check first (forceBypassCache = false)
        lock (bypassFlags) { bypassFlags.Clear(); }
        deps.EmitMedia(new MediaSnapshot(
            2, "s1", "cloudmusic.exe",
            new TrackMetadata(tKey, "搁浅", new[] { "周杰伦" }, "", DurationMs: 240_000),
            null,
            new ClockAnchor(2, 200, 1000, 1.0, 0, 0, PlayState.Playing, ClockQuality.Probed),
            TransportCapabilities.Play,
            Array.Empty<SessionSummary>()));
        await Task.Delay(50);
        lock (bypassFlags) { Assert.Equal(new[] { false }, bypassFlags); }

        // Toggling PreferWordSynced ON -> must re-resolve with forceBypassCache = true!
        lock (bypassFlags) { bypassFlags.Clear(); }
        await coordinator.UpdateSettingsAsync(s => s with { Lyrics = s.Lyrics with { PreferWordSynced = true } });
        await Task.Delay(50);
        lock (bypassFlags) { Assert.Equal(new[] { true }, bypassFlags); }
    }
}
