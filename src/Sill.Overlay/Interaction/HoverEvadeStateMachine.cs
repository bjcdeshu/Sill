#nullable enable
using System;
using System.Collections.Generic;
using Sill.Contracts;
using Sill.Overlay.Geometry;

namespace Sill.Overlay.Interaction;

public enum OverlayInteractionState
{
    PausedDormant = 0,
    DockedActive = 1,
    SummonArmed = 2,
    EvadingOut = 3,
    GhostClickThrough = 4,
    RecoveringIn = 5,
    MiniPlayerExpanded = 6
}

public readonly record struct CursorObservation(
    double NowMs,
    int ScreenX,
    int ScreenY,
    bool MouseButtonDown,
    HotModifiers HeldModifiers,
    bool ForeignKeyDown = false);

public readonly record struct HoverVanishVisualSample(
    float TranslateYPx,
    float Opacity,
    float Scale,
    float RimBoostMultiplier);

public readonly record struct HoverMachineDecision(
    OverlayInteractionState State,
    bool IsHoverHidden,
    bool IsMiniPlayerExpanded,
    bool ShouldShowInputWindow,
    int RecommendedPollIntervalMs,
    RectPx EnterBoxScreenPx,
    RectPx KeepOutBoxScreenPx);

/// <summary>
/// Tri-mode anti-flicker adaptive hover-evade &amp; chord-safe zero-motion Ctrl Skip+Drag state machine:
/// - High-resolution QPC millisecond clock (zero 15.6ms TickCount64 quantization at 240Hz).
/// - Passive Floating mode is 100% 0.0ms click-through + OpticalDissolve hover-evade (identical to docked modes).
/// - Chord-safe zero-motion Ctrl summon across all 3 dock modes: 200ms stationary hold inside keepOutBox/enterBox
///   (even after vanishing into GhostClickThrough!), 120ms approach hold, instant contamination abort/collapse on
///   foreign keys (Ctrl+C/Ctrl+S), extra modifiers, mouse buttons, or WM_MOUSEWHEEL forwarding.
/// - Unified 240Hz floating drag: pointerCaptureActive keeps MiniPlayerExpanded alive on mid-drag Ctrl release,
///   and NotifyDragCommitted latches postDropNoEvade until cursor exits enterBox once.
/// </summary>
public sealed class HoverEvadeStateMachine
{
    public const int NearZoneHeightPx = 240;
    public const int FarPollIntervalMs = 200;
    public const int NearPollIntervalMs = 8;
    public const int GhostInKeepOutPollIntervalMs = 33;
    public const int RestingGhostPollIntervalMs = 100;
    public const int StationarySummonMinHoldMs = 200;

    public const int SlideOutDurationMs = 160;
    public const int SlideInDurationMs = 210;
    public const int DissolveOutDurationMs = 140;
    public const int DissolveInDurationMs = 180;
    public const int DragReleaseLockoutMs = 150;
    public const int InputCollapseDelayMs = 90;
    public const double CursorIdleThresholdMs = 5000.0;
    public const int CursorMoveNoisePx = 3;

    private readonly Queue<double> _recentEvadeTimestampsMs = new();

    private OverlayInteractionState _state = OverlayInteractionState.PausedDormant;
    private double _stateEnteredMs;
    private float _transitionStartProgress; // 0 = fully visible, 1 = fully vanished

    private bool _hasPrevCursor;
    private int _prevX;
    private int _prevY;
    private int _anchorMoveX;
    private int _anchorMoveY;
    private double _lastActiveMotionMs = -100_000.0;

    private bool _prevMouseButtonDown;
    private double _lastMouseButtonUpMs = -100_000.0;

    private bool _modifierWasHeld;
    private double _modifierDownMs;
    private bool _modifierInsideAtDown;
    private bool _modifierContaminated;
    private bool _summonedThisModifierHold;
    private bool _interactedDuringExpanded;
    private bool _postDropNoEvade;

    private double? _enterHoverSinceMs;
    private double? _outsideKeepOutSinceMs;
    private bool _hasEnteredExpandedIsland;

    private string? _currentTrackKey;
    private int _songWideMaxWidthPx = 240;
    private int _maxAllowedWidthPx = 900;

    public OverlayInteractionState State => _state;
    public int SongWideMaxWidthPx => _songWideMaxWidthPx;
    public bool IsPostDropNoEvadeActive => _postDropNoEvade;

