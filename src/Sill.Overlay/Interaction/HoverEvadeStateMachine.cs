#nullable enable
using System;
using System.Collections.Generic;
using Sill.Contracts;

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
    HotModifiers HeldModifiers);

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
/// Anti-flicker adaptive hover-evade &amp; Ctrl+Hover upward transport state machine:
/// - High-resolution QPC millisecond clock (zero 15.6ms TickCount64 quantization at 240Hz).
/// - Adaptive cadence: 0 wakeups when dormant/suppressed, 200ms far (Y &lt; bottom - 240px), 8ms (120Hz) in near-zone.
/// - Swept-segment hit test between consecutive samples so fast flicks never skip the island.
/// - Asymmetric song-wide W_max KeepOut hysteresis (guarded against suppressed frames) + exponential strobe backoff + VK_LBUTTON drag-lock.
/// - Ctrl+Hover upward summon (held &gt;= 120ms + &gt;= 8px motion, !dragLocked) + immediate unlocked HWND_Input hide &amp; smooth evade on exit.
/// </summary>
public sealed class HoverEvadeStateMachine
{
    public const int NearZoneHeightPx = 240;
    public const int FarPollIntervalMs = 200;
    public const int NearPollIntervalMs = 8;
    public const int RestingGhostPollIntervalMs = 100;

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
    private int _modifierDownX;
    private int _modifierDownY;
    private double _modifierMaxDisplacementPx;

    private double? _enterHoverSinceMs;
    private double? _outsideKeepOutSinceMs;
    private bool _hasEnteredExpandedIsland;

    private string? _currentTrackKey;
    private int _songWideMaxWidthPx = 240;
    private int _maxAllowedWidthPx = 900;

