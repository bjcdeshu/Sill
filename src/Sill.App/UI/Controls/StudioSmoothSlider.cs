#nullable enable
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using WpfCursors = System.Windows.Input.Cursors;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace Sill.App.UI.Controls;

/// <summary>
/// Custom zero-plastic smooth slider with 4 DIP rounded track, magnetic snap stops,
/// layered dark+cyan thumb, double-click reset to DefaultValue, and wheel pass-through.
/// </summary>
public sealed class StudioSmoothSlider : FrameworkElement
{
    private const double HitHeight = 28.0;
    private const double ThumbOuterRadius = 9.0; // 18 DIP diameter

    private double _min;
    private double _max;
    private double _step;
    private double _defaultValue;
    private double _value;
    private double _snapRadius;
    private IReadOnlyList<double> _snapStops = Array.Empty<double>();

    private bool _isHovered;
    private bool _isDragging;
    private DispatcherTimer? _keyboardCommitTimer;

    public StudioSmoothSlider(
        double minimum,
        double maximum,
        double initialValue,
        double step = 1.0,
        double defaultValue = 100.0,
        IReadOnlyList<double>? snapStops = null,
        double snapRadius = 1.5)
    {
        _min = minimum;
        _max = Math.Max(minimum + 0.001, maximum);
        _step = Math.Max(0.001, step);
        _defaultValue = Math.Clamp(defaultValue, _min, _max);
        _value = Quantize(initialValue, allowSnap: false);
        _snapStops = snapStops ?? Array.Empty<double>();
        _snapRadius = Math.Max(0.0, snapRadius);

        Height = HitHeight;
        MinWidth = 120;
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = WpfCursors.Hand;
        SnapsToDevicePixels = true;

        IsEnabledChanged += (_, _) =>
        {
            Cursor = IsEnabled ? WpfCursors.Hand : WpfCursors.Arrow;
            _isHovered = false;
            if (!IsEnabled && _isDragging)
            {
                FinishDrag(commit: false);
            }
            InvalidateVisual();
        };
    }

    public event Action<double>? UserValueChanging;
    public event Action<double>? UserValueCommitted;

    public double Minimum => _min;
    public double Maximum => _max;
    public double Step => _step;
    public double DefaultValue => _defaultValue;
    public bool IsUserInteracting => _isDragging || (_keyboardCommitTimer?.IsEnabled == true);

    public double Value
    {
        get => _value;
        set
        {
            double clamped = Quantize(value, allowSnap: false);
            if (Math.Abs(_value - clamped) > 0.0001)
            {
                _value = clamped;
                InvalidateVisual();
            }
        }
    }

    protected override WpfSize MeasureOverride(WpfSize availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? 240.0 : Math.Max(120.0, availableSize.Width);
        return new WpfSize(w, HitHeight);
    }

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

        // Double-clicking resets to DefaultValue cleanly
        if (e.ClickCount == 2)
        {
            SetFromUser(_defaultValue, allowSnap: false, commitImmediately: true);
            e.Handled = true;
            return;
        }

        _isDragging = true;
        CaptureMouse();
        bool bypassSnap = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        double raw = PositionToValue(e.GetPosition(this).X);
        SetFromUser(raw, allowSnap: !bypassSnap, commitImmediately: false);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(WpfMouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDragging)
        {
            return;
        }

        bool bypassSnap = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        double raw = PositionToValue(e.GetPosition(this).X);
        SetFromUser(raw, allowSnap: !bypassSnap, commitImmediately: false);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(WpfMouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isDragging)
        {
            return;
        }

