#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace Sill.App.UI.Controls;

public readonly record struct StudioSegmentOption<T>(string Label, T Value, string? ShortLabel = null);

/// <summary>
/// Custom zero-plastic segmented pill selector drawn in OnRender with an animated sliding active thumb,
/// automatic ShortLabel fallback when width is compact, and silent SelectedIndex / SelectedValue setters.
/// </summary>
public class StudioSegmentedControl : FrameworkElement
{
    private const double ControlHeight = 32.0;
    private const double TrackPad = 3.0;

    private static readonly DependencyProperty ThumbXProperty =
        DependencyProperty.Register(
            nameof(ThumbX),
            typeof(double),
            typeof(StudioSegmentedControl),
            new FrameworkPropertyMetadata(TrackPad, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty ThumbWProperty =
        DependencyProperty.Register(
            nameof(ThumbW),
            typeof(double),
            typeof(StudioSegmentedControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Typeface SegmentTypeface = new(
        WinShunStudioTokens.UiFont,
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    private readonly string[] _labels;
    private readonly string[] _shortLabels;
    private readonly bool[] _segmentEnabled;

    private int _selectedIndex = -1;
    private int _hoveredIndex = -1;
    private bool _thumbInitialized;

    public StudioSegmentedControl(IReadOnlyList<(string Label, string? ShortLabel)> segments, int initialIndex = 0)
    {
        if (segments is null || segments.Count == 0)
        {
            throw new ArgumentException("Segments must not be empty.", nameof(segments));
        }

        _labels = new string[segments.Count];
        _shortLabels = new string[segments.Count];
        _segmentEnabled = new bool[segments.Count];
        for (int i = 0; i < segments.Count; i++)
        {
            _labels[i] = segments[i].Label;
            _shortLabels[i] = string.IsNullOrWhiteSpace(segments[i].ShortLabel) ? segments[i].Label : segments[i].ShortLabel!;
            _segmentEnabled[i] = true;
        }

        _selectedIndex = initialIndex >= 0 && initialIndex < segments.Count ? initialIndex : -1;

        Height = ControlHeight;
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = WpfCursors.Hand;
        SnapsToDevicePixels = true;

        SizeChanged += (_, _) => SyncThumbGeometry(animate: false);
        IsEnabledChanged += (_, _) =>
        {
            Cursor = IsEnabled ? WpfCursors.Hand : WpfCursors.Arrow;
            _hoveredIndex = -1;
            InvalidateVisual();
        };
    }

    public event Action<int>? UserSelected;

    private double ThumbX => (double)GetValue(ThumbXProperty);
    private double ThumbW => (double)GetValue(ThumbWProperty);

    public int SegmentCount => _labels.Length;

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int next = value >= 0 && value < _labels.Length ? value : -1;
            if (_selectedIndex == next)
            {
                return;
            }
            bool hadPrevious = _selectedIndex >= 0;
            _selectedIndex = next;
            SyncThumbGeometry(animate: IsLoaded && hadPrevious && next >= 0);
            InvalidateVisual();
        }
    }

    public void SetSegmentEnabled(int index, bool enabled)
    {
        if (index >= 0 && index < _segmentEnabled.Length && _segmentEnabled[index] != enabled)
        {
            _segmentEnabled[index] = enabled;
            InvalidateVisual();
        }
    }

    public void UpdateSegmentLabel(int index, string label, string? shortLabel = null)
    {
        if (index >= 0 && index < _labels.Length)
        {
            _labels[index] = label;
            _shortLabels[index] = string.IsNullOrWhiteSpace(shortLabel) ? label : shortLabel!;
            InvalidateVisual();
        }
    }

    protected override WpfSize MeasureOverride(WpfSize availableSize)
    {
        double dpi = StudioRender.GetDpiScale(this);
        double maxShort = 0;
        for (int i = 0; i < _shortLabels.Length; i++)
        {
            FormattedText ft = CreateText(_shortLabels[i], WinShunStudioTokens.PrimaryTextBrush, dpi);
            maxShort = Math.Max(maxShort, ft.WidthIncludingTrailingWhitespace + 20.0);
        }
        double minTotal = TrackPad * 2.0 + maxShort * _labels.Length;
        double desiredW = double.IsInfinity(availableSize.Width)
            ? Math.Max(minTotal, 220.0)
            : Math.Max(100.0, availableSize.Width);
        return new WpfSize(desiredW, ControlHeight);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnMouseMove(WpfMouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsEnabled)
        {
            return;
        }

        int idx = HitTestSegment(e.GetPosition(this).X);
        if (idx >= 0 && !_segmentEnabled[idx])
        {
            idx = -1;
        }

        if (_hoveredIndex != idx)
        {
            _hoveredIndex = idx;
            Cursor = idx >= 0 ? WpfCursors.Hand : WpfCursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(WpfMouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredIndex != -1)
        {
            _hoveredIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(WpfMouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsEnabled)
        {
            return;
        }

        Focus();
        int idx = HitTestSegment(e.GetPosition(this).X);
        if (idx >= 0 && _segmentEnabled[idx])
        {
            SelectFromUser(idx);
        }
        e.Handled = true;
    }

    protected override void OnKeyDown(WpfKeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled)
        {
            return;
        }

        int next = -1;
        if (e.Key == Key.Left)
        {
            next = FindAdjacentEnabled(_selectedIndex < 0 ? _labels.Length : _selectedIndex, -1);
        }
        else if (e.Key == Key.Right)
        {
            next = FindAdjacentEnabled(_selectedIndex, +1);
        }
        else if (e.Key == Key.Home)
        {
            next = FindAdjacentEnabled(-1, +1);
        }
        else if (e.Key == Key.End)
        {
            next = FindAdjacentEnabled(_labels.Length, -1);
        }

        if (next >= 0)
        {
            SelectFromUser(next);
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

    private void SelectFromUser(int idx)
    {
        bool changed = _selectedIndex != idx;
        SelectedIndex = idx;
        if (changed)
        {
            UserSelected?.Invoke(idx);
        }
    }

    private int FindAdjacentEnabled(int from, int step)
    {
        int i = from + step;
        while (i >= 0 && i < _labels.Length)
        {
            if (_segmentEnabled[i])
            {
                return i;
            }
            i += step;
        }
        return -1;
    }

    private int HitTestSegment(double x)
    {
        double innerW = ActualWidth - TrackPad * 2.0;
        if (innerW <= 0 || x < TrackPad || x > ActualWidth - TrackPad)
        {
            return -1;
        }
        double segW = innerW / _labels.Length;
        int idx = (int)((x - TrackPad) / segW);
        return Math.Clamp(idx, 0, _labels.Length - 1);
    }

    private void SyncThumbGeometry(bool animate)
    {
        double innerW = ActualWidth - TrackPad * 2.0;
        if (innerW <= 1.0 || _selectedIndex < 0)
        {
            _thumbInitialized = false;
            return;
        }

        double segW = innerW / _labels.Length;
        double targetX = TrackPad + _selectedIndex * segW;
        double targetW = Math.Max(4.0, segW);

        if (animate && _thumbInitialized)
        {
            StudioRender.Animate(this, ThumbXProperty, targetX, StudioRender.DurNormalMs);
            StudioRender.Animate(this, ThumbWProperty, targetW, StudioRender.DurNormalMs);
        }
        else
        {
            StudioRender.SetDirect(this, ThumbXProperty, targetX);
            StudioRender.SetDirect(this, ThumbWProperty, targetW);
            _thumbInitialized = true;
        }
    }

    private static FormattedText CreateText(string text, System.Windows.Media.Brush foreground, double dpi) =>
        new(
            text,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            SegmentTypeface,
            12.5,
            foreground,
            dpi);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        if (w <= 4.0)
        {
            return;
        }

        double dpi = StudioRender.GetDpiScale(this);
        Rect outer = new(0, 0, w, ControlHeight);

        if (!IsEnabled)
        {
            dc.PushOpacity(0.45);
        }

        try
        {
            // Outer inset track
            Rect trackStroke = StudioRender.SnapHairlineRect(outer, dpi, 1.0);
            dc.DrawRoundedRectangle(
                WinShunStudioTokens.PillTrackBrush,
                WinShunStudioTokens.RowDividerPen,
                trackStroke,
                WinShunStudioTokens.SegmentTrackRadiusDip,
                WinShunStudioTokens.SegmentTrackRadiusDip);

            double innerW = Math.Max(1.0, w - TrackPad * 2.0);
            double segW = innerW / _labels.Length;

            // Hover highlight on unselected segment
            if (_hoveredIndex >= 0 && _hoveredIndex != _selectedIndex)
            {
                Rect hoverRect = new(TrackPad + _hoveredIndex * segW + 1.0, TrackPad, Math.Max(2.0, segW - 2.0), ControlHeight - TrackPad * 2.0);
                dc.DrawRoundedRectangle(WinShunStudioTokens.RowHoverBrush, null, hoverRect, 6.0, 6.0);
            }

            // Sliding active pill thumb
            if (_selectedIndex >= 0)
            {
                if (!_thumbInitialized)
                {
                    SyncThumbGeometry(animate: false);
                }

                Rect thumbRect = new(ThumbX, TrackPad, Math.Max(4.0, ThumbW), ControlHeight - TrackPad * 2.0);
                Rect snappedThumb = StudioRender.SnapHairlineRect(thumbRect, dpi, 1.0);
                dc.DrawRoundedRectangle(
                    WinShunStudioTokens.PillActiveBrush,
                    WinShunStudioTokens.PillActiveBorderPen,
                    snappedThumb,
                    WinShunStudioTokens.ControlCornerRadiusDip,
                    WinShunStudioTokens.ControlCornerRadiusDip);

                // Subtle 1px top highlight inside thumb
                if (snappedThumb.Width > 14.0)
                {
                    double hlY = StudioRender.Snap(thumbRect.Top + 1.0, dpi) + 0.5;
                    dc.DrawLine(
                        new WpfPen(WinShunStudioTokens.CardTopHighlightBrush, 1.0),
                        new WpfPoint(snappedThumb.Left + 6.0, hlY),
                        new WpfPoint(snappedThumb.Right - 6.0, hlY));
                }
            }

            // Decide whether full labels fit comfortably inside segW
            bool useShort = false;
            for (int i = 0; i < _labels.Length; i++)
            {
                FormattedText probe = CreateText(_labels[i], WinShunStudioTokens.PrimaryTextBrush, dpi);
                if (probe.WidthIncludingTrailingWhitespace > segW - 12.0)
                {
                    useShort = true;
                    break;
                }
            }

            for (int i = 0; i < _labels.Length; i++)
            {
                string text = useShort ? _shortLabels[i] : _labels[i];
                System.Windows.Media.Brush fg;
                if (!_segmentEnabled[i])
                {
                    fg = WinShunStudioTokens.DisabledTextBrush;
                }
                else if (i == _selectedIndex)
                {
                    fg = WinShunStudioTokens.PrimaryTextBrush;
                }
                else if (i == _hoveredIndex)
                {
                    fg = WinShunStudioTokens.PrimaryTextBrush;
                }
                else
                {
                    fg = WinShunStudioTokens.SecondaryTextBrush;
                }

                FormattedText ft = CreateText(text, fg, dpi);
                ft.MaxTextWidth = Math.Max(8.0, segW - 6.0);
                ft.MaxLineCount = 1;
                ft.Trimming = TextTrimming.CharacterEllipsis;

                double tx = TrackPad + i * segW + (segW - ft.WidthIncludingTrailingWhitespace) * 0.5;
                double ty = (ControlHeight - ft.Height) * 0.5;
                dc.DrawText(ft, new WpfPoint(tx, ty));
            }
        }
        finally
        {
            if (!IsEnabled)
            {
                dc.Pop();
            }
        }

        StudioRender.DrawKeyboardFocusRing(dc, this, outer, WinShunStudioTokens.SegmentTrackRadiusDip);
    }
}

public sealed class StudioSegmented<T> : StudioSegmentedControl
{
    private readonly T[] _values;
    private readonly IEqualityComparer<T> _comparer;

    public StudioSegmented(
        IReadOnlyList<StudioSegmentOption<T>> options,
        T initialValue,
        IEqualityComparer<T>? comparer = null)
        : base(options.Select(o => (o.Label, o.ShortLabel)).ToList(), FindOptionIndex(options, initialValue, comparer))
    {
        _values = options.Select(o => o.Value).ToArray();
        _comparer = comparer ?? EqualityComparer<T>.Default;

        UserSelected += idx =>
        {
            if (idx >= 0 && idx < _values.Length)
            {
                UserValueSelected?.Invoke(_values[idx]);
            }
        };
    }

    public event Action<T>? UserValueSelected;

    public T? SelectedValue
    {
        get => SelectedIndex >= 0 && SelectedIndex < _values.Length ? _values[SelectedIndex] : default;
        set
        {
            if (value is null)
            {
                SelectedIndex = -1;
                return;
            }
            for (int i = 0; i < _values.Length; i++)
            {
                if (_comparer.Equals(_values[i], value))
                {
                    SelectedIndex = i;
                    return;
                }
            }
            SelectedIndex = -1;
        }
    }

    private static int FindOptionIndex(IReadOnlyList<StudioSegmentOption<T>> options, T target, IEqualityComparer<T>? comparer)
    {
        IEqualityComparer<T> cmp = comparer ?? EqualityComparer<T>.Default;
        for (int i = 0; i < options.Count; i++)
        {
            if (cmp.Equals(options[i].Value, target))
            {
                return i;
            }
        }
        return -1;
    }
}

/// <summary>
/// Compact preset or multi-select pill chip row (used for Glass Opacity presets and Enabled Lyric Providers).
/// </summary>
public sealed class StudioChipBar<T> : WrapPanel
{
    private readonly List<(T Value, Border Pill, TextBlock Text)> _chips = new();
    private readonly IEqualityComparer<T> _comparer;
    private readonly bool _multiSelect;
    private readonly HashSet<T> _selectedSet;

    public StudioChipBar(
        IReadOnlyList<(string Label, T Value)> items,
        bool multiSelect = false,
        IEqualityComparer<T>? comparer = null)
    {
        _multiSelect = multiSelect;
        _comparer = comparer ?? EqualityComparer<T>.Default;
        _selectedSet = new HashSet<T>(_comparer);
        Orientation = WpfOrientation.Horizontal;

        foreach ((string label, T val) in items)
        {
            var tb = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = WinShunStudioTokens.SecondaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = WpfHorizontalAlignment.Center
            };

            var border = new Border
            {
                CornerRadius = new CornerRadius(13),
                Padding = new Thickness(11, 4, 11, 4),
                BorderThickness = new Thickness(1),
                Background = WinShunStudioTokens.PillTrackBrush,
                BorderBrush = WinShunStudioTokens.RowDividerBrush,
                Child = tb
            };

            var btn = new WpfButton
            {
                Content = border,
                Margin = new Thickness(0, 0, 6, 6),
                Cursor = WpfCursors.Hand,
                FocusVisualStyle = null,
                Template = StudioWidgets.CreateBareButtonTemplate()
            };

            T captured = val;
            btn.Click += (_, _) => OnChipClicked(captured);
            btn.MouseEnter += (_, _) =>
            {
                if (!_selectedSet.Contains(captured))
                {
                    border.Background = WinShunStudioTokens.PillActiveBrush;
                    tb.Foreground = WinShunStudioTokens.PrimaryTextBrush;
                }
            };
            btn.MouseLeave += (_, _) => RefreshChipVisuals();

            _chips.Add((val, border, tb));
            Children.Add(btn);
        }
    }

    public event Action<T>? UserPresetClicked;
    public event Action<IReadOnlyList<T>>? UserSelectionChanged;

    public void SetActiveSingle(T? activeValue)
    {
        _selectedSet.Clear();
        if (activeValue is not null)
        {
            _selectedSet.Add(activeValue);
        }
        RefreshChipVisuals();
    }

    public void SetSelectedMulti(IEnumerable<T> values)
    {
        _selectedSet.Clear();
        foreach (T v in values)
        {
            _selectedSet.Add(v);
        }
        RefreshChipVisuals();
    }

    private void OnChipClicked(T value)
    {
        if (!_multiSelect)
        {
            _selectedSet.Clear();
            _selectedSet.Add(value);
            RefreshChipVisuals();
            UserPresetClicked?.Invoke(value);
            return;
        }

        if (_selectedSet.Contains(value))
        {
            // Prevent turning off the very last enabled provider
            if (_selectedSet.Count <= 1)
            {
                return;
            }
            _selectedSet.Remove(value);
        }
        else
        {
            _selectedSet.Add(value);
        }

        RefreshChipVisuals();
        var ordered = _chips
            .Where(c => _selectedSet.Contains(c.Value))
            .Select(c => c.Value)
            .ToList();
        UserSelectionChanged?.Invoke(ordered);
    }

    private void RefreshChipVisuals()
    {
        foreach ((T val, Border border, TextBlock tb) in _chips)
        {
            bool active = _selectedSet.Contains(val);
            border.Background = active
                ? WinShunStudioTokens.AccentSubtleFillBrush
                : WinShunStudioTokens.PillTrackBrush;
            border.BorderBrush = active
                ? WinShunStudioTokens.AccentSubtleBorderBrush
                : WinShunStudioTokens.RowDividerBrush;
            tb.Foreground = active
                ? WinShunStudioTokens.AccentCyanBrush
                : WinShunStudioTokens.SecondaryTextBrush;
        }
    }
}
