#nullable enable
using Sill.Contracts;
using Sill.Overlay.Geometry;
using Sill.Overlay.Interaction;
using Xunit;

namespace Sill.Overlay.Tests;

public sealed class HoverEvadeStateMachineTests
{
    private static readonly RectPx Monitor = new(0, 0, 2560, 1440);
    private static readonly RectPx NarrowPill = new(1180, 1400, 1380, 1440);   // 200px wide
    private static readonly RectPx ExpandedBox = new(1080, 1360, 1480, 1440);  // 400x80 expanded

    [Fact]
    public void AdaptivePollingCadence_IsZeroSuppressed_200MsFar_8MsNear_And33MsRestingInKeepOut()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings();

        // Suppressed -> 0 wakeups
        var sup = sm.Step(
            new CursorObservation(1000, 1280, 500, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: true, forceExpandedByScene: false);
        Assert.Equal(OverlayInteractionState.PausedDormant, sup.State);
        Assert.Equal(0, sup.RecommendedPollIntervalMs);

        // Far cursor (Y = 500 < 1440 - 240) -> 200ms
        var far = sm.Step(
            new CursorObservation(1200, 1280, 500, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false);
        Assert.Equal(OverlayInteractionState.DockedActive, far.State);
        Assert.Equal(200, far.RecommendedPollIntervalMs);

        // Near-zone cursor (Y = 1260 >= 1200) -> 8ms (120Hz)
        var near = sm.Step(
            new CursorObservation(1220, 900, 1260, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false);
        Assert.Equal(OverlayInteractionState.DockedActive, near.State);
        Assert.Equal(8, near.RecommendedPollIntervalMs);

        // Hover onto pill -> GhostClickThrough; after >5000ms cursor idle inside keepOutBox, polls at 33ms!
        sm.Step(
            new CursorObservation(1300, 1280, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false);
        var ghost = sm.Step(
            new CursorObservation(1500, 1280, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, ghost.State);

        var restingInKeepOut = sm.Step(
            new CursorObservation(7000, 1280, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false);
        Assert.Equal(33, restingInKeepOut.RecommendedPollIntervalMs);
    }

    [Fact]
    public void AsymmetricSongWideWMaxKeepOut_AndDragLock_EliminateShortLineFlicker()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings(HoverRestoreDelayMs: 160);

        sm.NotifyTrackAndSongMaxWidth("song-1", candidateWidthPx: 760, maxAllowedWidthPx: 900);

        var initial = sm.Step(new CursorObservation(0, 700, 1418, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.DockedActive, initial.State);

        var evade = sm.Step(new CursorObservation(10, 1450, 1425, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.EvadingOut, evade.State);
        Assert.True(evade.IsHoverHidden);

        var ghost = sm.Step(new CursorObservation(200, 1520, 1425, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, ghost.State);

        var stillGhost = sm.Step(new CursorObservation(1200, 1524, 1425, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, stillGhost.State);

        var dragHeld = sm.Step(new CursorObservation(1500, 500, 800, MouseButtonDown: true, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, dragHeld.State);
        var dragStillHeld = sm.Step(new CursorObservation(1800, 500, 800, MouseButtonDown: true, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, dragStillHeld.State);

        sm.Step(new CursorObservation(1850, 500, 800, MouseButtonDown: false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        sm.Step(new CursorObservation(2010, 500, 800, MouseButtonDown: false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var recovering = sm.Step(new CursorObservation(2200, 500, 800, MouseButtonDown: false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.RecoveringIn, recovering.State);

        for (long t = 2200; t <= 2420; t += 15)
        {
            var sample = sm.EvaluateVisualSample(t, VanishStyle.SlideIntoBezel, 40f, 1.25);
            Assert.True(sample.TranslateYPx >= 0f);
            Assert.InRange(sample.Opacity, 0f, 1f);
        }
    }

    [Fact]
    public void CtrlZeroMotionSummon_SummonsStationaryIn200MsEvenFromGhost_ApproachesIn120Ms_AndLatchesOnRelease()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings(
            MiniPlayerModifier: HotModifiers.Control,
            MiniPlayerHoldMs: 120);

        // 1. Approach summon (started outside enterBox): summons in 120ms with zero minimum-displacement hurdle!
        sm.Step(new CursorObservation(0, 900, 1320, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);

        var approachedEarly = sm.Step(new CursorObservation(80, 1280, 1420, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.SummonArmed, approachedEarly.State);
        Assert.False(approachedEarly.IsHoverHidden); // Suppresses EvadingOut while clean Ctrl is held!

        var approachedExpanded = sm.Step(new CursorObservation(125, 1280, 1420, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, approachedExpanded.State);
        Assert.True(approachedExpanded.IsMiniPlayerExpanded);
        Assert.True(approachedExpanded.ShouldShowInputWindow);

        // Latches open after Ctrl release while cursor stays inside ExpandedBox
        var latched = sm.Step(new CursorObservation(250, 1320, 1380, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, latched.State);
        Assert.True(latched.ShouldShowInputWindow);

        // Exits cleanly when cursor moves outside ExpandedBox
        var exited = sm.Step(new CursorObservation(300, 700, 800, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.DockedActive, exited.State);
        Assert.False(exited.ShouldShowInputWindow);

        // 2. Stationary zero-motion summon right after pill vanished into GhostClickThrough: 200ms stationary hold!
        sm.Step(new CursorObservation(400, 1280, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var vanished = sm.Step(new CursorObservation(600, 1280, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, vanished.State);

        // Press Ctrl with 0px cursor movement at (1280, 1420)
        var holdStart = sm.Step(new CursorObservation(700, 1280, 1420, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, holdStart.State);
        Assert.Equal(8, holdStart.RecommendedPollIntervalMs);

        // At +150ms (< 200ms stationary requirement): still GhostClickThrough
        var hold150 = sm.Step(new CursorObservation(850, 1280, 1420, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, hold150.State);

        // At +205ms (>= 200ms): zero-motion summon materializes directly into MiniPlayerExpanded!
        var stationaryExpanded = sm.Step(new CursorObservation(905, 1280, 1420, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, stationaryExpanded.State);
        Assert.True(stationaryExpanded.ShouldShowInputWindow);
    }

    [Fact]
    public void CtrlChordSafety_RejectsCtrlShortcuts_ExtraModifiers_AndWheelZoomWithoutEatingInput()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings(MiniPlayerModifier: HotModifiers.Control, MiniPlayerHoldMs: 120);

        // 1. Typing Ctrl+C (ForeignKeyDown = true) at +60ms contaminates the hold so +250ms NEVER summons!
        sm.Step(new CursorObservation(0, 1280, 1420, false, HotModifiers.Control, ForeignKeyDown: false),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        sm.Step(new CursorObservation(60, 1280, 1420, false, HotModifiers.Control, ForeignKeyDown: true),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var afterChord = sm.Step(new CursorObservation(260, 1280, 1420, false, HotModifiers.Control, ForeignKeyDown: false),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, afterChord.State);
        Assert.False(afterChord.ShouldShowInputWindow);

        // Release Ctrl to reset contamination
        sm.Step(new CursorObservation(500, 700, 800, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        sm.Step(new CursorObservation(700, 700, 800, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);

        // 2. Summon cleanly, then press a foreign key (Ctrl+S) BEFORE any button/drag interaction -> collapses immediately!
        sm.Step(new CursorObservation(800, 900, 1340, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var expanded = sm.Step(new CursorObservation(950, 1280, 1410, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, expanded.State);

        var collapsedByCtrlS = sm.Step(new CursorObservation(1000, 1280, 1410, false, HotModifiers.Control, ForeignKeyDown: true),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, collapsedByCtrlS.State);
        Assert.False(collapsedByCtrlS.ShouldShowInputWindow);

        // 3. NotifyWheelCollapsed (Ctrl+Scroll) collapses MiniPlayerExpanded AND keeps current Ctrl hold contaminated!
        sm.Step(new CursorObservation(1200, 700, 800, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        sm.Step(new CursorObservation(1450, 700, 800, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        sm.Step(new CursorObservation(1500, 900, 1340, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var expandedBeforeWheel = sm.Step(new CursorObservation(1650, 1280, 1410, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, expandedBeforeWheel.State);

        sm.NotifyWheelCollapsed(1660, shouldEvadeIntoKeepOut: true);
        var nextTickStillScrolling = sm.Step(new CursorObservation(1900, 1280, 1410, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, nextTickStillScrolling.State);
        Assert.False(nextTickStillScrolling.ShouldShowInputWindow);

        // 4. Transient 150ms post-click dragLocked tail blocks summon temporarily WITHOUT permanently contaminating Ctrl!
        sm.Step(new CursorObservation(2000, 700, 800, MouseButtonDown: true, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        sm.Step(new CursorObservation(2020, 700, 800, MouseButtonDown: false, HotModifiers.None), // mouse-up at 2020 -> dragLocked until 2170
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);

        // Press Ctrl at 2060 (40ms after mouse-up, inside 150ms tail, mouse button NOT down): must NOT permanently contaminate!
        var duringTail = sm.Step(new CursorObservation(2060, 900, 1340, MouseButtonDown: false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, duringTail.State);

        // Once 150ms post-click tail & 120ms approach hold both elapse (at 2200), same Ctrl hold summons cleanly!
        var summonedAfterTail = sm.Step(new CursorObservation(2200, 1280, 1410, MouseButtonDown: false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, summonedAfterTail.State);
        Assert.True(summonedAfterTail.ShouldShowInputWindow);
    }

    [Fact]
    public void SuppressedFrames_NeverInflateSongWideWMax_DragLockBlocksSummon_And240HzQpcSubMsStepsSmoothly()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings();

        sm.NotifyTrackAndSongMaxWidth("track-a", candidateWidthPx: 260, maxAllowedWidthPx: 900);
        Assert.Equal(260, sm.SongWideMaxWidthPx);

        var fullCanvas = new RectPx(745, 1210, 1815, 1440);
        sm.Step(new CursorObservation(100.0, 400, 400, false, HotModifiers.None),
            Monitor, fullCanvas, fullCanvas, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: true, forceExpandedByScene: false);
        Assert.Equal(260, sm.SongWideMaxWidthPx);

        sm.NotifyTrackAndSongMaxWidth("track-a", candidateWidthPx: 480, maxAllowedWidthPx: 900);
        Assert.Equal(480, sm.SongWideMaxWidthPx);
        sm.NotifyTrackAndSongMaxWidth("track-a", candidateWidthPx: 220, maxAllowedWidthPx: 900, forceReset: true);
        Assert.Equal(220, sm.SongWideMaxWidthPx);

        sm.Step(new CursorObservation(200.0, 700, 1340, MouseButtonDown: true, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var withinDragTail = sm.Step(new CursorObservation(340.0, 1280, 1420, MouseButtonDown: false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, withinDragTail.State);

        var sm240 = new HoverEvadeStateMachine();
        sm240.Step(new CursorObservation(600.0, 700, 1418, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        sm240.Step(new CursorObservation(604.1667, 1280, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.EvadingOut, sm240.State);

        float prevY = sm240.EvaluateVisualSample(604.1667, VanishStyle.SlideIntoBezel, 40f, 1.25).TranslateYPx;
        for (int frame = 1; frame <= 6; frame++)
        {
            double t = 604.1667 + frame * (1000.0 / 240.0);
            float curY = sm240.EvaluateVisualSample(t, VanishStyle.SlideIntoBezel, 40f, 1.25).TranslateYPx;
            Assert.True(curY > prevY, $"Expected smooth 240Hz step at frame {frame}: prev={prevY}, cur={curY}");
            prevY = curY;
        }
    }

    [Fact]
    public void OpticalDissolve_PendingWiderLine_AndExponentialStrobeBackoff_WorkDeterministically()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings(HoverRestoreDelayMs: 160);

        var docked = sm.Step(new CursorObservation(0, 1480, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.OpticalDissolve, false, false);
        Assert.Equal(OverlayInteractionState.DockedActive, docked.State);

        var wideChorus = new RectPx(960, 1400, 1600, 1440);
        var evadeBeforeGrow = sm.Step(new CursorObservation(20, 1480, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.OpticalDissolve, false, false,
            pendingWiderPillScreenPx: wideChorus);
        Assert.Equal(OverlayInteractionState.EvadingOut, evadeBeforeGrow.State);

        var midDissolve = sm.EvaluateVisualSample(90, VanishStyle.OpticalDissolve, 40f, 1.25);
        Assert.Equal(0f, midDissolve.TranslateYPx, precision: 4);
        Assert.InRange(midDissolve.Scale, 0.982f, 1.0f);
        Assert.InRange(midDissolve.Opacity, 0.0f, 1.0f);

        int baseDwell = sm.ComputeEffectiveRestoreDelayMs(100, 160);
        Assert.Equal(160, baseDwell);

        for (int i = 0; i < 4; i++)
        {
            long baseT = 500 + i * 700;
            sm.Step(new CursorObservation(baseT, 300, 400, false, HotModifiers.None),
                Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.OpticalDissolve, true, false);
            sm.Step(new CursorObservation(baseT + 10, 300, 400, false, HotModifiers.None),
                Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.OpticalDissolve, false, false);
            sm.Step(new CursorObservation(baseT + 20, 1280, 1420, false, HotModifiers.None),
                Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.OpticalDissolve, false, false);
        }

        int backedOffDwell = sm.ComputeEffectiveRestoreDelayMs(3500, 160);
        Assert.InRange(backedOffDwell, 400, 2000);
    }

    [Fact]
    public void TopDock_SlidesUpwardNegativeYIntoTopBezel_AndPollsNearTopEdge()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings();
        var topPill = new RectPx(1150, 0, 1410, 52);
        var topExpanded = new RectPx(1100, 0, 1460, 96);

        var far = sm.Step(new CursorObservation(0, 1280, 900, false, HotModifiers.None),
            Monitor, topPill, topExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false, dockMode: IslandDockMode.Top);
        Assert.Equal(200, far.RecommendedPollIntervalMs);

        var near = sm.Step(new CursorObservation(20, 800, 120, false, HotModifiers.None),
            Monitor, topPill, topExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false, dockMode: IslandDockMode.Top);
        Assert.Equal(8, near.RecommendedPollIntervalMs);

        var evade = sm.Step(new CursorObservation(30, 1280, 24, false, HotModifiers.None),
            Monitor, topPill, topExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false, dockMode: IslandDockMode.Top);
        Assert.Equal(OverlayInteractionState.EvadingOut, evade.State);

        var midSample = sm.EvaluateVisualSample(100, VanishStyle.SlideIntoBezel, 52f, 1.25, IslandDockMode.Top);
        Assert.True(midSample.TranslateYPx < -10f, $"Expected negative upward retraction into top bezel, got {midSample.TranslateYPx}");
    }

    [Fact]
    public void FloatingMode_PassiveIsClickThrough_MidDragCtrlReleaseStaysAlive_AndPostDropGracePreventsVanish()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings(HoverRestoreDelayMs: 160);
        var floatingPill = new RectPx(60, 200, 280, 252);     // 220px wide near left edge
        var floatingExpanded = new RectPx(60, 200, 320, 296);

        sm.NotifyTrackAndSongMaxWidth("float-song", candidateWidthPx: 720, maxAllowedWidthPx: 900);

        // 1. Passive Floating mode: ALWAYS 0.0ms click-through (ShouldShowInputWindow == false)
        var idle = sm.Step(
            new CursorObservation(0, 1800, 900, false, HotModifiers.None),
            Monitor, floatingPill, floatingExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Left);
        Assert.Equal(OverlayInteractionState.DockedActive, idle.State);
        Assert.False(idle.ShouldShowInputWindow);
        Assert.Equal(200, idle.RecommendedPollIntervalMs);

        // 2. Passive hover without Ctrl -> OpticalDissolve vanish + rightward W_max KeepOut
        var evade = sm.Step(
            new CursorObservation(50, 150, 225, false, HotModifiers.None),
            Monitor, floatingPill, floatingExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: false, forceExpandedByScene: false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Left);
        Assert.Equal(OverlayInteractionState.EvadingOut, evade.State);
        Assert.False(evade.ShouldShowInputWindow);
        Assert.Equal(0f, sm.EvaluateVisualSample(110, VanishStyle.SlideIntoBezel, 52f, 1.25, IslandDockMode.Floating).TranslateYPx, precision: 4);

        // 3. Hold Ctrl stationary at (150, 225) for 200ms -> summons MiniPlayerExpanded!
        sm.Step(new CursorObservation(220, 150, 225, false, HotModifiers.Control),
            Monitor, floatingPill, floatingExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Left);
        var summoned = sm.Step(new CursorObservation(430, 150, 225, false, HotModifiers.Control),
            Monitor, floatingPill, floatingExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Left);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, summoned.State);
        Assert.True(summoned.ShouldShowInputWindow);

        // 4. Begin 240Hz drag (pointerCaptureActive = true) and release Ctrl mid-drag (even if cursor flicks ahead of pill!)
        var draggedPill = new RectPx(500, 400, 720, 452);
        var draggedExpanded = new RectPx(500, 400, 760, 496);
        var midDragCtrlReleased = sm.Step(
            new CursorObservation(500, 820, 520, MouseButtonDown: true, HotModifiers.None),
            Monitor, draggedPill, draggedExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Center, pointerCaptureActive: true);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, midDragCtrlReleased.State);
        Assert.True(midDragCtrlReleased.ShouldShowInputWindow);

        // 5. Mouse-up commits drag (NotifyDragCommitted):
        //    - While cursor stays inside expanded pill, header stays open
        //    - When cursor leaves expanded pill (even inside passive enterBox / keepOutBox), transitions to DockedActive
        //      (0.0ms click-through, NOT EvadingOut!) until cursor exits enterBox once!
        sm.NotifyDragCommitted(550);
        var stillInsideAfterDrop = sm.Step(
            new CursorObservation(560, 600, 480, MouseButtonDown: false, HotModifiers.None),
            Monitor, draggedPill, draggedExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Center, pointerCaptureActive: false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, stillInsideAfterDrop.State);

        // Cursor moves into passive enterBox outside expanded rect (or header collapses) -> DockedActive, zero vanish!
        var collapsedInEnter = sm.Step(
            new CursorObservation(600, 600, 392, MouseButtonDown: false, HotModifiers.None), // Inside enterBox [485..735, 387..465], outside draggedExpanded [400..496]
            Monitor, draggedPill, draggedExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Center, pointerCaptureActive: false);
        Assert.Equal(OverlayInteractionState.DockedActive, collapsedInEnter.State);
        Assert.False(collapsedInEnter.IsHoverHidden);
        Assert.False(collapsedInEnter.ShouldShowInputWindow);
        Assert.True(sm.IsPostDropNoEvadeActive);

        // Once cursor leaves enterBox cleanly -> postDropNoEvade clears, re-arming normal hover-evade for future approaches!
        var outsideEnter = sm.Step(
            new CursorObservation(650, 900, 700, MouseButtonDown: false, HotModifiers.None),
            Monitor, draggedPill, draggedExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Center, pointerCaptureActive: false);
        Assert.Equal(OverlayInteractionState.DockedActive, outsideEnter.State);
        Assert.False(sm.IsPostDropNoEvadeActive);

        var nextApproachEvades = sm.Step(
            new CursorObservation(700, 600, 425, MouseButtonDown: false, HotModifiers.None),
            Monitor, draggedPill, draggedExpanded, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false,
            dockMode: IslandDockMode.Floating, horizontalAnchor: HorizontalGrowthAnchor.Center, pointerCaptureActive: false);
        Assert.Equal(OverlayInteractionState.EvadingOut, nextApproachEvades.State);
    }
}
