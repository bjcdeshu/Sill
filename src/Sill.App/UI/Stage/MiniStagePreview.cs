#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Sill.App.UI.Controls;
using Sill.Contracts;

using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;

namespace Sill.App.UI.Stage;

/// <summary>
/// Interactive Top Live Mini-Stage Preview hero card at the top of the Appearance page.
/// Renders Top Bezel, Bottom Bezel, and Draggable Floating Pill in real time with live
/// karaoke sweep, glass opacity/blur optical clarity, center-snap guides, and hover-evade demo.
/// </summary>
public sealed class MiniStagePreview : Border, IDisposable
{
    private readonly MiniStageCanvasVisual _stageVisual;
    private readonly StudioBadge _dockBadge;
    private readonly StudioBadge _shapeBadge;
    private readonly StudioBadge _scaleBadge;
    private readonly StudioBadge _opacityBadge;
    private readonly TextBlock _floatingCoordText;
    private readonly TextBlock _contextHintText;
    private readonly WpfButton _demoEvadeButton = null!;

    private StagePreviewState _state;
    private bool _isActiveVisible = true;
    private bool _disposed;

    public MiniStagePreview(StagePreviewState initialState)
    {
        _state = initialState;

        Background = WinShunStudioTokens.CardSurfaceBrush;
        BorderBrush = WinShunStudioTokens.CardBorderBrush;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(WinShunStudioTokens.CardCornerRadiusDip);
        Padding = new Thickness(12);
        Margin = new Thickness(0, 0, 0, 12);
        SnapsToDevicePixels = true;

        var rootGrid = new Grid();
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(332) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: 332x192 dark monitor bezel housing 320x180 stage canvas
        var bezelBorder = new Border
        {
            Width = 332,
            Height = 192,
            Background = WinShunStudioTokens.StageBezelBrush,
            BorderBrush = WinShunStudioTokens.StageBezelBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(5)
        };

        _stageVisual = new MiniStageCanvasVisual(initialState);
        _stageVisual.FloatingPositionDragged += (nx, ny, committed) =>
        {
            UpdateFloatingReadout(nx, ny, _state.FloatingLocked, highlight: !committed);
            FloatingPositionChanged?.Invoke(nx, ny, committed);
        };
        _stageVisual.DemoFinished += () =>
        {
            StudioWidgets.SetButtonLabel(_demoEvadeButton, "演示悬停闪避");
            _demoEvadeButton.IsEnabled = _state.EvadeActive;
        };

        bezelBorder.Child = _stageVisual;
        Grid.SetColumn(bezelBorder, 0);
        rootGrid.Children.Add(bezelBorder);

        // Right: Live telemetry badges, coordinate readout, context hint & demo trigger
        var infoGrid = new Grid();
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerRow = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        headerRow.Children.Add(new TextBlock
        {
            Text = "桌面微缩实时舞台预览",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetRow(headerRow, 0);
        infoGrid.Children.Add(headerRow);

        var badgesWrap = new WrapPanel { Orientation = WpfOrientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        _dockBadge = new StudioBadge("", StudioBadgeKind.Accent) { Margin = new Thickness(0, 0, 6, 6) };
        _shapeBadge = new StudioBadge("", StudioBadgeKind.Neutral) { Margin = new Thickness(0, 0, 6, 6) };
        _scaleBadge = new StudioBadge("", StudioBadgeKind.Neutral) { Margin = new Thickness(0, 0, 6, 6) };
        _opacityBadge = new StudioBadge("", StudioBadgeKind.Neutral) { Margin = new Thickness(0, 0, 6, 6) };
        badgesWrap.Children.Add(_dockBadge);
        badgesWrap.Children.Add(_shapeBadge);
        badgesWrap.Children.Add(_scaleBadge);
        badgesWrap.Children.Add(_opacityBadge);
        Grid.SetRow(badgesWrap, 1);
        infoGrid.Children.Add(badgesWrap);

        _floatingCoordText = new TextBlock
        {
            FontSize = 12,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            Margin = new Thickness(0, 0, 0, 6)
        };
        Grid.SetRow(_floatingCoordText, 2);
        infoGrid.Children.Add(_floatingCoordText);

        _contextHintText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = WinShunStudioTokens.SecondaryTextBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetRow(_contextHintText, 3);
        infoGrid.Children.Add(_contextHintText);

        _demoEvadeButton = StudioWidgets.CreateButton(
            "演示悬停闪避",
            () =>
            {
                if (_stageVisual.TriggerDemoEvade())
                {
                    StudioWidgets.SetButtonLabel(_demoEvadeButton, "正在演示…");
                    _demoEvadeButton.IsEnabled = false;
                }
            },
            StudioButtonVariant.Secondary,
            compact: true);
        _demoEvadeButton.HorizontalAlignment = WpfHorizontalAlignment.Left;
        Grid.SetRow(_demoEvadeButton, 4);
        infoGrid.Children.Add(_demoEvadeButton);

        Grid.SetColumn(infoGrid, 2);
        rootGrid.Children.Add(infoGrid);

        Child = rootGrid;
        Apply(initialState, animate: false);
    }

    public event Action<double, double, bool>? FloatingPositionChanged;

    public bool IsDraggingPill => _stageVisual.IsDraggingPill;

    public void SetStageActive(bool active)
    {
        _isActiveVisible = active;
        _stageVisual.SetAnimationActive(active && !_disposed);
    }

    public void Apply(StagePreviewState next, bool animate)
    {
        _state = next;
        _stageVisual.ApplyState(next, animate && _isActiveVisible);

        string dockText = next.DockMode switch
        {
            IslandDockMode.Top => "上吸附",
            IslandDockMode.Floating => "自由灵动药丸",
            _ => "下吸附 · 默认"
        };
        _dockBadge.Update(dockText, StudioBadgeKind.Accent);

        string shapeText = next.DockMode == IslandDockMode.Floating
            ? "全胶囊 R=H/2"
            : (next.EffectiveShape == GlassShape.FlushBottomTab ? "齐边玻璃坞 A" : "微缝胶囊 B");
        _shapeBadge.Update(shapeText, StudioBadgeKind.Neutral);

        _scaleBadge.Update($"缩放 {next.ScalePercent}%", StudioBadgeKind.Neutral);
        string blurSuffix = next.GlassOpacityPercent >= 98
            ? "纯黑"
            : (next.GlassBlurEnabled ? "毛玻璃" : "无模糊");
        _opacityBadge.Update($"底色 {next.GlassOpacityPercent}% · {blurSuffix}", StudioBadgeKind.Neutral);

        if (next.DockMode == IslandDockMode.Floating)
        {
            _floatingCoordText.Visibility = Visibility.Visible;
            UpdateFloatingReadout(next.FloatingNormalizedX, next.FloatingNormalizedY, next.FloatingLocked, highlight: false);
        }
        else
        {
            _floatingCoordText.Visibility = Visibility.Collapsed;
        }

        bool sameEdgeTaskbar =
            (next.DockMode == IslandDockMode.Bottom && next.TaskbarEdge == StageTaskbarEdge.Bottom) ||
            (next.DockMode == IslandDockMode.Top && next.TaskbarEdge == StageTaskbarEdge.Top);

        if (next.DockMode == IslandDockMode.Floating)
        {
            _contextHintText.Foreground = WinShunStudioTokens.SecondaryTextBrush;
            _contextHintText.Text = next.FloatingLocked
                ? "位置已锁定：支持 0ms 跨进程鼠标直穿，移入左侧微缩药丸可实时预览雾化闪避。"
                : "位置未锁定：可直接在左侧微缩屏幕或真实桌面上拖动药丸定位；锁定后恢复鼠标穿透。";
        }
        else if (sameEdgeTaskbar)
        {
            _contextHintText.Foreground = WinShunStudioTokens.SecondaryTextBrush;
            _contextHintText.Text = "鼠标移入左侧微缩词岛即可实时体验「缩回边框 / 雾化渐隐」避让动效（当前停靠边与系统任务栏同侧）。";
        }
        else
        {
            _contextHintText.Foreground = WinShunStudioTokens.SecondaryTextBrush;
            _contextHintText.Text = "鼠标移入左侧微缩词岛即可实时预览避让动效；前景歌词、专辑封面与频谱始终保持 100% 锐利清晰。";
        }

        if (!_stageVisual.IsDemoPlaying)
        {
            _demoEvadeButton.IsEnabled = next.EvadeActive;
            StudioWidgets.AttachToolTip(
                _demoEvadeButton,
                next.EvadeActive
                    ? "在微缩舞台中播放一次悬停闪避与恢复动画"
                    : (next.DockMode == IslandDockMode.Floating && !next.FloatingLocked
                        ? "未锁定的自由药丸处于可拖拽态，锁定后可预览闪避"
                        : "请先在「快捷键与行为」页开启鼠标移入自动隐身避让"));
        }
    }

    private void UpdateFloatingReadout(double nx, double ny, bool locked, bool highlight)
    {
        string anchorDesc = MiniStageMath.DescribeHorizontalGrowthAnchor(nx);
        string lockLabel = locked ? "已锁定" : "可拖拽";
        _floatingCoordText.Foreground = highlight
            ? WinShunStudioTokens.AccentCyanBrush
            : WinShunStudioTokens.SecondaryTextBrush;
        _floatingCoordText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"坐标 X {nx * 100:0}% · Y {ny * 100:0}% ({anchorDesc} · {lockLabel})");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stageVisual.Dispose();
    }

    private sealed class MiniStageCanvasVisual : FrameworkElement, IDisposable
    {
        private static readonly SolidColorBrush FauxWindowFill = Freeze(WpfColor.FromArgb(0x0C, 0xFF, 0xFF, 0xFF));
        private static readonly WpfPen FauxWindowBorder = FreezePen(WpfColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF), 1.0);
        private static readonly SolidColorBrush FauxDotBrush = Freeze(WpfColor.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush TaskbarDotBrush = Freeze(WpfColor.FromArgb(0x45, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush CoverGradBrush = Freeze(WpfColor.FromRgb(0x38, 0x67, 0x8F));
        private static readonly SolidColorBrush CoverInnerBrush = Freeze(WpfColor.FromRgb(0x7D, 0xD3, 0xFC));
        private static readonly SolidColorBrush UnsungWordBrush = Freeze(WpfColor.FromArgb(0x75, 0xF2, 0xF2, 0xF5));
        private static readonly SolidColorBrush WordScrimBrush = Freeze(WpfColor.FromArgb(0x78, 0x05, 0x05, 0x08));
        private static readonly WpfPen GhostEvadeOutlinePen = CreateDashedPen(WpfColor.FromArgb(0x36, 0xFF, 0xFF, 0xFF), 1.0);
        private static readonly WpfPen UnlockedDashPen = CreateDashedPen(WpfColor.FromArgb(0x98, 0x7D, 0xD3, 0xFC), 1.0);
        private static readonly WpfPen SnapGuidePen = CreateDashedPen(WpfColor.FromArgb(0x66, 0x7D, 0xD3, 0xFC), 1.0);
        private static readonly SolidColorBrush SolidOpaqueIslandBrush = Freeze(WpfColor.FromRgb(0x10, 0x10, 0x14));
        private static readonly RadialGradientBrush FloatingShadowBrush = CreateFloatingShadow();

        private byte _cachedTintAlphaByte = 255;
        private SolidColorBrush? _cachedTintBrush;
        private byte _cachedRimAlphaByte = 0;
        private WpfPen? _cachedRimPen;

        private readonly DispatcherTimer _tickTimer;
        private StagePreviewState _state;

        // Smoothly interpolated visual properties
        private double _curX;
        private double _curY;
        private double _curW;
        private double _curH;
        private double _curTopR;
        private double _curBottomR;

        // Evade state
        private bool _pointerEvading;
        private bool _demoPlaying;
        private double _evadeProgress; // 0 = visible, 1 = hidden
        private long _demoStartQpc;
        private long _pointerLeftAtQpc;

        // Drag state
        private bool _isDragging;
        private WpfPoint _dragGrabOffset;
        private bool _snapGuideX;
        private bool _snapGuideY;
        private long _lastDragEmitQpc;
        private long _lastTickQpc;
        private double _sweepPhase;

        public MiniStageCanvasVisual(StagePreviewState initial)
        {
            _state = initial;
            Width = MiniStageMath.ScreenWidthDip;
            Height = MiniStageMath.ScreenHeightDip;
            ClipToBounds = true;
            SnapsToDevicePixels = true;

            ComputeTargetIslandMetrics(initial, out _curX, out _curY, out _curW, out _curH, out _curTopR, out _curBottomR);

            _lastTickQpc = Stopwatch.GetTimestamp();
            _tickTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(33), // ~30fps smooth lightweight preview loop
                DispatcherPriority.Render,
                OnTick,
                Dispatcher);
            _tickTimer.Start();
        }

        public event Action<double, double, bool>? FloatingPositionDragged;
        public event Action? DemoFinished;

        public bool IsDraggingPill => _isDragging;
        public bool IsDemoPlaying => _demoPlaying;

        public void SetAnimationActive(bool active)
        {
            if (active)
            {
                _lastTickQpc = Stopwatch.GetTimestamp();
                if (!_tickTimer.IsEnabled) _tickTimer.Start();
            }
            else
            {
                _tickTimer.Stop();
            }
        }

        public void ApplyState(StagePreviewState next, bool animate)
        {
            IslandDockMode prevDockMode = _state.DockMode;
            bool dockFlipped = prevDockMode != next.DockMode;
            _state = next;

            if (!animate || _isDragging)
            {
                if (!_isDragging)
                {
                    ComputeTargetIslandMetrics(next, out _curX, out _curY, out _curW, out _curH, out _curTopR, out _curBottomR);
                }
                InvalidateVisual();
                return;
            }

            if (dockFlipped && next.DockMode != IslandDockMode.Floating && prevDockMode != IslandDockMode.Floating)
            {
                // Snap X cleanly when switching between Top and Bottom bezels
                ComputeTargetIslandMetrics(next, out double tx, out _, out _, out _, out _, out _);
                _curX = tx;
            }

            if (!_tickTimer.IsEnabled)
            {
                _lastTickQpc = Stopwatch.GetTimestamp();
                _tickTimer.Start();
            }
            InvalidateVisual();
        }

        public bool TriggerDemoEvade()
        {
            if (!_state.EvadeActive || _isDragging)
            {
                return false;
            }

            _demoPlaying = true;
            _demoStartQpc = Stopwatch.GetTimestamp();
            if (!_tickTimer.IsEnabled)
            {
                _lastTickQpc = _demoStartQpc;
                _tickTimer.Start();
            }
            return true;
        }

        private void OnTick(object? sender, EventArgs e)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = Math.Clamp((now - _lastTickQpc) / (double)Stopwatch.Frequency, 0.001, 0.1);
            _lastTickQpc = now;

            if (_state.KaraokeEnabled)
            {
                _sweepPhase = (_sweepPhase + dt / 3.4) % 1.0;
            }
            else
            {
                _sweepPhase = 1.0;
            }

            if (!_isDragging)
            {
                ComputeTargetIslandMetrics(_state, out double tx, out double ty, out double tw, out double th, out double tTopR, out double tBotR);
                double k = 1.0 - Math.Exp(-14.0 * dt);
                _curX += (tx - _curX) * k;
                _curY += (ty - _curY) * k;
                _curW += (tw - _curW) * k;
                _curH += (th - _curH) * k;
                _curTopR += (tTopR - _curTopR) * k;
                _curBottomR += (tBotR - _curBottomR) * k;
            }

            // Step evade animation
            double targetEvade = 0.0;
            if (_demoPlaying)
            {
                double elapsedMs = (now - _demoStartQpc) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs < 950.0)
                {
                    targetEvade = 1.0;
                }
                else if (elapsedMs < 1350.0)
                {
                    targetEvade = 0.0;
                }
                else
                {
                    _demoPlaying = false;
                    targetEvade = 0.0;
                    DemoFinished?.Invoke();
                }
            }
            else if (_state.EvadeActive)
            {
                if (_pointerEvading)
                {
                    targetEvade = 1.0;
                }
                else if (_pointerLeftAtQpc > 0)
                {
                    double sinceLeftMs = (now - _pointerLeftAtQpc) * 1000.0 / Stopwatch.Frequency;
                    targetEvade = sinceLeftMs < _state.HoverRestoreDelayMs ? 1.0 : 0.0;
                }
            }

            double evadeRate = targetEvade > _evadeProgress ? 16.0 : 12.0;
            _evadeProgress += (targetEvade - _evadeProgress) * (1.0 - Math.Exp(-evadeRate * dt));
            if (Math.Abs(_evadeProgress - targetEvade) < 0.004)
            {
                _evadeProgress = targetEvade;
            }

            InvalidateVisual();
        }

        protected override void OnMouseMove(WpfMouseEventArgs e)
        {
            base.OnMouseMove(e);
            WpfPoint pt = e.GetPosition(this);

            if (_isDragging)
            {
                double nextX = Math.Clamp(pt.X - _dragGrabOffset.X, MiniStageMath.SafeMarginDip, MiniStageMath.ScreenWidthDip - _curW - MiniStageMath.SafeMarginDip);
                double nextY = Math.Clamp(pt.Y - _dragGrabOffset.Y, MiniStageMath.SafeMarginDip, MiniStageMath.ScreenHeightDip - _curH - MiniStageMath.SafeMarginDip);

                double centerStageX = (MiniStageMath.ScreenWidthDip - _curW) * 0.5;
                double centerStageY = (MiniStageMath.ScreenHeightDip - _curH) * 0.5;
                bool bypassSnap = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                _snapGuideX = !bypassSnap && Math.Abs(nextX - centerStageX) <= 5.0;
                _snapGuideY = !bypassSnap && Math.Abs(nextY - centerStageY) <= 4.5;
                if (_snapGuideX) nextX = centerStageX;
                if (_snapGuideY) nextY = centerStageY;

                (double nx, double ny) = MiniStageMath.ToNormalized(nextX, nextY, _curW, _curH);
                if (_snapGuideX) nx = 0.5;
                (_curX, _curY) = MiniStageMath.ToStage(nx, ny, _curW, _curH);
                InvalidateVisual();

                long now = Stopwatch.GetTimestamp();
                if ((now - _lastDragEmitQpc) * 1000.0 / Stopwatch.Frequency >= 90.0)
                {
                    _lastDragEmitQpc = now;
                    FloatingPositionDragged?.Invoke(nx, ny, false);
                }
                return;
            }

            Rect islandBounds = new(_curX, _curY, _curW, _curH);
            Rect hitZone = Rect.Inflate(islandBounds, 5.0, 5.0);

            if (_state.DockMode == IslandDockMode.Floating && !_state.FloatingLocked)
            {
                Cursor = islandBounds.Contains(pt) ? WpfCursors.SizeAll : WpfCursors.Arrow;
                _pointerEvading = false;
                return;
            }

            Cursor = WpfCursors.Arrow;
            if (_state.EvadeActive && !_demoPlaying)
            {
                Rect keepOut = Rect.Inflate(islandBounds, 12.0, 8.0);
                if (!_pointerEvading && hitZone.Contains(pt))
                {
                    _pointerEvading = true;
                    _pointerLeftAtQpc = 0;
                }
                else if (_pointerEvading && !keepOut.Contains(pt))
                {
                    _pointerEvading = false;
                    _pointerLeftAtQpc = Stopwatch.GetTimestamp();
                }
            }
        }

        protected override void OnMouseLeave(WpfMouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_pointerEvading)
            {
                _pointerEvading = false;
                _pointerLeftAtQpc = Stopwatch.GetTimestamp();
            }
            if (!_isDragging)
            {
                Cursor = WpfCursors.Arrow;
            }
        }

        protected override void OnMouseLeftButtonDown(WpfMouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (_state.DockMode != IslandDockMode.Floating || _state.FloatingLocked)
            {
                return;
            }

            WpfPoint pt = e.GetPosition(this);
            Rect islandBounds = new(_curX, _curY, _curW, _curH);
            if (!Rect.Inflate(islandBounds, 4.0, 4.0).Contains(pt))
            {
                return;
            }

            _isDragging = true;
            _dragGrabOffset = new WpfPoint(pt.X - _curX, pt.Y - _curY);
            _lastDragEmitQpc = Stopwatch.GetTimestamp();
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(WpfMouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!_isDragging)
            {
                return;
            }

            FinishDrag();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(WpfMouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (_isDragging)
            {
                FinishDrag();
            }
        }

        private void FinishDrag()
        {
            _isDragging = false;
            _snapGuideX = false;
            _snapGuideY = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
            (double nx, double ny) = MiniStageMath.ToNormalized(_curX, _curY, _curW, _curH);
            _state = _state with { FloatingNormalizedX = nx, FloatingNormalizedY = ny };
            InvalidateVisual();
            FloatingPositionDragged?.Invoke(nx, ny, true);
        }

        private static void ComputeTargetIslandMetrics(
            StagePreviewState st,
            out double x,
            out double y,
            out double w,
            out double h,
            out double topR,
            out double bottomR)
        {
            double u = st.ScalePercent / 100.0;
            h = (st.TwoLines ? 23.0 : 16.8) * u;

            double padX = 4.6 * u;
            double coverSlot = st.ShowCoverArt ? (st.TwoLines ? 11.4 : 9.8) * u + 3.4 * u : 0.0;
            double specSlot = st.ShowSpectrum ? 3.4 * u + 11.8 * u : 0.0;
            double lyricW = (st.ShowTrackInfoOnly ? 74.0 : 112.0) * u;

            double rawW = padX * 2.0 + coverSlot + lyricW + specSlot;
            double maxStageW = Math.Min(st.MaxIslandWidthDip * 0.40, 304.0);
            w = Math.Clamp(rawW, 56.0, maxStageW);

            if (st.DockMode == IslandDockMode.Floating)
            {
                (x, y) = MiniStageMath.ToStage(st.FloatingNormalizedX, st.FloatingNormalizedY, w, h);
                topR = h * 0.5;
                bottomR = h * 0.5;
                return;
            }

            x = (MiniStageMath.ScreenWidthDip - w) * 0.5;
            if (st.DockMode == IslandDockMode.Top)
            {
                if (st.EffectiveShape == GlassShape.FlushBottomTab)
                {
                    y = 0.0;
                    topR = 0.0;
                    bottomR = 6.2 * u;
                }
                else
                {
                    y = 2.0;
                    topR = h * 0.5;
                    bottomR = h * 0.5;
                }
            }
            else
            {
                if (st.EffectiveShape == GlassShape.FlushBottomTab)
                {
                    y = MiniStageMath.ScreenHeightDip - h;
                    topR = 6.2 * u;
                    bottomR = 0.0;
                }
                else
                {
                    y = MiniStageMath.ScreenHeightDip - h - 2.0;
                    topR = h * 0.5;
                    bottomR = h * 0.5;
                }
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            Rect screenRect = new(0, 0, MiniStageMath.ScreenWidthDip, MiniStageMath.ScreenHeightDip);
            var screenClip = new RectangleGeometry(screenRect, 5.0, 5.0);
            screenClip.Freeze();

            dc.PushClip(screenClip);
            try
            {
                // 1. Ambient aurora wallpaper
                dc.DrawRectangle(WinShunStudioTokens.StageWallpaperBrush, null, screenRect);
                dc.DrawEllipse(WinShunStudioTokens.StageGlowCyanBrush, null, new WpfPoint(85, 55), 115, 85);
                dc.DrawEllipse(WinShunStudioTokens.StageGlowVioletBrush, null, new WpfPoint(245, 130), 120, 88);

                // 2. Stylized desktop windows
                DrawFauxDesktopWindow(dc, new Rect(22, 24, 130, 82));
                DrawFauxDesktopWindow(dc, new Rect(174, 50, 114, 70));

                // 3. Taskbar cue on detected edge
                DrawTaskbarCue(dc);

                // 4. Center snap guides while dragging unlocked floating pill
                if (_isDragging)
                {
                    if (_snapGuideX)
                    {
                        dc.DrawLine(SnapGuidePen, new WpfPoint(160, 0), new WpfPoint(160, 180));
                    }
                    if (_snapGuideY)
                    {
                        dc.DrawLine(SnapGuidePen, new WpfPoint(0, 90), new WpfPoint(320, 90));
                    }
                }

                // 5. Preview ghost outline at rest position while evaded
                Rect restRect = new(_curX, _curY, _curW, _curH);
                if (_evadeProgress > 0.15)
                {
                    StreamGeometry ghostGeom = StudioRender.CreateTopOrBottomTabGeometry(restRect, _curTopR, _curBottomR);
                    dc.DrawGeometry(null, GhostEvadeOutlinePen, ghostGeom);
                }

                // 6. Compute animated evade transform (SlideIntoBezel vs OpticalDissolve)
                double drawY = _curY;
                double islandOpacity = 1.0;
                if (_evadeProgress > 0.001)
                {
                    if (_state.EffectiveVanish == VanishStyle.SlideIntoBezel && _state.DockMode != IslandDockMode.Floating)
                    {
                        double dir = _state.DockMode == IslandDockMode.Top ? -1.0 : 1.0;
                        drawY += dir * (_curH + 3.0) * _evadeProgress;
                        islandOpacity = Math.Max(0.0, 1.0 - 0.85 * _evadeProgress);
                    }
                    else
                    {
                        islandOpacity = Math.Max(0.0, 1.0 - _evadeProgress);
                    }
                }

                if (islandOpacity > 0.01)
                {
                    dc.PushOpacity(islandOpacity);
                    DrawMiniatureIsland(dc, new Rect(_curX, drawY, _curW, _curH));
                    dc.Pop();
                }
            }
            finally
            {
                dc.Pop();
            }
        }

        private void DrawMiniatureIsland(DrawingContext dc, Rect rect)
        {
            double u = _state.ScalePercent / 100.0;
            StreamGeometry geom = StudioRender.CreateTopOrBottomTabGeometry(rect, _curTopR, _curBottomR);

            // Floating drop shadow
            if (_state.DockMode == IslandDockMode.Floating)
            {
                dc.DrawEllipse(
                    FloatingShadowBrush,
                    null,
                    new WpfPoint(rect.Left + rect.Width * 0.5, rect.Top + rect.Height * 0.5 + 3.0),
                    rect.Width * 0.52,
                    rect.Height * 0.65);
            }

            // 1px Bezel reflection line for docked MicroGapPill
            if (_state.DockMode != IslandDockMode.Floating &&
                _state.EffectiveShape == GlassShape.MicroGapPill &&
                _state.BezelReflectionLine)
            {
                double lineY = _state.DockMode == IslandDockMode.Top ? 0.5 : MiniStageMath.ScreenHeightDip - 0.5;
                double lineW = rect.Width * 0.62;
                double lineX = rect.Left + (rect.Width - lineW) * 0.5;
                dc.DrawLine(
                    new WpfPen(WinShunStudioTokens.AccentSubtleBorderBrush, 1.0),
                    new WpfPoint(lineX, lineY),
                    new WpfPoint(lineX + lineW, lineY));
            }

            // Glass backdrop blur frost + tint alpha (#61 optical clarity rule: ONLY surface changes!)
            double tintAlpha = Math.Clamp(_state.GlassOpacityPercent / 100.0, 0.0, 1.0);
            if (tintAlpha >= 0.98)
            {
                dc.DrawGeometry(SolidOpaqueIslandBrush, null, geom);
            }
            else
            {
                if (_state.GlassBlurEnabled)
                {
                    dc.DrawGeometry(WinShunStudioTokens.StageFrostBrush, null, geom);
                }

                if (tintAlpha > 0.005)
                {
                    byte a = (byte)Math.Clamp((int)Math.Round(tintAlpha * 255.0), 0, 255);
                    if (_cachedTintBrush is null || _cachedTintAlphaByte != a)
                    {
                        _cachedTintAlphaByte = a;
                        _cachedTintBrush = Freeze(WpfColor.FromArgb(a, 0x16, 0x16, 0x1A));
                    }
                    dc.DrawGeometry(_cachedTintBrush, null, geom);
                }
            }

            // Crisp hairline rim (scaled gracefully with glass presence)
            byte rimAlpha = (byte)Math.Clamp((int)Math.Round(26 + tintAlpha * 24 + (_state.GlassBlurEnabled ? 18 : 0)), 22, 72);
            if (_cachedRimPen is null || _cachedRimAlphaByte != rimAlpha)
            {
                _cachedRimAlphaByte = rimAlpha;
                _cachedRimPen = FreezePen(WpfColor.FromArgb(rimAlpha, 0xFF, 0xFF, 0xFF), 1.0);
            }
            dc.DrawGeometry(null, _cachedRimPen, geom);

            // Unlocked draggable cue vs Locked badge in Floating mode
            if (_state.DockMode == IslandDockMode.Floating)
            {
                if (!_state.FloatingLocked)
                {
                    Rect halo = Rect.Inflate(rect, 2.5, 2.5);
                    dc.DrawRoundedRectangle(null, UnlockedDashPen, halo, halo.Height * 0.5, halo.Height * 0.5);
                }
                else
                {
                    WpfPoint badgeCenter = new(rect.Right - 2.0, rect.Top + 2.0);
                    dc.DrawEllipse(WinShunStudioTokens.StageBezelBrush, WinShunStudioTokens.PillActiveBorderPen, badgeCenter, 5.5, 5.5);
                    dc.DrawEllipse(WinShunStudioTokens.AccentCyanBrush, null, badgeCenter, 2.0, 2.0);
                }
            }

            // Foreground content ALWAYS stays 100% opaque & crisp (#61 golden rule!)
            dc.PushClip(geom);
            try
            {
                double curLeft = rect.Left + 4.6 * u;
                double curRight = rect.Right - 4.6 * u;

                // Left album cover squircle
                if (_state.ShowCoverArt)
                {
                    double cov = (_state.TwoLines ? 11.4 : 9.8) * u;
                    Rect covRect = new(curLeft, rect.Top + (rect.Height - cov) * 0.5, cov, cov);
                    dc.DrawRoundedRectangle(CoverGradBrush, null, covRect, 2.2 * u, 2.2 * u);
                    dc.DrawEllipse(CoverInnerBrush, null, new WpfPoint(covRect.Left + cov * 0.5, covRect.Top + cov * 0.5), cov * 0.22, cov * 0.22);
                    curLeft += cov + 3.4 * u;
                }

                // Right 5-bar symmetric spectrum
                if (_state.ShowSpectrum)
                {
                    double barW = 1.45 * u;
                    double gap = 1.2 * u;
                    double totalSpecW = 5 * barW + 4 * gap;
                    double specStart = curRight - totalSpecW;
                    ReadOnlySpan<double> heights = stackalloc double[] { 3.2, 6.4, 4.6, 7.2, 3.8 };
                    System.Windows.Media.Brush specBrush = _state.SpectrumAccent == AccentMode.NeutralGlass
                        ? WinShunStudioTokens.PrimaryTextBrush
                        : WinShunStudioTokens.AccentCyanBrush;

                    for (int i = 0; i < 5; i++)
                    {
                        double pulse = _state.KaraokeEnabled
                            ? 0.78 + 0.28 * Math.Sin(_sweepPhase * Math.PI * 4.0 + i * 0.9)
                            : 1.0;
                        double bh = Math.Max(2.0, heights[i] * u * pulse);
                        double bx = specStart + i * (barW + gap);
                        double by = rect.Top + (rect.Height - bh) * 0.5;
                        dc.DrawRoundedRectangle(specBrush, null, new Rect(bx, by, barW, bh), barW * 0.5, barW * 0.5);
                    }
                    curRight = specStart - 3.4 * u;
                }

                // Center lyric word bars (+ dark glyph scrim so 0% clear mode remains readable!)
                double availW = Math.Max(8.0, curRight - curLeft);
                double primaryH = 3.4 * u;
                double primaryY = _state.TwoLines
                    ? rect.Top + rect.Height * 0.34 - primaryH * 0.5
                    : rect.Top + (rect.Height - primaryH) * 0.5;

                ReadOnlySpan<double> words = _state.ShowTrackInfoOnly
                    ? stackalloc double[] { 36.0, 24.0 }
                    : stackalloc double[] { 16.0, 23.0, 14.0, 25.0, 18.0 };

                double wx = curLeft;
                double totalWordsW = 0;
                for (int i = 0; i < words.Length; i++)
                {
                    totalWordsW += words[i] * u + (i > 0 ? 3.2 * u : 0);
                }
                if (totalWordsW < availW)
                {
                    wx += (availW - totalWordsW) * 0.5;
                }

                int activeIdx = _state.KaraokeEnabled
                    ? Math.Clamp((int)(_sweepPhase * words.Length), 0, words.Length - 1)
                    : words.Length;

                for (int i = 0; i < words.Length; i++)
                {
                    double ww = words[i] * u;
                    if (wx + ww > curRight + 2.0) break;

                    bool sung = !_state.KaraokeEnabled || i <= activeIdx;
                    double floatOffset = (_state.KaraokeEnabled && _state.KaraokeFloat && i == activeIdx)
                        ? -0.75 * u
                        : 0.0;

                    Rect wordRect = new(wx, primaryY + floatOffset, ww, primaryH);
                    Rect scrimRect = Rect.Inflate(wordRect, 0.8, 0.8);
                    dc.DrawRoundedRectangle(WordScrimBrush, null, scrimRect, primaryH * 0.6, primaryH * 0.6);
                    dc.DrawRoundedRectangle(
                        sung ? WinShunStudioTokens.PrimaryTextBrush : UnsungWordBrush,
                        null,
                        wordRect,
                        primaryH * 0.5,
                        primaryH * 0.5);

                    wx += ww + 3.2 * u;
                }

                if (_state.TwoLines)
                {
                    double secH = 2.4 * u;
                    double secY = rect.Top + rect.Height * 0.68 - secH * 0.5;
                    double secW = Math.Min(availW * 0.68, 68.0 * u);
                    double secX = curLeft + (availW - secW) * 0.5;
                    Rect secRect = new(secX, secY, secW, secH);
                    dc.DrawRoundedRectangle(WordScrimBrush, null, Rect.Inflate(secRect, 0.6, 0.6), secH * 0.6, secH * 0.6);
                    dc.DrawRoundedRectangle(UnsungWordBrush, null, secRect, secH * 0.5, secH * 0.5);
                }
            }
            finally
            {
                dc.Pop();
            }
        }

        private static void DrawFauxDesktopWindow(DrawingContext dc, Rect r)
        {
            dc.DrawRoundedRectangle(FauxWindowFill, FauxWindowBorder, r, 5.0, 5.0);
            for (int i = 0; i < 3; i++)
            {
                dc.DrawEllipse(FauxDotBrush, null, new WpfPoint(r.Left + 9 + i * 6.5, r.Top + 8), 1.6, 1.6);
            }
        }

        private void DrawTaskbarCue(DrawingContext dc)
        {
            double t = _state.TaskbarThicknessDip;
            if (_state.TaskbarEdge == StageTaskbarEdge.None || t <= 0.5)
            {
                return;
            }

            Rect tbRect = _state.TaskbarEdge switch
            {
                StageTaskbarEdge.Top => new Rect(0, 0, MiniStageMath.ScreenWidthDip, t),
                StageTaskbarEdge.Left => new Rect(0, 0, t, MiniStageMath.ScreenHeightDip),
                StageTaskbarEdge.Right => new Rect(MiniStageMath.ScreenWidthDip - t, 0, t, MiniStageMath.ScreenHeightDip),
                _ => new Rect(0, MiniStageMath.ScreenHeightDip - t, MiniStageMath.ScreenWidthDip, t)
            };
            dc.DrawRectangle(WinShunStudioTokens.StageTaskbarBrush, null, tbRect);

            if (_state.TaskbarEdge is StageTaskbarEdge.Bottom or StageTaskbarEdge.Top)
            {
                double cy = tbRect.Top + tbRect.Height * 0.5;
                for (int i = -2; i <= 2; i++)
                {
                    dc.DrawRoundedRectangle(TaskbarDotBrush, null, new Rect(160 + i * 7.5 - 1.75, cy - 1.75, 3.5, 3.5), 1.0, 1.0);
                }
            }
        }

        private static SolidColorBrush Freeze(WpfColor c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static WpfPen FreezePen(WpfColor c, double w)
        {
            var p = new WpfPen(Freeze(c), w);
            p.Freeze();
            return p;
        }

        private static WpfPen CreateDashedPen(WpfColor c, double w)
        {
            var p = new WpfPen(Freeze(c), w)
            {
                DashStyle = new DashStyle(new double[] { 3.0, 3.0 }, 0)
            };
            p.Freeze();
            return p;
        }

        private static RadialGradientBrush CreateFloatingShadow()
        {
            var b = new RadialGradientBrush
            {
                Center = new WpfPoint(0.5, 0.5),
                GradientOrigin = new WpfPoint(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(90, 0, 0, 0), 0.0));
            b.GradientStops.Add(new GradientStop(WpfColor.FromArgb(0, 0, 0, 0), 1.0));
            b.Freeze();
            return b;
        }

        public void Dispose() => _tickTimer.Stop();
    }
}