    public void NotifyTrackAndSongMaxWidth(
        string? trackKey,
        int candidateWidthPx,
        int maxAllowedWidthPx,
        bool forceReset = false)
    {
        _maxAllowedWidthPx = Math.Max(180, maxAllowedWidthPx);
        int clampedCandidate = Math.Clamp(candidateWidthPx, 160, _maxAllowedWidthPx);

        if (forceReset || !string.Equals(_currentTrackKey, trackKey, StringComparison.Ordinal))
        {
            _currentTrackKey = trackKey;
            _songWideMaxWidthPx = clampedCandidate;
        }
        else if (clampedCandidate > _songWideMaxWidthPx)
        {
            _songWideMaxWidthPx = clampedCandidate;
        }
        else if (_songWideMaxWidthPx > _maxAllowedWidthPx)
        {
            _songWideMaxWidthPx = _maxAllowedWidthPx;
        }
    }

    public void NotifyExpandedInteraction()
    {
        _interactedDuringExpanded = true;
    }

    public void NotifyDragCommitted(double nowMs)
    {
        _interactedDuringExpanded = true;
        _postDropNoEvade = true;
        _lastMouseButtonUpMs = nowMs;
    }

    public void NotifyWheelCollapsed(double nowMs, bool shouldEvadeIntoKeepOut)
    {
        _modifierContaminated = true;
        _summonedThisModifierHold = true;
        if (_state == OverlayInteractionState.MiniPlayerExpanded || _state == OverlayInteractionState.SummonArmed)
        {
            ExitExpanded(nowMs, shouldEvadeIntoKeepOut);
        }
    }

    public void NotifyPointerLeftInputWindow(double nowMs, bool shouldEvadeIntoKeepOut)
    {
        if (_state == OverlayInteractionState.MiniPlayerExpanded)
        {
            ExitExpanded(nowMs, shouldEvadeIntoKeepOut);
        }
    }

