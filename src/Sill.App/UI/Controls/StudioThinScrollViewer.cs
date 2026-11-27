#nullable enable
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace Sill.App.UI.Controls;

/// <summary>
/// Custom zero-plastic thin overlay ScrollViewer (eliminates default Win95 gray ScrollBars
/// and renders a sleek 3px->6px auto-fading draggable dark thumb + 1px top scroll divider).
/// </summary>
public sealed class StudioThinScrollViewer : Grid
{
    private readonly ScrollViewer _viewer;
    private readonly Border _topScrollDivider;
    private readonly ThumbOverlay _thumbOverlay;

    public StudioThinScrollViewer(Thickness contentPadding)
    {
        _viewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Focusable = false,
            Padding = contentPadding,
            Template = CreateBareScrollViewerTemplate()
        };

        _topScrollDivider = new Border
        {
            Height = 1,
            Background = WinShunStudioTokens.CardBorderBrush,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        _thumbOverlay = new ThumbOverlay(_viewer)
        {
            Width = 12,
            HorizontalAlignment = WpfHorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _viewer.ScrollChanged += OnViewerScrollChanged;

        Children.Add(_viewer);
        Children.Add(_topScrollDivider);
        Children.Add(_thumbOverlay);
    }

    public object? Content
    {
        get => _viewer.Content;
        set => _viewer.Content = value;
    }

    public void ScrollToTop() => _viewer.ScrollToVerticalOffset(0);

    private void OnViewerScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _topScrollDivider.Visibility = _viewer.VerticalOffset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        _thumbOverlay.NotifyScrollChanged(e.VerticalChange != 0);
    }

    private static ControlTemplate CreateBareScrollViewerTemplate()
    {
        var template = new ControlTemplate(typeof(ScrollViewer));
        var presenter = new FrameworkElementFactory(typeof(ScrollContentPresenter), "PART_ScrollContentPresenter");
        presenter.SetValue(MarginProperty, new TemplateBindingExtension(System.Windows.Controls.Control.PaddingProperty));
        presenter.SetValue(ScrollContentPresenter.CanContentScrollProperty, new TemplateBindingExtension(ScrollViewer.CanContentScrollProperty));
        template.VisualTree = presenter;
        return template;
    }

    private sealed class ThumbOverlay : FrameworkElement
    {
        private static readonly DependencyProperty FadeOpacityProperty =
            DependencyProperty.Register(
                nameof(FadeOpacity),
                typeof(double),
                typeof(ThumbOverlay),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        private readonly ScrollViewer _viewer;
        private readonly DispatcherTimer _fadeTimer;
        private bool _isHovered;
        private bool _isDragging;
        private double _dragGrabOffsetDip;

        public ThumbOverlay(ScrollViewer viewer)
        {
            _viewer = viewer;
            Cursor = WpfCursors.Arrow;
            SnapsToDevicePixels = true;

            _fadeTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(1200),
                DispatcherPriority.Background,
                (_, _) =>
                {
                    _fadeTimer?.Stop();
                    if (!_isHovered && !_isDragging)
                    {
                        StudioRender.Animate(this, FadeOpacityProperty, 0.0, durationMs: 220);
                    }
                },
                Dispatcher);
        }

        private double FadeOpacity => (double)GetValue(FadeOpacityProperty);

        public void NotifyScrollChanged(bool scrolled)
        {
            InvalidateVisual();
            if (_viewer.ExtentHeight <= _viewer.ViewportHeight + 0.5)
            {
                StudioRender.SetDirect(this, FadeOpacityProperty, 0.0);
                return;
            }

            if (scrolled)
            {
                StudioRender.SetDirect(this, FadeOpacityProperty, 1.0);
                _fadeTimer.Stop();
                _fadeTimer.Start();
            }
        }

        protected override void OnMouseEnter(WpfMouseEventArgs e)
        {
            base.OnMouseEnter(e);
            _isHovered = true;
            if (_viewer.ExtentHeight > _viewer.ViewportHeight + 0.5)
            {
                _fadeTimer.Stop();
                StudioRender.Animate(this, FadeOpacityProperty, 1.0, StudioRender.DurFastMs);
            }
            InvalidateVisual();
        }

