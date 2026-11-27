#nullable enable
using Sill.Contracts;
using Sill.Overlay.Interaction;
using Xunit;

namespace Sill.Overlay.Tests;

public sealed class HoverEvadeStateMachineTests
{
    private static readonly RectPx Monitor = new(0, 0, 2560, 1440);
    private static readonly RectPx NarrowPill = new(1180, 1400, 1380, 1440);   // 200px wide
    private static readonly RectPx ExpandedBox = new(1080, 1360, 1480, 1440);  // 400x80 expanded

    [Fact]
    public void AdaptivePollingCadence_IsZeroSuppressed_200MsFar_And8MsInNearZone()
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
    }

    [Fact]
    public void AsymmetricSongWideWMaxKeepOut_AndDragLock_EliminateShortLineFlicker()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings(HoverRestoreDelayMs: 160);

        // Song has a wide chorus line of 760px (center 1280 -> [900..1660]), even though current verse pill is 200px [1180..1380]
        sm.NotifyTrackAndSongMaxWidth("song-1", candidateWidthPx: 760, maxAllowedWidthPx: 900);

        // Start docked in near-zone outside KeepOutBox [855..1705] (X = 700, Y = 1418)
        var initial = sm.Step(new CursorObservation(0, 700, 1418, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.DockedActive, initial.State);

        // Swept fast flick straight across NarrowPill between 8ms samples (700,1418 -> 1450,1425) triggers immediate evade!
        var evade = sm.Step(new CursorObservation(10, 1450, 1425, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.EvadingOut, evade.State);
        Assert.True(evade.IsHoverHidden);

        // Finish 160ms SlideIntoBezel -> GhostClickThrough; cursor sits at X = 1520 (outside 200px pill, INSIDE 760px song-wide KeepOut!)
        var ghost = sm.Step(new CursorObservation(200, 1520, 1425, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, ghost.State);

        // Nudge slightly at X = 1524 after 1000ms: MUST remain GhostClickThrough (no short-line strobe!)
        var stillGhost = sm.Step(new CursorObservation(1200, 1524, 1425, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, stillGhost.State);

        // Move completely outside KeepOut (X = 500, Y = 800) WHILE dragging LMB -> drag-lock keeps it hidden!
        var dragHeld = sm.Step(new CursorObservation(1500, 500, 800, MouseButtonDown: true, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, dragHeld.State);
        var dragStillHeld = sm.Step(new CursorObservation(1800, 500, 800, MouseButtonDown: true, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.GhostClickThrough, dragStillHeld.State);

        // Release LMB at t=1850, wait past 150ms drag lockout + 160ms restore dwell -> recovers smoothly!
        sm.Step(new CursorObservation(1850, 500, 800, MouseButtonDown: false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        sm.Step(new CursorObservation(2010, 500, 800, MouseButtonDown: false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var recovering = sm.Step(new CursorObservation(2200, 500, 800, MouseButtonDown: false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.RecoveringIn, recovering.State);

        // Verify zero-overshoot SlideIntoBezel sample during RecoveringIn (TranslateYPx >= 0 always)
        for (long t = 2200; t <= 2420; t += 15)
        {
            var sample = sm.EvaluateVisualSample(t, VanishStyle.SlideIntoBezel, 40f, 1.25);
            Assert.True(sample.TranslateYPx >= 0f);
            Assert.InRange(sample.Opacity, 0f, 1f);
        }
    }

    [Fact]
    public void CtrlHoverSummon_Requires120MsHoldAnd8PxMotion_LatchesOnCtrlRelease_AndCollapses90MsAfterExit()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings(
            MiniPlayerModifier: HotModifiers.Control,
            MiniPlayerHoldMs: 120,
            MiniPlayerMinMovePx: 8);

        // Docked initially in near-zone outside EnterBox
        sm.Step(new CursorObservation(0, 1050, 1340, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);

        // Press Ctrl at (1280, 1420) WITH ZERO MOTION (simulating Ctrl+S while parked) -> must NOT expand!
        var ctrlDownParked = sm.Step(new CursorObservation(100, 1280, 1420, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, ctrlDownParked.State);

        var ctrlHeldNoMove = sm.Step(new CursorObservation(260, 1282, 1420, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, ctrlHeldNoMove.State);
        Assert.False(ctrlHeldNoMove.ShouldShowInputWindow);

        // Now move >= 8px onto EnterBox while Ctrl has been held >= 120ms -> expands upward & shows HWND_Input!
        var expanded = sm.Step(new CursorObservation(280, 1295, 1415, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, expanded.State);
        Assert.True(expanded.IsMiniPlayerExpanded);
        Assert.True(expanded.ShouldShowInputWindow);

        // Release Ctrl while cursor stays inside ExpandedBox -> remains latched so user can click Prev/Play/Next!
        var latched = sm.Step(new CursorObservation(450, 1350, 1380, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, latched.State);
        Assert.True(latched.ShouldShowInputWindow);

        // Leaving ExpandedBox outside KeepOut immediately clears unlocked hover latch and hides HWND_Input!
        var exitedOutside = sm.Step(new CursorObservation(500, 800, 900, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.DockedActive, exitedOutside.State);
        Assert.False(exitedOutside.ShouldShowInputWindow);

        // Re-summon and exit ExpandedBox INTO KeepOutBox -> smoothly transitions via EvadingOut (never snaps instantly)
        sm.NotifyTrackAndSongMaxWidth("song-2", candidateWidthPx: 760, maxAllowedWidthPx: 900);
        sm.Step(new CursorObservation(600, 1280, 1415, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var reExpanded = sm.Step(new CursorObservation(740, 1300, 1405, false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.MiniPlayerExpanded, reExpanded.State);

        var exitedIntoKeepOut = sm.Step(new CursorObservation(780, 1550, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.Equal(OverlayInteractionState.EvadingOut, exitedIntoKeepOut.State);
        Assert.False(exitedIntoKeepOut.ShouldShowInputWindow);
    }

    [Fact]
    public void SuppressedFrames_NeverInflateSongWideWMax_DragLockBlocksSummon_And240HzQpcSubMsStepsSmoothly()
    {
        var sm = new HoverEvadeStateMachine();
        var behavior = new BehaviorSettings();

        sm.NotifyTrackAndSongMaxWidth("track-a", candidateWidthPx: 260, maxAllowedWidthPx: 900);
        Assert.Equal(260, sm.SongWideMaxWidthPx);

        // Suppressed frame passing full 1070px canvas bounds MUST NOT blow up SongWideMaxWidthPx!
        var fullCanvas = new RectPx(745, 1210, 1815, 1440);
        sm.Step(new CursorObservation(100.0, 400, 400, false, HotModifiers.None),
            Monitor, fullCanvas, fullCanvas, 1.25, behavior, VanishStyle.SlideIntoBezel,
            sceneSuppressed: true, forceExpandedByScene: false);
        Assert.Equal(260, sm.SongWideMaxWidthPx);

        // ForceReset resets W_max even on same track key (e.g. DPI change)
        sm.NotifyTrackAndSongMaxWidth("track-a", candidateWidthPx: 480, maxAllowedWidthPx: 900);
        Assert.Equal(480, sm.SongWideMaxWidthPx);
        sm.NotifyTrackAndSongMaxWidth("track-a", candidateWidthPx: 220, maxAllowedWidthPx: 900, forceReset: true);
        Assert.Equal(220, sm.SongWideMaxWidthPx);

        // Drag-lock blocks Ctrl+Hover summon within 150ms of mouse button release
        sm.Step(new CursorObservation(200.0, 700, 1340, MouseButtonDown: true, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        var withinDragTail = sm.Step(new CursorObservation(340.0, 1280, 1420, MouseButtonDown: false, HotModifiers.Control),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.SlideIntoBezel, false, false);
        Assert.NotEqual(OverlayInteractionState.MiniPlayerExpanded, withinDragTail.State);

        // Sub-millisecond 240Hz (4.1667ms) QPC steps produce strictly distinct vanish samples without 15.6ms quantization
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

        // Docked at X = 1480 (outside NarrowPill [1180..1380], inside upcoming WideChorus [960..1600])
        var docked = sm.Step(new CursorObservation(0, 1480, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.OpticalDissolve, false, false);
        Assert.Equal(OverlayInteractionState.DockedActive, docked.State);

        // Next line is wider and would cover (1480, 1420): evades BEFORE growing over cursor!
        var wideChorus = new RectPx(960, 1400, 1600, 1440);
        var evadeBeforeGrow = sm.Step(new CursorObservation(20, 1480, 1420, false, HotModifiers.None),
            Monitor, NarrowPill, ExpandedBox, 1.25, behavior, VanishStyle.OpticalDissolve, false, false,
            pendingWiderPillScreenPx: wideChorus);
        Assert.Equal(OverlayInteractionState.EvadingOut, evadeBeforeGrow.State);

        // OpticalDissolve scales toward 0.982 with zero Y translation
        var midDissolve = sm.EvaluateVisualSample(90, VanishStyle.OpticalDissolve, 40f, 1.25);
        Assert.Equal(0f, midDissolve.TranslateYPx, precision: 4);
        Assert.InRange(midDissolve.Scale, 0.982f, 1.0f);
        Assert.InRange(midDissolve.Opacity, 0.0f, 1.0f);

        // Trigger repeated evades within 6s and verify exponential backoff caps at 2000ms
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
}