    public HoverMachineDecision Step(
        in CursorObservation obs,
        RectPx monitorBoundsPx,
        RectPx livePillScreenPx,
        RectPx expandedIslandScreenPx,
        double dpiScale,
        BehaviorSettings behavior,
        VanishStyle vanishStyle,
        bool sceneSuppressed,
        bool forceExpandedByScene,
        RectPx? pendingWiderPillScreenPx = null,
        IslandDockMode dockMode = IslandDockMode.Bottom,
        HorizontalGrowthAnchor horizontalAnchor = HorizontalGrowthAnchor.Center,
        bool pointerCaptureActive = false)
    {
        double s = dpiScale > 0.25 ? dpiScale : 1.0;

        // Floating mode always dissolves in place (no physical bezel to slide into)
        VanishStyle effectiveVanish = dockMode == IslandDockMode.Floating
            ? VanishStyle.OpticalDissolve
            : vanishStyle;

        // Track song-wide W_max monotonically ONLY when unsuppressed
        if (!sceneSuppressed && livePillScreenPx.Width > _songWideMaxWidthPx)
        {
            _songWideMaxWidthPx = Math.Min(livePillScreenPx.Width, _maxAllowedWidthPx);
        }

        // 1. Update cursor motion & active state
        if (!_hasPrevCursor)
        {
            _hasPrevCursor = true;
            _prevX = obs.ScreenX;
            _prevY = obs.ScreenY;
            _anchorMoveX = obs.ScreenX;
            _anchorMoveY = obs.ScreenY;
            _lastActiveMotionMs = obs.NowMs;
        }
        else
        {
            int dxAnchor = obs.ScreenX - _anchorMoveX;
            int dyAnchor = obs.ScreenY - _anchorMoveY;
            if (dxAnchor * dxAnchor + dyAnchor * dyAnchor >= CursorMoveNoisePx * CursorMoveNoisePx)
            {
                _anchorMoveX = obs.ScreenX;
                _anchorMoveY = obs.ScreenY;
                _lastActiveMotionMs = obs.NowMs;
            }
        }

        bool cursorActive = (obs.NowMs - _lastActiveMotionMs) <= CursorIdleThresholdMs;

        // 2. Track mouse button drag-lock
        if (_prevMouseButtonDown && !obs.MouseButtonDown)
        {
            _lastMouseButtonUpMs = obs.NowMs;
        }
        _prevMouseButtonDown = obs.MouseButtonDown;
        bool dragLocked = !pointerCaptureActive && (obs.MouseButtonDown || (obs.NowMs - _lastMouseButtonUpMs) < DragReleaseLockoutMs);

        // 3. Construct tri-mode EnterBox E(t) and edge-aware song-wide KeepOutBox K
        RectPx enterBox = BuildEnterBox(livePillScreenPx, monitorBoundsPx, dockMode, s);
        RectPx keepOutBox = BuildKeepOutBox(livePillScreenPx, monitorBoundsPx, dockMode, horizontalAnchor, s);
        RectPx summonHitBox = (_state is OverlayInteractionState.EvadingOut or OverlayInteractionState.GhostClickThrough)
            ? keepOutBox
            : enterBox;

        bool cursorInsideExpandedIsland = expandedIslandScreenPx.Contains(obs.ScreenX, obs.ScreenY);
        bool inNearZone = IsPointInNearZone(obs.ScreenX, obs.ScreenY, monitorBoundsPx, expandedIslandScreenPx, dockMode);

        // 4. Scene suppression immediately enters PausedDormant with 0 wakeups
        if (sceneSuppressed)
        {
            _state = OverlayInteractionState.PausedDormant;
            _transitionStartProgress = 1.0f;
            _enterHoverSinceMs = null;
            _outsideKeepOutSinceMs = null;
            _hasEnteredExpandedIsland = false;
            _interactedDuringExpanded = false;
            _postDropNoEvade = false;
            _modifierWasHeld = false;
            _modifierContaminated = false;
            _summonedThisModifierHold = false;
            _prevX = obs.ScreenX;
            _prevY = obs.ScreenY;
            return new HoverMachineDecision(
                State: _state,
                IsHoverHidden: false,
                IsMiniPlayerExpanded: false,
                ShouldShowInputWindow: false,
                RecommendedPollIntervalMs: 0,
                EnterBoxScreenPx: enterBox,
                KeepOutBoxScreenPx: keepOutBox);
        }

        // 5. Track chord-safe zero-motion summon modifier state
        bool summonConfigured = behavior.MiniPlayerModifier != HotModifiers.None;
        bool modifierHeld = summonConfigured && (obs.HeldModifiers & behavior.MiniPlayerModifier) == behavior.MiniPlayerModifier;
        if (modifierHeld)
        {
            if (!_modifierWasHeld)
            {
                _modifierWasHeld = true;
                _modifierDownMs = obs.NowMs;
                _modifierInsideAtDown = summonHitBox.Contains(obs.ScreenX, obs.ScreenY);
                _modifierContaminated = obs.ForeignKeyDown
                    || obs.HeldModifiers != behavior.MiniPlayerModifier
                    || (_state != OverlayInteractionState.MiniPlayerExpanded && (obs.MouseButtonDown || dragLocked));
                _summonedThisModifierHold = false;
            }
            else
            {
                if (_state == OverlayInteractionState.MiniPlayerExpanded)
                {
                    if (pointerCaptureActive || (cursorInsideExpandedIsland && obs.MouseButtonDown))
                    {
                        _interactedDuringExpanded = true;
                    }

                    if (!_interactedDuringExpanded && !pointerCaptureActive &&
                        (obs.ForeignKeyDown || obs.HeldModifiers != behavior.MiniPlayerModifier))
                    {
                        _modifierContaminated = true;
                    }
                }
                else
                {
                    _modifierContaminated |= obs.ForeignKeyDown
                        || obs.MouseButtonDown
                        || obs.HeldModifiers != behavior.MiniPlayerModifier;
                }

                if (!summonHitBox.Contains(obs.ScreenX, obs.ScreenY))
                {
                    _summonedThisModifierHold = false;
                }
            }
        }
        else
        {
            _modifierWasHeld = false;
            _modifierInsideAtDown = false;
            _modifierContaminated = false;
            _summonedThisModifierHold = false;
        }

        // External hotkey / interactive lock forces MiniPlayerExpanded
        if (forceExpandedByScene)
        {
            if (_state != OverlayInteractionState.MiniPlayerExpanded)
            {
                _state = OverlayInteractionState.MiniPlayerExpanded;
                _stateEnteredMs = obs.NowMs;
                _transitionStartProgress = 0.0f;
                _hasEnteredExpandedIsland = cursorInsideExpandedIsland;
                _interactedDuringExpanded = false;
            }
            _prevX = obs.ScreenX;
            _prevY = obs.ScreenY;
            return BuildDecision(
                obs, behavior, enterBox, keepOutBox, cursorActive, inNearZone,
                forceExpandedByScene: true, cursorInsideExpandedIsland, pointerCaptureActive,
                cleanModifierHeld: modifierHeld && !_modifierContaminated);
        }

        // Evaluate point & swept-segment hits
        bool pointInEnter = enterBox.Contains(obs.ScreenX, obs.ScreenY);
        bool sweptHitEnter = !enterBox.Contains(_prevX, _prevY)
            && SegmentIntersectsRect(_prevX, _prevY, obs.ScreenX, obs.ScreenY, enterBox);
        bool pendingWidthHitsActiveCursor = cursorActive
            && pendingWiderPillScreenPx is { } widerPill
            && BuildEnterBox(widerPill, monitorBoundsPx, dockMode, s).Contains(obs.ScreenX, obs.ScreenY);

        int requiredHoldMs = _modifierInsideAtDown
            ? Math.Max(behavior.MiniPlayerHoldMs, StationarySummonMinHoldMs)
            : Math.Max(0, behavior.MiniPlayerHoldMs);

        bool cleanModifierHeld = modifierHeld && !_modifierContaminated;
        bool summonReady = cleanModifierHeld
            && !_summonedThisModifierHold
            && !dragLocked
            && (summonHitBox.Contains(obs.ScreenX, obs.ScreenY) || sweptHitEnter)
            && (obs.NowMs - _modifierDownMs) >= requiredHoldMs;

        bool effectiveHoverHide = behavior.HoverHide;

        int evadeOutMs = effectiveVanish == VanishStyle.OpticalDissolve ? DissolveOutDurationMs : SlideOutDurationMs;
        int recoverInMs = effectiveVanish == VanishStyle.OpticalDissolve ? DissolveInDurationMs : SlideInDurationMs;

        // Wake from PausedDormant
        if (_state == OverlayInteractionState.PausedDormant)
        {
            if (effectiveHoverHide && cursorActive && !cleanModifierHeld && keepOutBox.Contains(obs.ScreenX, obs.ScreenY))
            {
                _state = OverlayInteractionState.GhostClickThrough;
                _transitionStartProgress = 1.0f;
                _stateEnteredMs = obs.NowMs;
            }
            else
            {
                _state = OverlayInteractionState.DockedActive;
                _transitionStartProgress = 0.0f;
                _stateEnteredMs = obs.NowMs;
            }
        }

        switch (_state)
        {
            case OverlayInteractionState.DockedActive:
            {
                if (_postDropNoEvade && !pointInEnter && !sweptHitEnter)
                {
                    _postDropNoEvade = false;
                }

                if (summonReady)
                {
                    EnterExpanded(obs.NowMs, cursorInsideExpandedIsland);
                    break;
                }

                // Suppress starting EvadingOut while clean summon modifier is held!
                if (cleanModifierHeld && !dragLocked && inNearZone)
                {
                    _state = OverlayInteractionState.SummonArmed;
                    _stateEnteredMs = obs.NowMs;
                    _enterHoverSinceMs = null;
                    break;
                }

                if (!_postDropNoEvade
                    && !cleanModifierHeld
                    && effectiveHoverHide
                    && cursorActive
                    && (pointInEnter || sweptHitEnter || pendingWidthHitsActiveCursor))
                {
                    if (behavior.HoverEnterDelayMs <= 0)
                    {
                        StartEvadeOut(obs.NowMs, currentVanishProgress: 0.0f);
                    }
                    else
                    {
                        _enterHoverSinceMs ??= obs.NowMs;
                        if ((obs.NowMs - _enterHoverSinceMs.Value) >= behavior.HoverEnterDelayMs)
                        {
                            StartEvadeOut(obs.NowMs, currentVanishProgress: 0.0f);
                        }
                    }
                }
                else
                {
                    _enterHoverSinceMs = null;
                }
                break;
            }

            case OverlayInteractionState.SummonArmed:
            {
                if (summonReady)
                {
                    EnterExpanded(obs.NowMs, cursorInsideExpandedIsland);
                    break;
                }

                if (dragLocked || !cleanModifierHeld || !inNearZone)
                {
                    if (!_postDropNoEvade && effectiveHoverHide && cursorActive && pointInEnter && !cleanModifierHeld)
                    {
                        StartEvadeOut(obs.NowMs, currentVanishProgress: 0.0f);
                    }
                    else
                    {
                        _state = OverlayInteractionState.DockedActive;
                        _stateEnteredMs = obs.NowMs;
                    }
                }
                break;
            }

            case OverlayInteractionState.EvadingOut:
            {
                if (summonReady)
                {
                    EnterExpanded(obs.NowMs, cursorInsideExpandedIsland);
                    break;
                }

                float curProgress = EvaluateVanishProgress(obs.NowMs, evadeOutMs, recoverInMs);
                if ((obs.NowMs - _stateEnteredMs) >= evadeOutMs || curProgress >= 0.999f)
                {
                    _state = OverlayInteractionState.GhostClickThrough;
                    _stateEnteredMs = obs.NowMs;
                    _transitionStartProgress = 1.0f;
                    _outsideKeepOutSinceMs = null;
                }
                break;
            }

            case OverlayInteractionState.GhostClickThrough:
            {
                if (!effectiveHoverHide)
                {
                    StartRecoverIn(obs.NowMs, currentVanishProgress: 1.0f);
                    break;
                }

                if (summonReady)
                {
                    EnterExpanded(obs.NowMs, cursorInsideExpandedIsland);
                    break;
                }

                bool insideKeepOut = cursorActive && keepOutBox.Contains(obs.ScreenX, obs.ScreenY);
                if (insideKeepOut || dragLocked)
                {
                    _outsideKeepOutSinceMs = null;
                }
                else
                {
                    _outsideKeepOutSinceMs ??= obs.NowMs;
                    int requiredDwellMs = ComputeEffectiveRestoreDelayMs(obs.NowMs, behavior.HoverRestoreDelayMs);
                    if ((obs.NowMs - _outsideKeepOutSinceMs.Value) >= requiredDwellMs)
                    {
                        StartRecoverIn(obs.NowMs, currentVanishProgress: 1.0f);
                    }
                }
                break;
            }

            case OverlayInteractionState.RecoveringIn:
            {
                if (summonReady)
                {
                    EnterExpanded(obs.NowMs, cursorInsideExpandedIsland);
                    break;
                }

                float curProgress = EvaluateVanishProgress(obs.NowMs, evadeOutMs, recoverInMs);
                if (!cleanModifierHeld && effectiveHoverHide && cursorActive && (pointInEnter || sweptHitEnter))
                {
                    StartEvadeOut(obs.NowMs, currentVanishProgress: curProgress);
                    break;
                }

                if ((obs.NowMs - _stateEnteredMs) >= recoverInMs || curProgress <= 0.001f)
                {
                    _state = OverlayInteractionState.DockedActive;
                    _stateEnteredMs = obs.NowMs;
                    _transitionStartProgress = 0.0f;
                }
                break;
            }

            case OverlayInteractionState.MiniPlayerExpanded:
            {
                // Keep MiniPlayerExpanded locked alive during active button press or 240Hz floating drag even if Ctrl is released!
                if (pointerCaptureActive)
                {
                    _interactedDuringExpanded = true;
                    break;
                }

                // Instant collapse if contaminated (e.g., Ctrl+C / Ctrl+S) before any button/drag interaction!
                if (_modifierContaminated && !_interactedDuringExpanded)
                {
                    ExitExpanded(obs.NowMs, effectiveHoverHide && cursorActive && keepOutBox.Contains(obs.ScreenX, obs.ScreenY));
                    break;
                }

                if (cursorInsideExpandedIsland)
                {
                    _hasEnteredExpandedIsland = true;
                }
                else
                {
                    bool holdingInKeepOutBeforeEntry = !_hasEnteredExpandedIsland
                        && cleanModifierHeld
                        && !obs.MouseButtonDown
                        && (keepOutBox.Contains(obs.ScreenX, obs.ScreenY) || pointInEnter);

                    bool stillApproachingFromRim = !_hasEnteredExpandedIsland
                        && cleanModifierHeld
                        && !obs.MouseButtonDown
                        && pointInEnter
                        && (obs.NowMs - _stateEnteredMs) < InputCollapseDelayMs;

                    if (!holdingInKeepOutBeforeEntry && !stillApproachingFromRim)
                    {
                        ExitExpanded(obs.NowMs, effectiveHoverHide && cursorActive && keepOutBox.Contains(obs.ScreenX, obs.ScreenY));
                    }
                }
                break;
            }
        }

        _prevX = obs.ScreenX;
        _prevY = obs.ScreenY;
        return BuildDecision(
            obs, behavior, enterBox, keepOutBox, cursorActive, inNearZone,
            forceExpandedByScene: false, cursorInsideExpandedIsland, pointerCaptureActive, cleanModifierHeld);
    }