        protected override void OnMouseLeave(WpfMouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _isHovered = false;
            if (!_isDragging && _viewer.ExtentHeight > _viewer.ViewportHeight + 0.5)
            {
                _fadeTimer.Stop();
                _fadeTimer.Start();
            }
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(WpfMouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (!TryComputeThumbMetrics(out double trackLen, out double thumbTop, out double thumbLen))
            {
                return;
            }

            double y = e.GetPosition(this).Y;
            if (y >= thumbTop && y <= thumbTop + thumbLen)
            {
                _isDragging = true;
                _dragGrabOffsetDip = y - thumbTop;
                CaptureMouse();
                InvalidateVisual();
            }
            else if (y < thumbTop)
            {
                _viewer.ScrollToVerticalOffset(Math.Max(0, _viewer.VerticalOffset - _viewer.ViewportHeight * 0.85));
            }
            else
            {
                _viewer.ScrollToVerticalOffset(_viewer.VerticalOffset + _viewer.ViewportHeight * 0.85);
            }
            e.Handled = true;
        }

        protected override void OnMouseMove(WpfMouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_isDragging || !TryComputeThumbMetrics(out double trackLen, out _, out double thumbLen))
            {
                return;
            }

            double travel = Math.Max(1.0, trackLen - thumbLen);
            double nextTop = Math.Clamp(e.GetPosition(this).Y - _dragGrabOffsetDip - 4.0, 0.0, travel);
            double ratio = nextTop / travel;
            double maxScroll = Math.Max(0.0, _viewer.ExtentHeight - _viewer.ViewportHeight);
            _viewer.ScrollToVerticalOffset(ratio * maxScroll);
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(WpfMouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (_isDragging)
            {
                _isDragging = false;
                if (IsMouseCaptured)
                {
                    ReleaseMouseCapture();
                }
                if (!_isHovered)
                {
                    _fadeTimer.Stop();
                    _fadeTimer.Start();
                }
                InvalidateVisual();
                e.Handled = true;
            }
        }

        protected override void OnLostMouseCapture(WpfMouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            _isDragging = false;
            InvalidateVisual();
        }

        private bool TryComputeThumbMetrics(out double trackLen, out double thumbTop, out double thumbLen)
        {
            trackLen = Math.Max(0.0, ActualHeight - 8.0);
            thumbTop = 4.0;
            thumbLen = 0.0;

            double extent = _viewer.ExtentHeight;
            double viewport = _viewer.ViewportHeight;
            if (trackLen <= 8.0 || extent <= viewport + 0.5 || extent <= 0)
            {
                return false;
            }

            thumbLen = Math.Clamp(viewport / extent * trackLen, 28.0, trackLen);
            double maxOffset = Math.Max(1.0, extent - viewport);
            double t = Math.Clamp(_viewer.VerticalOffset / maxOffset, 0.0, 1.0);
            thumbTop = 4.0 + t * (trackLen - thumbLen);
            return true;
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (!TryComputeThumbMetrics(out _, out double thumbTop, out double thumbLen))
            {
                return;
            }

            // Transparent gutter for hover/click capture
            dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

            double op = _isDragging || _isHovered ? 1.0 : FadeOpacity;
            if (op <= 0.01)
            {
                return;
            }

            double thumbW = _isDragging || _isHovered ? 6.0 : 3.5;
            double left = ActualWidth - 3.0 - thumbW;
            var fill = _isDragging
                ? WinShunStudioTokens.ScrollThumbDragBrush
                : (_isHovered ? WinShunStudioTokens.ScrollThumbHoverBrush : WinShunStudioTokens.ScrollThumbBrush);

            dc.PushOpacity(op);
            dc.DrawRoundedRectangle(fill, null, new Rect(left, thumbTop, thumbW, thumbLen), thumbW * 0.5, thumbW * 0.5);
            dc.Pop();
        }
    }
}
