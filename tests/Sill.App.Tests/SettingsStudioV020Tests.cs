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

        public Task<LyricsResolveResult> ResolveAsync(TrackMetadata track, TrackPreference preference, LyricSettings settings, bool forceBypassCache, CancellationToken cancel) =>
            Task.FromResult(new LyricsResolveResult(track.Key, null, "None"));
        public Task<IReadOnlyList<LyricCandidate>> SearchAsync(TrackMetadata track, string customQuery, LyricSettings settings, CancellationToken cancel) =>
            Task.FromResult<IReadOnlyList<LyricCandidate>>(Array.Empty<LyricCandidate>());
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
        Assert.False(MiniStageMath.IsHoverEvadeActive(floatingUnlocked, beh));
        Assert.True(MiniStageMath.IsHoverEvadeActive(floatingUnlocked with { FloatingLocked = true }, beh));
    }

    [Fact]
    public void AllStaticBrushesPensAndGeometries_AreFrozenForMultiStaSafety()
    {
        foreach (FieldInfo f in typeof(WinShunStudioTokens).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (typeof(Freezable).IsAssignableFrom(f.FieldType))
            {
                var freezable = (Freezable?)f.GetValue(null);
                Assert.NotNull(freezable);
                Assert.True(freezable!.IsFrozen, $"WinShunStudioTokens.{f.Name} must be frozen.");
            }
        }

        foreach (FieldInfo f in typeof(StudioIcons).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (typeof(Freezable).IsAssignableFrom(f.FieldType))
            {
                var freezable = (Freezable?)f.GetValue(null);
                Assert.NotNull(freezable);
                Assert.True(freezable!.IsFrozen, $"StudioIcons.{f.Name} must be frozen.");
            }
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
}