    public HoverVanishVisualSample EvaluateVisualSample(
        double nowMs,
        VanishStyle style,
        float islandHeightPx,
        double dpiScale,
        IslandDockMode dockMode = IslandDockMode.Bottom)
    {
        VanishStyle effectiveStyle = dockMode == IslandDockMode.Floating
            ? VanishStyle.OpticalDissolve
            : style;

        int evadeOutMs = effectiveStyle == VanishStyle.OpticalDissolve ? DissolveOutDurationMs : SlideOutDurationMs;
        int recoverInMs = effectiveStyle == VanishStyle.OpticalDissolve ? DissolveInDurationMs : SlideInDurationMs;

        float p = EvaluateVanishProgress(nowMs, evadeOutMs, recoverInMs);
        float rimBoost = _state == OverlayInteractionState.SummonArmed ? 1.35f : 1.0f;

        if (effectiveStyle == VanishStyle.OpticalDissolve)
        {
            float opacity = Math.Clamp(1.0f - p, 0.0f, 1.0f);
            float scale = 1.0f - 0.018f * p; // 1.0 -> 0.982 about dock/floating anchor pivot
            return new HoverVanishVisualSample(0.0f, opacity, scale, rimBoost);
        }
        else
        {
            // SlideIntoBezel: downward (+Y) into bottom bezel on Bottom dock; upward (-Y) into top bezel on Top dock!
            float fullSlidePx = islandHeightPx + (float)(5.0 * Math.Max(1.0, dpiScale));
            float direction = dockMode == IslandDockMode.Top ? -1.0f : 1.0f;
            float translateY = direction * fullSlidePx * p;
            float opacity = _state == OverlayInteractionState.GhostClickThrough || p >= 0.995f
                ? 0.0f
                : Math.Clamp(1.0f - 0.88f * p, 0.0f, 1.0f);
            return new HoverVanishVisualSample(translateY, opacity, 1.0f, rimBoost);
        }
    }