    public OverlayInteractionState State => _state;
    public int SongWideMaxWidthPx => _songWideMaxWidthPx;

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
        RectPx? pendingWiderPillScreenPx = null)
    {
        double s = dpiScale > 0.25 ? dpiScale : 1.0;

        // Track song-wide W_max monotonically ONLY when unsuppressed (never let suppressed canvas bounds blow up W_max!)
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
        bool dragLocked = obs.MouseButtonDown || (obs.NowMs - _lastMouseButtonUpMs) < DragReleaseLockoutMs;

        // 3. Track summon modifier hold duration & motion since modifier pressed
        bool summonConfigured = behavior.MiniPlayerModifier != HotModifiers.None;
        bool modifierHeld = summonConfigured && (obs.HeldModifiers & behavior.MiniPlayerModifier) == behavior.MiniPlayerModifier;
        if (modifierHeld)
        {
            if (!_modifierWasHeld)
            {
                _modifierWasHeld = true;
                _modifierDownMs = obs.NowMs;
                _modifierDownX = obs.ScreenX;
                _modifierDownY = obs.ScreenY;
                _modifierMaxDisplacementPx = 0.0;
            }
            else
            {
                double dx = obs.ScreenX - _modifierDownX;
                double dy = obs.ScreenY - _modifierDownY;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > _modifierMaxDisplacementPx)
                {
                    _modifierMaxDisplacementPx = dist;
                }
            }
        }
        else
        {
            _modifierWasHeld = false;
            _modifierMaxDisplacementPx = 0.0;
        }

        bool modifierHoldSatisfied = modifierHeld && (obs.NowMs - _modifierDownMs) >= Math.Max(0, behavior.MiniPlayerHoldMs);
        bool modifierMotionSatisfied = _modifierMaxDisplacementPx >= Math.Max(0, behavior.MiniPlayerMinMovePx);

        // 4. Construct EnterBox E(t) and asymmetric song-wide KeepOutBox K
        int enterPadX = Math.Max(10, (int)Math.Round(12.0 * s));
        int enterPadTop = Math.Max(8, (int)Math.Round(10.0 * s));
        var enterBox = new RectPx(
            livePillScreenPx.Left - enterPadX,
            livePillScreenPx.Top - enterPadTop,
            livePillScreenPx.Right + enterPadX,
            monitorBoundsPx.Bottom);

        int centerX = monitorBoundsPx.Left + monitorBoundsPx.Width / 2;
        int keepOutHalfW = _songWideMaxWidthPx / 2 + Math.Max(28, (int)Math.Round(36.0 * s));
        int keepOutHeight = Math.Max(livePillScreenPx.Height, (int)Math.Round(56.0 * s)) + Math.Max(20, (int)Math.Round(24.0 * s));
        var keepOutBox = new RectPx(
            centerX - keepOutHalfW,
            monitorBoundsPx.Bottom - keepOutHeight,
            centerX + keepOutHalfW,
            monitorBoundsPx.Bottom);

        bool cursorInsideExpandedIsland = expandedIslandScreenPx.Contains(obs.ScreenX, obs.ScreenY);

        // 5. Scene suppression immediately enters PausedDormant with 0 wakeups
        if (sceneSuppressed)
        {
            _state = OverlayInteractionState.PausedDormant;
            _transitionStartProgress = 1.0f;
            _enterHoverSinceMs = null;
            _outsideKeepOutSinceMs = null;
            _hasEnteredExpandedIsland = false;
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

        // External hotkey / interactive lock forces MiniPlayerExpanded
        if (forceExpandedByScene)
        {
            if (_state != OverlayInteractionState.MiniPlayerExpanded)
            {
                _state = OverlayInteractionState.MiniPlayerExpanded;
                _stateEnteredMs = obs.NowMs;
                _transitionStartProgress = 0.0f;
                _hasEnteredExpandedIsland = cursorInsideExpandedIsland;
            }
            _prevX = obs.ScreenX;
            _prevY = obs.ScreenY;
            return BuildDecision(obs, monitorBoundsPx, behavior, enterBox, keepOutBox, cursorActive, forceExpandedByScene: true, cursorInsideExpandedIsland);
        }

        // Evaluate point & swept-segment hits
        bool pointInEnter = enterBox.Contains(obs.ScreenX, obs.ScreenY);
        bool sweptHitEnter = SegmentIntersectsRect(_prevX, _prevY, obs.ScreenX, obs.ScreenY, enterBox);
        bool pendingWidthHitsActiveCursor = cursorActive
            && pendingWiderPillScreenPx is { } widerPill
            && new RectPx(
                widerPill.Left - enterPadX,
                widerPill.Top - enterPadTop,
                widerPill.Right + enterPadX,
                monitorBoundsPx.Bottom).Contains(obs.ScreenX, obs.ScreenY);

        bool inNearZone = obs.ScreenY >= (monitorBoundsPx.Bottom - NearZoneHeightPx)
            && obs.ScreenY <= monitorBoundsPx.Bottom + 4
            && obs.ScreenX >= monitorBoundsPx.Left
            && obs.ScreenX < monitorBoundsPx.Right;

        // Require !dragLocked so button-drag / release-tail never triggers summon
        bool canSummonNow = modifierHoldSatisfied && modifierMotionSatisfied && !dragLocked && (pointInEnter || sweptHitEnter);

        int evadeOutMs = vanishStyle == VanishStyle.OpticalDissolve ? DissolveOutDurationMs : SlideOutDurationMs;
        int recoverInMs = vanishStyle == VanishStyle.OpticalDissolve ? DissolveInDurationMs : SlideInDurationMs;

        // Wake from PausedDormant
        if (_state == OverlayInteractionState.PausedDormant)
        {
            if (behavior.HoverHide && cursorActive && keepOutBox.Contains(obs.ScreenX, obs.ScreenY))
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
                if (canSummonNow)
                {
                    EnterExpanded(obs.NowMs, cursorInsideExpandedIsland);
                    break;
                }

                if (modifierHoldSatisfied && !dragLocked && inNearZone)
                {
                    _state = OverlayInteractionState.SummonArmed;
                    _stateEnteredMs = obs.NowMs;
                    _enterHoverSinceMs = null;
                    break;
                }

                if (behavior.HoverHide && cursorActive && (pointInEnter || sweptHitEnter || pendingWidthHitsActiveCursor))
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
                if (dragLocked || !modifierHeld || !inNearZone)
                {
                    if (behavior.HoverHide && cursorActive && pointInEnter && !modifierHeld)
                    {
                        StartEvadeOut(obs.NowMs, currentVanishProgress: 0.0f);
                    }
                    else
                    {
                        _state = OverlayInteractionState.DockedActive;
                        _stateEnteredMs = obs.NowMs;
                    }
                    break;
                }

                if (modifierMotionSatisfied && (pointInEnter || sweptHitEnter))
                {
                    EnterExpanded(obs.NowMs, cursorInsideExpandedIsland);
                }
                break;
            }

            case OverlayInteractionState.EvadingOut:
            {
                if (canSummonNow)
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
                if (!behavior.HoverHide)
                {
                    StartRecoverIn(obs.NowMs, currentVanishProgress: 1.0f);
                    break;
                }

                if (canSummonNow)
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
                if (canSummonNow)
                {
                    EnterExpanded(obs.NowMs, cursorInsideExpandedIsland);
                    break;
                }

                float curProgress = EvaluateVanishProgress(obs.NowMs, evadeOutMs, recoverInMs);
                if (behavior.HoverHide && cursorActive && (pointInEnter || sweptHitEnter))
                {
                    // Interrupt smoothly from current mid-flight value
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
                if (cursorInsideExpandedIsland)
                {
                    _hasEnteredExpandedIsland = true;
                }
                else
                {
                    // Unlocked expansion: immediately clear hover latch & hide HWND_Input once cursor leaves expanded island
                    // (allowing a brief 90ms approach grace only if Ctrl is still held inside EnterBox before first entering expandedIslandScreenPx)
                    bool stillApproachingFromRim = !_hasEnteredExpandedIsland
                        && modifierHeld
                        && !obs.MouseButtonDown
                        && pointInEnter
                        && (obs.NowMs - _stateEnteredMs) < InputCollapseDelayMs;

                    if (!stillApproachingFromRim)
                    {
                        ExitExpanded(obs.NowMs, behavior.HoverHide && cursorActive && keepOutBox.Contains(obs.ScreenX, obs.ScreenY));
                    }
                }
                break;
            }
        }

        _prevX = obs.ScreenX;
        _prevY = obs.ScreenY;
        return BuildDecision(obs, monitorBoundsPx, behavior, enterBox, keepOutBox, cursorActive, forceExpandedByScene: false, cursorInsideExpandedIsland);
    }

    public HoverVanishVisualSample EvaluateVisualSample(
        double nowMs,
        VanishStyle style,
        float islandHeightPx,
        double dpiScale)
    {
        int evadeOutMs = style == VanishStyle.OpticalDissolve ? DissolveOutDurationMs : SlideOutDurationMs;
        int recoverInMs = style == VanishStyle.OpticalDissolve ? DissolveInDurationMs : SlideInDurationMs;

        float p = EvaluateVanishProgress(nowMs, evadeOutMs, recoverInMs);
        float rimBoost = _state == OverlayInteractionState.SummonArmed ? 1.65f : 1.0f;

        if (style == VanishStyle.OpticalDissolve)
        {
            float opacity = Math.Clamp(1.0f - p, 0.0f, 1.0f);
            float scale = 1.0f - 0.018f * p; // 1.0 -> 0.982 about BottomCenter
            return new HoverVanishVisualSample(0.0f, opacity, scale, rimBoost);
        }
        else
        {
            // SlideIntoBezel: zero-overshoot downward retraction into Y = 1440 bezel
            float fullSlidePx = islandHeightPx + (float)(5.0 * Math.Max(1.0, dpiScale));
            float translateY = fullSlidePx * p;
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
                // Smooth acceleration into bezel: cubic-bezier(0.32, 0, 0.24, 1) approximation (zero bounce)
                float eased = EvaluateCubicBezierY(t, 0.32f, 0.0f, 0.24f, 1.0f);
                return _transitionStartProgress + (1.0f - _transitionStartProgress) * eased;
            }

            case OverlayInteractionState.RecoveringIn:
            {
                float t = recoverInMs <= 0 ? 1.0f : (float)Math.Clamp((nowMs - _stateEnteredMs) / recoverInMs, 0.0, 1.0);
                // Critically-damped / OutCubic zero-overshoot restore: cubic-bezier(0.22, 1.0, 0.36, 1.0)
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
    }

    private void ExitExpanded(double nowMs, bool cursorInsideKeepOut)
    {
        _hasEnteredExpandedIsland = false;
        if (cursorInsideKeepOut)
        {
            // Smoothly evade out from visible state instead of snapping straight to invisible GhostClickThrough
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
        RectPx monitorBoundsPx,
        BehaviorSettings behavior,
        RectPx enterBox,
        RectPx keepOutBox,
        bool cursorActive,
        bool forceExpandedByScene,
        bool cursorInsideExpandedIsland)
    {
        bool isExpanded = _state == OverlayInteractionState.MiniPlayerExpanded;
        bool isHoverHidden = _state is OverlayInteractionState.EvadingOut or OverlayInteractionState.GhostClickThrough;
        // Show HWND_Input ONLY while cursor is inside the expanded island rect or InteractiveLocked / forceExpandedByScene
        bool shouldShowInput = isExpanded && (forceExpandedByScene || cursorInsideExpandedIsland);

        int pollMs;
        if (_state == OverlayInteractionState.PausedDormant)
        {
            pollMs = 0;
        }
        else if (!behavior.HoverHide && behavior.MiniPlayerModifier == HotModifiers.None && !isExpanded)
        {
            pollMs = 0;
        }
        else if (isExpanded || _state is OverlayInteractionState.EvadingOut or OverlayInteractionState.RecoveringIn or OverlayInteractionState.SummonArmed)
        {
            pollMs = NearPollIntervalMs; // 8ms (120Hz)
        }
        else if (obs.ScreenY >= monitorBoundsPx.Bottom - NearZoneHeightPx && obs.ScreenY <= monitorBoundsPx.Bottom + 8)
        {
            pollMs = (_state == OverlayInteractionState.GhostClickThrough && !cursorActive)
                ? RestingGhostPollIntervalMs
                : NearPollIntervalMs; // 8ms (120Hz) in bottom near-zone
        }
        else
        {
            pollMs = FarPollIntervalMs; // 200ms when cursor far (Y < bottom - 240px)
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