        FinishDrag(commit: true);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(WpfMouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_isDragging)
        {
            FinishDrag(commit: true);
        }
    }

    protected override void OnKeyDown(WpfKeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled)
        {
            return;
        }

        double? target = e.Key switch
        {
            Key.Left or Key.Down => _value - _step,
            Key.Right or Key.Up => _value + _step,
            Key.PageDown => _value - _step * 10.0,
            Key.PageUp => _value + _step * 10.0,
            Key.Home => _min,
            Key.End => _max,
            _ => null
        };

        if (target.HasValue)
        {
            SetFromUser(target.Value, allowSnap: false, commitImmediately: false);
            ArmKeyboardCommitTimer();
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
        FlushKeyboardCommitIfNeeded();
        InvalidateVisual();
    }

    private void FinishDrag(bool commit)
    {
        _isDragging = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }
        InvalidateVisual();
        if (commit)
        {
            UserValueCommitted?.Invoke(_value);
        }
    }

    private void ArmKeyboardCommitTimer()
    {
        if (_keyboardCommitTimer is null)
        {
            _keyboardCommitTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(260),
                DispatcherPriority.Normal,
                (_, _) => FlushKeyboardCommitIfNeeded(),
                Dispatcher);
        }
        _keyboardCommitTimer.Stop();
        _keyboardCommitTimer.Start();
    }

    private void FlushKeyboardCommitIfNeeded()
    {
        if (_keyboardCommitTimer is { IsEnabled: true })
        {
            _keyboardCommitTimer.Stop();
            UserValueCommitted?.Invoke(_value);
        }
    }

    internal void SetFromAutomation(double raw)
    {
        if (IsEnabled)
        {
            SetFromUser(raw, allowSnap: false, commitImmediately: true);
        }
    }

    private void SetFromUser(double raw, bool allowSnap, bool commitImmediately)
    {
        double next = Quantize(raw, allowSnap);
        bool changed = Math.Abs(next - _value) > 0.0001;
        _value = next;
        if (changed)
        {
            InvalidateVisual();
            UserValueChanging?.Invoke(_value);
        }
        if (commitImmediately)
        {
            UserValueCommitted?.Invoke(_value);
        }
    }

    private double PositionToValue(double x)
    {
        double travel = Math.Max(1.0, ActualWidth - ThumbOuterRadius * 2.0);
        double t = Math.Clamp((x - ThumbOuterRadius) / travel, 0.0, 1.0);
        return _min + t * (_max - _min);
    }

    private double ValueToCenterX(double val, double width)
    {
        double travel = Math.Max(1.0, width - ThumbOuterRadius * 2.0);
        double t = Math.Clamp((val - _min) / (_max - _min), 0.0, 1.0);
        return ThumbOuterRadius + t * travel;
    }

    private double Quantize(double raw, bool allowSnap)
    {
        double v = Math.Clamp(raw, _min, _max);
        if (allowSnap && _snapRadius > 0 && _snapStops.Count > 0)
        {
            foreach (double stop in _snapStops)
            {
                if (Math.Abs(v - stop) <= _snapRadius)
                {
                    return Math.Clamp(stop, _min, _max);
                }
            }
        }

        double steps = Math.Round((v - _min) / _step);
        return Math.Clamp(_min + steps * _step, _min, _max);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = Math.Max(ThumbOuterRadius * 2.0 + 4.0, ActualWidth);
        double cy = HitHeight * 0.5;
        double trackLeft = ThumbOuterRadius;
        double trackRight = w - ThumbOuterRadius;
        double trackW = Math.Max(2.0, trackRight - trackLeft);
        double thumbX = ValueToCenterX(_value, w);

        // Transparent hit-test backing across entire 28 DIP height
        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, w, HitHeight));

        if (!IsEnabled)
        {
            dc.PushOpacity(0.42);
        }

        try
        {
            // Snap stop ticks underneath track
            if (_snapStops.Count > 0)
            {
                foreach (double stop in _snapStops)
                {
                    if (stop < _min || stop > _max) continue;
                    double sx = ValueToCenterX(stop, w);
                    dc.DrawEllipse(WinShunStudioTokens.TertiaryTextBrush, null, new WpfPoint(sx, cy + 7.5), 1.25, 1.25);
                }
            }

            // Unfilled track
            Rect trackRect = new(trackLeft, cy - 2.0, trackW, 4.0);
            dc.DrawRoundedRectangle(WinShunStudioTokens.SliderTrackBrush, null, trackRect, 2.0, 2.0);

            // Filled accent bar
            double fillW = Math.Max(0.0, thumbX - trackLeft);
            if (fillW > 0.5)
            {
                Rect fillRect = new(trackLeft, cy - 2.0, fillW, 4.0);
                dc.DrawRoundedRectangle(WinShunStudioTokens.AccentCyanBrush, null, fillRect, 2.0, 2.0);
            }

            // Outer dark thumb + inner cyan core
            var outerFill = _isDragging
                ? WinShunStudioTokens.ControlFillPressedBrush
                : (_isHovered ? WinShunStudioTokens.ControlFillHoverBrush : WinShunStudioTokens.PillActiveBrush);
            dc.DrawEllipse(outerFill, WinShunStudioTokens.PillActiveBorderPen, new WpfPoint(thumbX, cy), ThumbOuterRadius, ThumbOuterRadius);

            double innerR = _isDragging ? 3.5 : (_isHovered ? 5.0 : 4.2);
            var innerBrush = _isHovered || _isDragging
                ? WinShunStudioTokens.AccentHoverBrush
                : WinShunStudioTokens.AccentCyanBrush;
            dc.DrawEllipse(innerBrush, null, new WpfPoint(thumbX, cy), innerR, innerR);
        }
        finally
        {
            if (!IsEnabled)
            {
                dc.Pop();
            }
        }

        StudioRender.DrawKeyboardFocusRing(dc, this, new Rect(0, 2, w, HitHeight - 4), 6.0);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new StudioSliderAutomationPeer(this);

    private sealed class StudioSliderAutomationPeer : FrameworkElementAutomationPeer, IRangeValueProvider
    {
        private readonly StudioSmoothSlider _owner;

        public StudioSliderAutomationPeer(StudioSmoothSlider owner) : base(owner) => _owner = owner;

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(StudioSmoothSlider);
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.RangeValue ? this : base.GetPattern(patternInterface);

        public bool IsReadOnly => !_owner.IsEnabled;
        public double LargeChange => _owner.Step * 10.0;
        public double Maximum => _owner.Maximum;
        public double Minimum => _owner.Minimum;
        public double SmallChange => _owner.Step;
        public double Value => _owner.Value;
        public void SetValue(double value) => _owner.SetFromAutomation(value);
    }
}