    public int ComputeEffectiveRestoreDelayMs(double nowMs, int configuredRestoreDelayMs)
    {
        PruneOldEvades(nowMs);
        int n = _recentEvadeTimestampsMs.Count;
        int baseDelay = Math.Clamp(configuredRestoreDelayMs, 0, 1000);
        if (n <= 2)
        {
            return baseDelay;
        }

        int baseForBackoff = Math.Max(baseDelay, 200);
        int shift = Math.Min(n - 2, 4);
        return Math.Min(baseForBackoff * (1 << shift), 2000);
    }

    private static RectPx BuildEnterBox(RectPx pillScreenPx, RectPx monitorBoundsPx, IslandDockMode dockMode, double dpiScale)
    {
        int enterPadX = Math.Max(10, (int)Math.Round(12.0 * dpiScale));
        int enterPadY = Math.Max(8, (int)Math.Round(10.0 * dpiScale));

        return dockMode switch
        {
            IslandDockMode.Top => new RectPx(
                pillScreenPx.Left - enterPadX,
                monitorBoundsPx.Top,
                pillScreenPx.Right + enterPadX,
                pillScreenPx.Bottom + enterPadY),
            IslandDockMode.Floating => new RectPx(
                pillScreenPx.Left - enterPadX,
                pillScreenPx.Top - enterPadY,
                pillScreenPx.Right + enterPadX,
                pillScreenPx.Bottom + enterPadY),
            _ => new RectPx(
                pillScreenPx.Left - enterPadX,
                pillScreenPx.Top - enterPadY,
                pillScreenPx.Right + enterPadX,
                monitorBoundsPx.Bottom)
        };
    }

