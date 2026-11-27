#nullable enable
using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

using WpfCursors = System.Windows.Input.Cursors;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace Sill.App.UI.Controls;

/// <summary>
/// Custom zero-plastic 40x20 DIP pill toggle switch drawn in OnRender.
/// Silent IsOn setter never triggers UserToggled, preventing scene-sync echo loops.
/// </summary>
public sealed class StudioToggleSwitch : FrameworkElement
{
    private const double TrackW = 40.0;
    private const double TrackH = 20.0;

    private static readonly DependencyProperty ProgressProperty =
        DependencyProperty.Register(
            nameof(Progress),
            typeof(double),
            typeof(StudioToggleSwitch),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private bool _isOn;
    private bool _isHovered;
    private bool _isPressed;

    public StudioToggleSwitch(bool initialOn = false)
    {
        Width = TrackW;
        Height = TrackH;
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = WpfCursors.Hand;
        SnapsToDevicePixels = true;

        _isOn = initialOn;
        StudioRender.SetDirect(this, ProgressProperty, initialOn ? 1.0 : 0.0);

        IsEnabledChanged += (_, _) =>
        {
            Cursor = IsEnabled ? WpfCursors.Hand : WpfCursors.Arrow;
            _isHovered = false;
            _isPressed = false;
            InvalidateVisual();
        };
    }

    public event Action<bool>? UserToggled;

    private double Progress => (double)GetValue(ProgressProperty);

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value)
            {
                return;
            }
            _isOn = value;
            double target = value ? 1.0 : 0.0;
            if (IsLoaded)
            {
                StudioRender.Animate(this, ProgressProperty, target, durationMs: 160);
            }
            else
            {
                StudioRender.SetDirect(this, ProgressProperty, target);
            }
        }
    }

    protected override WpfSize MeasureOverride(WpfSize availableSize) => new(TrackW, TrackH);

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnMouseEnter(WpfMouseEventArgs e)
    {
        base.OnMouseEnter(e);
        if (IsEnabled)
        {
            _isHovered = true;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(WpfMouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovered = false;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(WpfMouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsEnabled)
        {
            return;
        }

        Focus();
        _isPressed = true;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(WpfMouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isPressed)
        {
            return;
        }

        _isPressed = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        WpfPoint pt = e.GetPosition(this);
        if (IsEnabled && pt.X >= -4 && pt.X <= ActualWidth + 4 && pt.Y >= -4 && pt.Y <= ActualHeight + 4)
        {
            ToggleFromUser();
        }
        else
        {
            InvalidateVisual();
        }
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(WpfMouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _isPressed = false;
        InvalidateVisual();
    }

    protected override void OnKeyDown(WpfKeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled)
        {
            return;
        }

        if (e.Key is Key.Space or Key.Enter)
        {
            ToggleFromUser();
            e.Handled = true;
        }
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }

    internal void InvokeAutomationToggle()
    {
        if (IsEnabled)
        {
            ToggleFromUser();
        }
    }

    private void ToggleFromUser()
    {
        IsOn = !_isOn;
        UserToggled?.Invoke(_isOn);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double dpi = StudioRender.GetDpiScale(this);
        double p = Math.Clamp(Progress, 0.0, 1.0);
        Rect fullRect = new(0, 0, TrackW, TrackH);

        if (!IsEnabled)
        {
            dc.PushOpacity(0.42);
        }

        try
        {
            // Off track layer
            if (p < 0.999)
            {
                dc.PushOpacity(1.0 - p);
                Rect strokeRect = StudioRender.SnapHairlineRect(fullRect, dpi, 1.0);
                var borderBrush = _isHovered
                    ? WinShunStudioTokens.SecondaryTextBrush
                    : WinShunStudioTokens.ToggleOffBorderBrush;
                dc.DrawRoundedRectangle(
                    WinShunStudioTokens.PillTrackBrush,
                    new WpfPen(borderBrush, 1.0),
                    strokeRect,
                    9.5,
                    9.5);
                dc.Pop();
            }

            // On track layer
            if (p > 0.001)
            {
                dc.PushOpacity(p);
                var onFill = _isPressed
                    ? WinShunStudioTokens.AccentPressedBrush
                    : (_isHovered ? WinShunStudioTokens.AccentHoverBrush : WinShunStudioTokens.AccentCyanBrush);
                dc.DrawRoundedRectangle(onFill, null, fullRect, 10.0, 10.0);
                dc.Pop();
            }

            // Thumb
            double thumbCenterX = 10.0 + 20.0 * p;
            double baseDiameter = _isHovered ? 13.5 : 12.5;
            double thumbW = _isPressed ? 16.5 : baseDiameter;
            double thumbH = _isPressed ? 13.5 : baseDiameter;

            // Pull pressed thumb slightly inward
            double shift = _isPressed ? (_isOn ? -1.5 : 1.5) : 0.0;
            Rect thumbRect = new(
                thumbCenterX + shift - thumbW * 0.5,
                (TrackH - thumbH) * 0.5,
                thumbW,
                thumbH);

            if (p < 0.999)
            {
                dc.PushOpacity(1.0 - p);
                dc.DrawRoundedRectangle(WinShunStudioTokens.ToggleOffThumbBrush, null, thumbRect, thumbH * 0.5, thumbH * 0.5);
                dc.Pop();
            }

            if (p > 0.001)
            {
                dc.PushOpacity(p);
                dc.DrawRoundedRectangle(WinShunStudioTokens.OnAccentTextBrush, null, thumbRect, thumbH * 0.5, thumbH * 0.5);
                dc.Pop();
            }
        }
        finally
        {
            if (!IsEnabled)
            {
                dc.Pop();
            }
        }

        StudioRender.DrawKeyboardFocusRing(dc, this, fullRect, 10.0);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new StudioToggleAutomationPeer(this);

    private sealed class StudioToggleAutomationPeer : FrameworkElementAutomationPeer, IToggleProvider
    {
        private readonly StudioToggleSwitch _owner;

        public StudioToggleAutomationPeer(StudioToggleSwitch owner) : base(owner) => _owner = owner;

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        protected override string GetClassNameCore() => nameof(StudioToggleSwitch);
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Toggle ? this : base.GetPattern(patternInterface);

        public ToggleState ToggleState => _owner.IsOn ? ToggleState.On : ToggleState.Off;
        public void Toggle() => _owner.InvokeAutomationToggle();
    }
}