    private RectPx BuildKeepOutBox(
        RectPx livePillScreenPx,
        RectPx monitorBoundsPx,
        IslandDockMode dockMode,
        HorizontalGrowthAnchor horizontalAnchor,
        double dpiScale)
    {
        int padX = Math.Max(28, (int)Math.Round(36.0 * dpiScale));
        int padY = Math.Max(20, (int)Math.Round(24.0 * dpiScale));
        int keepOutHeight = Math.Max(livePillScreenPx.Height, (int)Math.Round(56.0 * dpiScale)) + padY;

        if (dockMode == IslandDockMode.Floating)
        {
            int left;
            int right;
            switch (horizontalAnchor)
            {
                case HorizontalGrowthAnchor.Left:
                    left = livePillScreenPx.Left - padX;
                    right = livePillScreenPx.Left + _songWideMaxWidthPx + padX;
                    break;
                case HorizontalGrowthAnchor.Right:
                    left = livePillScreenPx.Right - _songWideMaxWidthPx - padX;
                    right = livePillScreenPx.Right + padX;
                    break;
                default:
                {
                    int cx = (livePillScreenPx.Left + livePillScreenPx.Right) / 2;
                    int halfW = _songWideMaxWidthPx / 2 + padX;
                    left = cx - halfW;
                    right = cx + halfW;
                    break;
                }
            }

            return new RectPx(
                Math.Max(monitorBoundsPx.Left - 8, left),
                Math.Max(monitorBoundsPx.Top - 8, livePillScreenPx.Top - padY),
                Math.Min(monitorBoundsPx.Right + 8, right),
                Math.Min(monitorBoundsPx.Bottom + 8, livePillScreenPx.Bottom + padY));
        }

        int centerX = monitorBoundsPx.Left + monitorBoundsPx.Width / 2;
        int keepOutHalfW = _songWideMaxWidthPx / 2 + padX;

        if (dockMode == IslandDockMode.Top)
        {
            return new RectPx(
                centerX - keepOutHalfW,
                monitorBoundsPx.Top,
                centerX + keepOutHalfW,
                monitorBoundsPx.Top + keepOutHeight);
        }

        return new RectPx(
            centerX - keepOutHalfW,
            monitorBoundsPx.Bottom - keepOutHeight,
            centerX + keepOutHalfW,
            monitorBoundsPx.Bottom);
    }

    private static bool IsPointInNearZone(
        int screenX,
        int screenY,
        RectPx monitorBoundsPx,
        RectPx expandedIslandScreenPx,
        IslandDockMode dockMode)
    {
        switch (dockMode)
        {
            case IslandDockMode.Top:
                return screenY >= monitorBoundsPx.Top - 8
                    && screenY <= monitorBoundsPx.Top + NearZoneHeightPx
                    && screenX >= monitorBoundsPx.Left
                    && screenX < monitorBoundsPx.Right;

            case IslandDockMode.Floating:
                return expandedIslandScreenPx
                    .Inflate(NearZoneHeightPx, NearZoneHeightPx)
                    .Contains(screenX, screenY);

            default:
                return screenY >= (monitorBoundsPx.Bottom - NearZoneHeightPx)
                    && screenY <= monitorBoundsPx.Bottom + 8
                    && screenX >= monitorBoundsPx.Left
                    && screenX < monitorBoundsPx.Right;
        }
    }

    private float EvaluateVanishProgress(double nowMs, int evadeOutMs, int recoverInMs)
    {
        switch (_state)
        {
            case OverlayInteractionState.DockedActive:
            case OverlayInteractionState.SummonArmed:
            case OverlayInteractionState.MiniPlayerExpanded:
                return 0.0f;

            case OverlayInteractionState.PausedDormant:
            case OverlayInteractionState.GhostClickThrough:
                return 1.0f;

            case OverlayInteractionState.EvadingOut:
            {
                float t = evadeOutMs <= 0 ? 1.0f : (float)Math.Clamp((nowMs - _stateEnteredMs) / evadeOutMs, 0.0, 1.0);
                float eased = EvaluateCubicBezierY(t, 0.32f, 0.0f, 0.24f, 1.0f);
                return _transitionStartProgress + (1.0f - _transitionStartProgress) * eased;
            }

            case OverlayInteractionState.RecoveringIn:
            {
                float t = recoverInMs <= 0 ? 1.0f : (float)Math.Clamp((nowMs - _stateEnteredMs) / recoverInMs, 0.0, 1.0);
                float eased = EvaluateCubicBezierY(t, 0.22f, 1.0f, 0.36f, 1.0f);
                return _transitionStartProgress * (1.0f - eased);
            }

            default:
                return 0.0f;
        }
    }

    private void StartEvadeOut(double nowMs, float currentVanishProgress)
    {
        PruneOldEvades(nowMs);
        _recentEvadeTimestampsMs.Enqueue(nowMs);
        _state = OverlayInteractionState.EvadingOut;
        _stateEnteredMs = nowMs;
        _transitionStartProgress = Math.Clamp(currentVanishProgress, 0.0f, 1.0f);
        _enterHoverSinceMs = null;
        _outsideKeepOutSinceMs = null;
        _hasEnteredExpandedIsland = false;
        _interactedDuringExpanded = false;
    }

    private void StartRecoverIn(double nowMs, float currentVanishProgress)
    {
        _state = OverlayInteractionState.RecoveringIn;
        _stateEnteredMs = nowMs;
        _transitionStartProgress = Math.Clamp(currentVanishProgress, 0.0f, 1.0f);
        _outsideKeepOutSinceMs = null;
    }

    private void EnterExpanded(double nowMs, bool cursorInsideExpandedIsland)
    {
        _state = OverlayInteractionState.MiniPlayerExpanded;
        _stateEnteredMs = nowMs;
        _transitionStartProgress = 0.0f;
        _enterHoverSinceMs = null;
        _outsideKeepOutSinceMs = null;
        _hasEnteredExpandedIsland = cursorInsideExpandedIsland;
        _interactedDuringExpanded = false;
        _summonedThisModifierHold = true;
    }

    private void ExitExpanded(double nowMs, bool cursorInsideKeepOut)
    {
        _hasEnteredExpandedIsland = false;
        _interactedDuringExpanded = false;
        if (_postDropNoEvade)
        {
            _state = OverlayInteractionState.DockedActive;
            _stateEnteredMs = nowMs;
            _transitionStartProgress = 0.0f;
        }
        else if (cursorInsideKeepOut)
        {
            StartEvadeOut(nowMs, currentVanishProgress: 0.0f);
        }
        else
        {
            _state = OverlayInteractionState.DockedActive;
            _stateEnteredMs = nowMs;
            _transitionStartProgress = 0.0f;
        }
    }

    private void PruneOldEvades(double nowMs)
    {
        while (_recentEvadeTimestampsMs.Count > 0 && (nowMs - _recentEvadeTimestampsMs.Peek()) > 6000.0)
        {
            _recentEvadeTimestampsMs.Dequeue();
        }
    }

    private HoverMachineDecision BuildDecision(
        in CursorObservation obs,
        BehaviorSettings behavior,
        RectPx enterBox,
        RectPx keepOutBox,
        bool cursorActive,
        bool inNearZone,
        bool forceExpandedByScene,
        bool cursorInsideExpandedIsland,
        bool pointerCaptureActive,
        bool cleanModifierHeld)
    {
        bool isExpanded = _state == OverlayInteractionState.MiniPlayerExpanded;
        bool isHoverHidden = _state is OverlayInteractionState.EvadingOut or OverlayInteractionState.GhostClickThrough;

        // Show HWND_Input ONLY when MiniPlayerExpanded is active and cursor is inside expanded island
        // (or during active pointer capture / forceExpandedByScene). Passive Floating mode is 100% 0.0ms click-through!
        bool shouldShowInput = isExpanded && (forceExpandedByScene || pointerCaptureActive || cursorInsideExpandedIsland);

        int pollMs;
        if (_state == OverlayInteractionState.PausedDormant)
        {
            pollMs = 0;
        }
        else if (!behavior.HoverHide && behavior.MiniPlayerModifier == HotModifiers.None && !isExpanded)
        {
            pollMs = 0;
        }
        else if (isExpanded
            || pointerCaptureActive
            || cleanModifierHeld
            || _state is OverlayInteractionState.EvadingOut or OverlayInteractionState.RecoveringIn or OverlayInteractionState.SummonArmed)
        {
            pollMs = NearPollIntervalMs; // 8ms (120Hz)
        }
        else if (inNearZone)
        {
            if (_state == OverlayInteractionState.GhostClickThrough && !cursorActive)
            {
                pollMs = keepOutBox.Contains(obs.ScreenX, obs.ScreenY)
                    ? GhostInKeepOutPollIntervalMs // 33ms when resting inside keepOutBox so zero-motion Ctrl press wakes fast
                    : RestingGhostPollIntervalMs;  // 100ms outside keepOutBox
            }
            else
            {
                pollMs = NearPollIntervalMs; // 8ms (120Hz) in near-zone
            }
        }
        else
        {
            pollMs = FarPollIntervalMs; // 200ms when cursor far
        }

        return new HoverMachineDecision(
            State: _state,
            IsHoverHidden: isHoverHidden,
            IsMiniPlayerExpanded: isExpanded,
            ShouldShowInputWindow: shouldShowInput,
            RecommendedPollIntervalMs: pollMs,
            EnterBoxScreenPx: enterBox,
            KeepOutBoxScreenPx: keepOutBox);
    }

    /// <summary>
    /// Liang-Barsky 2D segment-rectangle intersection test so rapid cursor sweeps across the island
    /// between 8ms samples are caught deterministically.
    /// </summary>
    public static bool SegmentIntersectsRect(int x0, int y0, int x1, int y1, RectPx rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return false;
        }

        if (rect.Contains(x0, y0) || rect.Contains(x1, y1))
        {
            return true;
        }

        double dx = x1 - x0;
        double dy = y1 - y0;
        double tMin = 0.0;
        double tMax = 1.0;

        double rightEdge = rect.Right - 0.001;
        double bottomEdge = rect.Bottom - 0.001;

        if (!ClipTest(-dx, x0 - rect.Left, ref tMin, ref tMax)) return false;
        if (!ClipTest(dx, rightEdge - x0, ref tMin, ref tMax)) return false;
        if (!ClipTest(-dy, y0 - rect.Top, ref tMin, ref tMax)) return false;
        if (!ClipTest(dy, bottomEdge - y0, ref tMin, ref tMax)) return false;

        return tMax >= tMin;
    }

    private static bool ClipTest(double p, double q, ref double tMin, ref double tMax)
    {
        if (Math.Abs(p) < 1e-9)
        {
            return q >= 0.0;
        }

        double r = q / p;
        if (p < 0.0)
        {
            if (r > tMax) return false;
            if (r > tMin) tMin = r;
        }
        else
        {
            if (r < tMin) return false;
            if (r < tMax) tMax = r;
        }
        return true;
    }

    /// <summary>
    /// Newton-Raphson solver for CSS cubic-bezier(x1, y1, x2, y2), clamped strictly to [0, 1] for zero-overshoot curves.
    /// </summary>
    public static float EvaluateCubicBezierY(float x, float x1, float y1, float x2, float y2)
    {
        if (x <= 0.0f) return 0.0f;
        if (x >= 1.0f) return 1.0f;

        float u = x;
        for (int i = 0; i < 6; i++)
        {
            float inv = 1.0f - u;
            float bx = 3.0f * inv * inv * u * x1 + 3.0f * inv * u * u * x2 + u * u * u - x;
            if (Math.Abs(bx) < 1e-5f) break;
            float dbx = 3.0f * inv * inv * x1 + 6.0f * inv * u * (x2 - x1) + 3.0f * u * u * (1.0f - x2);
            if (Math.Abs(dbx) < 1e-6f) break;
            u = Math.Clamp(u - bx / dbx, 0.0f, 1.0f);
        }

        float invU = 1.0f - u;
        float by = 3.0f * invU * invU * u * y1 + 3.0f * invU * u * u * y2 + u * u * u;
        return Math.Clamp(by, 0.0f, 1.0f);
    }
}
