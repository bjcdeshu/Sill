#nullable enable
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfControl = System.Windows.Controls.Control;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfToolTip = System.Windows.Controls.ToolTip;

namespace Sill.App.UI.Controls;

public enum StudioButtonVariant
{
    Secondary = 0,
    Primary = 1,
    Ghost = 2,
    DangerGhost = 3
}

public enum StudioBadgeKind
{
    Neutral = 0,
    Accent = 1,
    Success = 2,
    Warning = 3,
    Danger = 4
}

/// <summary>
/// Zero-plastic Studio building blocks: Buttons (with optional 2-step confirmation),
/// TextFields (no default white right-click menu or scrollbars), Dropdown Popups,
/// Badges, InfoBars, ToolTips, SettingRows, and SectionCards.
/// </summary>
public static class StudioWidgets
{
    public static ControlTemplate CreateBareButtonTemplate()
    {
        var template = new ControlTemplate(typeof(WpfButton));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, WpfHorizontalAlignment.Stretch);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        template.VisualTree = presenter;
        return template;
    }

    public static WpfToolTip CreateDarkToolTip(string text)
    {
        var template = new ControlTemplate(typeof(WpfToolTip));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, WinShunStudioTokens.PopupSurfaceBrush);
        border.SetValue(Border.BorderBrushProperty, WinShunStudioTokens.PopupBorderBrush);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.PaddingProperty, new Thickness(8, 5, 8, 5));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        border.AppendChild(presenter);
        template.VisualTree = border;

        var tip = new WpfToolTip
        {
            Template = template,
            Content = new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = WinShunStudioTokens.PrimaryTextBrush,
                FontFamily = WinShunStudioTokens.UiFont
            }
        };
        return tip;
    }

    public static void AttachToolTip(FrameworkElement element, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            element.ToolTip = null;
            return;
        }
        ToolTipService.SetInitialShowDelay(element, 450);
        element.ToolTip = CreateDarkToolTip(text);
    }

    public static WpfButton CreateButton(
        string text,
        Action onClick,
        StudioButtonVariant variant = StudioButtonVariant.Secondary,
        Geometry? leadingIcon = null,
        bool compact = false,
        string? twoStepConfirmText = null)
    {
        var labelBlock = new TextBlock
        {
            Text = text,
            FontSize = compact ? 11.5 : 12.5,
            FontWeight = variant == StudioButtonVariant.Primary ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        Path? iconPath = null;
        if (leadingIcon is not null)
        {
            iconPath = StudioIcons.CreateIconPath(
                leadingIcon,
                variant == StudioButtonVariant.Primary ? WinShunStudioTokens.OnAccentTextBrush : WinShunStudioTokens.PrimaryTextBrush,
                boxSize: 15,
                strokeThickness: 1.45);
            iconPath.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(iconPath);
        }
        row.Children.Add(labelBlock);

        var border = new Border
        {
            Height = compact ? 26 : 30,
            CornerRadius = new CornerRadius(WinShunStudioTokens.ControlCornerRadiusDip),
            BorderThickness = new Thickness(1),
            Padding = compact ? new Thickness(10, 0, 10, 0) : new Thickness(12, 0, 12, 0),
            Child = row
        };

        var btn = new WpfButton
        {
            Content = border,
            Cursor = WpfCursors.Hand,
            FocusVisualStyle = null,
            Template = CreateBareButtonTemplate()
        };

        bool isHovered = false;
        bool isPressed = false;
        bool awaitingConfirm = false;
        DispatcherTimer? confirmTimer = null;

        void RefreshVisual()
        {
            border.Opacity = btn.IsEnabled ? 1.0 : 0.42;
            btn.Cursor = btn.IsEnabled ? WpfCursors.Hand : WpfCursors.Arrow;

            StudioButtonVariant effVariant = awaitingConfirm ? StudioButtonVariant.DangerGhost : variant;
            switch (effVariant)
            {
                case StudioButtonVariant.Primary:
                    border.Background = isPressed
                        ? WinShunStudioTokens.AccentPressedBrush
                        : (isHovered ? WinShunStudioTokens.AccentHoverBrush : WinShunStudioTokens.AccentCyanBrush);
                    border.BorderBrush = WpfBrushes.Transparent;
                    labelBlock.Foreground = WinShunStudioTokens.OnAccentTextBrush;
                    if (iconPath is not null) iconPath.Stroke = WinShunStudioTokens.OnAccentTextBrush;
                    break;

                case StudioButtonVariant.Ghost:
                    border.Background = isPressed
                        ? WinShunStudioTokens.ControlFillPressedBrush
                        : (isHovered ? WinShunStudioTokens.RowHoverBrush : WpfBrushes.Transparent);
                    border.BorderBrush = WpfBrushes.Transparent;
                    var ghostFg = isHovered ? WinShunStudioTokens.PrimaryTextBrush : WinShunStudioTokens.SecondaryTextBrush;
                    labelBlock.Foreground = ghostFg;
                    if (iconPath is not null) iconPath.Stroke = ghostFg;
                    break;

                case StudioButtonVariant.DangerGhost:
                    border.Background = isHovered || awaitingConfirm
                        ? WinShunStudioTokens.DangerSubtleFillBrush
                        : WpfBrushes.Transparent;
                    border.BorderBrush = awaitingConfirm
                        ? WinShunStudioTokens.DangerBrush
                        : WpfBrushes.Transparent;
                    labelBlock.Foreground = WinShunStudioTokens.DangerBrush;
                    if (iconPath is not null) iconPath.Stroke = WinShunStudioTokens.DangerBrush;
                    break;

                default:
                    border.Background = isPressed
                        ? WinShunStudioTokens.ControlFillPressedBrush
                        : (isHovered ? WinShunStudioTokens.ControlFillHoverBrush : WinShunStudioTokens.PillActiveBrush);
                    border.BorderBrush = WinShunStudioTokens.PillActiveBorderBrush;
                    labelBlock.Foreground = WinShunStudioTokens.PrimaryTextBrush;
                    if (iconPath is not null) iconPath.Stroke = WinShunStudioTokens.PrimaryTextBrush;
                    break;
            }
        }

        btn.MouseEnter += (_, _) => { isHovered = true; RefreshVisual(); };
        btn.MouseLeave += (_, _) => { isHovered = false; isPressed = false; RefreshVisual(); };
        btn.PreviewMouseLeftButtonDown += (_, _) => { isPressed = true; RefreshVisual(); };
        btn.PreviewMouseLeftButtonUp += (_, _) => { isPressed = false; RefreshVisual(); };
        btn.IsEnabledChanged += (_, _) => RefreshVisual();

        btn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(twoStepConfirmText) && !awaitingConfirm)
            {
                awaitingConfirm = true;
                labelBlock.Text = twoStepConfirmText!;
                RefreshVisual();
                confirmTimer ??= new DispatcherTimer(
                    TimeSpan.FromSeconds(3),
                    DispatcherPriority.Normal,
                    (_, _) =>
                    {
                        confirmTimer?.Stop();
                        awaitingConfirm = false;
                        labelBlock.Text = text;
                        RefreshVisual();
                    },
                    btn.Dispatcher);
                confirmTimer.Stop();
                confirmTimer.Start();
                return;
            }

            if (awaitingConfirm)
            {
                confirmTimer?.Stop();
                awaitingConfirm = false;
                labelBlock.Text = text;
                RefreshVisual();
            }
            onClick();
        };

        RefreshVisual();
        return btn;
    }

    public static void SetButtonLabel(WpfButton button, string text)
    {
        if (button.Content is Border { Child: StackPanel sp })
        {
            foreach (object? child in sp.Children)
            {
                if (child is TextBlock tb)
                {
                    tb.Text = text;
                    return;
                }
            }
        }
    }

    public static WpfButton CreateIconButton(Geometry icon, string tooltip, Action onClick, bool dangerOnHover = false)
    {
        Path path = StudioIcons.CreateIconPath(icon, WinShunStudioTokens.SecondaryTextBrush, boxSize: 15, strokeThickness: 1.5);
        var border = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = WpfBrushes.Transparent,
            Child = path
        };

        var btn = new WpfButton
        {
            Content = border,
            Cursor = WpfCursors.Hand,
            FocusVisualStyle = null,
            Template = CreateBareButtonTemplate()
        };
        AttachToolTip(btn, tooltip);

        btn.MouseEnter += (_, _) =>
        {
            border.Background = dangerOnHover ? WinShunStudioTokens.DangerSubtleFillBrush : WinShunStudioTokens.RowHoverBrush;
            path.Stroke = dangerOnHover ? WinShunStudioTokens.DangerBrush : WinShunStudioTokens.PrimaryTextBrush;
        };
        btn.MouseLeave += (_, _) =>
        {
            border.Background = WpfBrushes.Transparent;
            path.Stroke = WinShunStudioTokens.SecondaryTextBrush;
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}

public sealed class StudioTextField : Grid
{
    private readonly Border _chrome;
    private readonly WpfTextBox _textBox;
    private readonly TextBlock _placeholder;

    public StudioTextField(string placeholder = "")
    {
        Height = 32;

        _chrome = new Border
        {
            Background = WinShunStudioTokens.PillTrackBrush,
            BorderBrush = WinShunStudioTokens.PillActiveBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(WinShunStudioTokens.ControlCornerRadiusDip)
        };

        _placeholder = new TextBlock
        {
            Text = placeholder,
            FontSize = 12.5,
            Foreground = WinShunStudioTokens.TertiaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 10, 0),
            IsHitTestVisible = false
        };

        _textBox = new WpfTextBox
        {
            Background = WpfBrushes.Transparent,
            Foreground = WinShunStudioTokens.PrimaryTextBrush,
            CaretBrush = WinShunStudioTokens.PrimaryTextBrush,
            SelectionBrush = WinShunStudioTokens.AccentCyanBrush,
            SelectionOpacity = 0.35,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12.5,
            FontFamily = WinShunStudioTokens.UiFont,
            VerticalContentAlignment = VerticalAlignment.Center,
            ContextMenu = null,
            FocusVisualStyle = null,
            Template = CreateBareTextBoxTemplate()
        };

        _textBox.TextChanged += (_, _) =>
        {
            _placeholder.Visibility = string.IsNullOrEmpty(_textBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            TextChanged?.Invoke(_textBox.Text);
        };
        _textBox.GotKeyboardFocus += (_, _) => _chrome.BorderBrush = WinShunStudioTokens.AccentSubtleBorderBrush;
        _textBox.LostKeyboardFocus += (_, _) => _chrome.BorderBrush = WinShunStudioTokens.PillActiveBorderBrush;
        _textBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                EnterPressed?.Invoke();
                e.Handled = true;
            }
        };

        Children.Add(_chrome);
        Children.Add(_placeholder);
        Children.Add(_textBox);
    }

    public event Action<string>? TextChanged;
    public event Action? EnterPressed;

    public string Text
    {
        get => _textBox.Text;
        set
        {
            if (!string.Equals(_textBox.Text, value, StringComparison.Ordinal))
            {
                _textBox.Text = value ?? string.Empty;
                _placeholder.Visibility = string.IsNullOrEmpty(_textBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    public bool IsFocusedInput => _textBox.IsKeyboardFocused;

    private static ControlTemplate CreateBareTextBoxTemplate()
    {
        var innerViewerTemplate = new ControlTemplate(typeof(ScrollViewer));
        var innerPresenter = new FrameworkElementFactory(typeof(ScrollContentPresenter), "PART_ScrollContentPresenter");
        innerViewerTemplate.VisualTree = innerPresenter;

        var template = new ControlTemplate(typeof(WpfTextBox));
        var hostViewer = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        hostViewer.SetValue(WpfControl.TemplateProperty, innerViewerTemplate);
        hostViewer.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        hostViewer.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(WpfControl.PaddingProperty));
        template.VisualTree = hostViewer;
        return template;
    }
}

public sealed class StudioDropdown<T> : Grid
{
    private readonly Border _fieldBorder;
    private readonly TextBlock _selectedLabel;
    private readonly Popup _popup;
    private readonly StackPanel _itemsPanel;
    private readonly IEqualityComparer<T> _comparer;
    private readonly List<(string Label, T Value)> _items = new();
    private int _selectedIndex = -1;

    public StudioDropdown(IEqualityComparer<T>? comparer = null)
    {
        _comparer = comparer ?? EqualityComparer<T>.Default;
        Height = 32;
        MinWidth = 200;

        var fieldGrid = new Grid();
        fieldGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fieldGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _selectedLabel = new TextBlock
        {
            FontSize = 12.5,
            Foreground = WinShunStudioTokens.PrimaryTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        SetColumn(_selectedLabel, 0);
        fieldGrid.Children.Add(_selectedLabel);

        Path chevron = StudioIcons.CreateIconPath(StudioIcons.ChevronDown, WinShunStudioTokens.SecondaryTextBrush, 15, 1.5);
        chevron.Margin = new Thickness(8, 0, 0, 0);
        SetColumn(chevron, 1);
        fieldGrid.Children.Add(chevron);

        _fieldBorder = new Border
        {
            Background = WinShunStudioTokens.PillTrackBrush,
            BorderBrush = WinShunStudioTokens.PillActiveBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(WinShunStudioTokens.ControlCornerRadiusDip),
            Padding = new Thickness(10, 0, 10, 0),
            Cursor = WpfCursors.Hand,
            Focusable = true,
            FocusVisualStyle = null,
            Child = fieldGrid
        };

        _itemsPanel = new StackPanel();
        var popupBorder = new Border
        {
            Background = WinShunStudioTokens.PopupSurfaceBrush,
            BorderBrush = WinShunStudioTokens.PopupBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            Child = _itemsPanel
        };

        _popup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = false,
            Placement = PlacementMode.Bottom,
            PlacementTarget = _fieldBorder,
            VerticalOffset = 4,
            Child = popupBorder
        };

        _fieldBorder.MouseLeftButtonDown += (_, e) =>
        {
            if (!IsEnabled || _items.Count == 0) return;
            _fieldBorder.Focus();
            popupBorder.MinWidth = Math.Max(180, _fieldBorder.ActualWidth);
            _popup.IsOpen = !_popup.IsOpen;
            e.Handled = true;
        };

        _fieldBorder.KeyDown += OnFieldKeyDown;
        IsEnabledChanged += (_, _) =>
        {
            _fieldBorder.Opacity = IsEnabled ? 1.0 : 0.45;
            _fieldBorder.Cursor = IsEnabled ? WpfCursors.Hand : WpfCursors.Arrow;
            if (!IsEnabled) _popup.IsOpen = false;
        };

        Children.Add(_fieldBorder);
    }

    public event Action<T>? UserSelected;

    public void SetItems(IReadOnlyList<(string Label, T Value)> items, T selectedValue)
    {
        _items.Clear();
        _items.AddRange(items);

        _selectedIndex = -1;
        for (int i = 0; i < _items.Count; i++)
        {
            if (_comparer.Equals(_items[i].Value, selectedValue))
            {
                _selectedIndex = i;
                break;
            }
        }
        if (_selectedIndex < 0 && _items.Count > 0)
        {
            _selectedIndex = 0;
        }

        RebuildPopupRows();
        UpdateHeaderLabel();
    }

    private void OnFieldKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (!IsEnabled || _items.Count == 0) return;
        if (e.Key is Key.Enter or Key.Space)
        {
            _popup.IsOpen = !_popup.IsOpen;
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _popup.IsOpen)
        {
            _popup.IsOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Down && _selectedIndex + 1 < _items.Count)
        {
            SelectFromUser(_selectedIndex + 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && _selectedIndex - 1 >= 0)
        {
            SelectFromUser(_selectedIndex - 1);
            e.Handled = true;
        }
    }

    private void SelectFromUser(int idx)
    {
        _popup.IsOpen = false;
        if (idx < 0 || idx >= _items.Count) return;
        bool changed = _selectedIndex != idx;
        _selectedIndex = idx;
        RebuildPopupRows();
        UpdateHeaderLabel();
        if (changed)
        {
            UserSelected?.Invoke(_items[idx].Value);
        }
    }

    private void UpdateHeaderLabel()
    {
        _selectedLabel.Text = _selectedIndex >= 0 && _selectedIndex < _items.Count
            ? _items[_selectedIndex].Label
            : "—";
    }

    private void RebuildPopupRows()
    {
        _itemsPanel.Children.Clear();
        for (int i = 0; i < _items.Count; i++)
        {
            int captured = i;
            bool selected = i == _selectedIndex;

            var rowGrid = new Grid { Height = 30 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            if (selected)
            {
                Path check = StudioIcons.CreateIconPath(StudioIcons.Check, WinShunStudioTokens.AccentCyanBrush, 14, 1.6);
                SetColumn(check, 0);
                rowGrid.Children.Add(check);
            }

            var tb = new TextBlock
            {
                Text = _items[i].Label,
                FontSize = 12.5,
                Foreground = selected ? WinShunStudioTokens.PrimaryTextBrush : WinShunStudioTokens.SecondaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            SetColumn(tb, 1);
            rowGrid.Children.Add(tb);

            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(4, 0, 10, 0),
                Background = WpfBrushes.Transparent,
                Cursor = WpfCursors.Hand,
                Child = rowGrid
            };
            rowBorder.MouseEnter += (_, _) => rowBorder.Background = WinShunStudioTokens.RowHoverBrush;
            rowBorder.MouseLeave += (_, _) => rowBorder.Background = WpfBrushes.Transparent;
            rowBorder.MouseLeftButtonDown += (_, e) =>
            {
                SelectFromUser(captured);
                e.Handled = true;
            };
            _itemsPanel.Children.Add(rowBorder);
        }
    }
}

public sealed class StudioBadge : Border
{
    private readonly TextBlock _text;

    public StudioBadge(string label = "", StudioBadgeKind kind = StudioBadgeKind.Neutral)
    {
        Height = 20;
        CornerRadius = new CornerRadius(10);
        Padding = new Thickness(8, 0, 8, 0);
        BorderThickness = new Thickness(1);
        VerticalAlignment = VerticalAlignment.Center;

        _text = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Center
        };
        Child = _text;
        Update(label, kind);
    }

    public void Update(string label, StudioBadgeKind kind)
    {
        _text.Text = label;
        switch (kind)
        {
            case StudioBadgeKind.Accent:
                Background = WinShunStudioTokens.AccentSubtleFillBrush;
                BorderBrush = WinShunStudioTokens.AccentSubtleBorderBrush;
                _text.Foreground = WinShunStudioTokens.AccentCyanBrush;
                break;
            case StudioBadgeKind.Success:
                Background = WinShunStudioTokens.SuccessSubtleFillBrush;
                BorderBrush = WpfBrushes.Transparent;
                _text.Foreground = WinShunStudioTokens.SuccessBrush;
                break;
            case StudioBadgeKind.Warning:
                Background = WinShunStudioTokens.WarningSubtleFillBrush;
                BorderBrush = WpfBrushes.Transparent;
                _text.Foreground = WinShunStudioTokens.WarningBrush;
                break;
            case StudioBadgeKind.Danger:
                Background = WinShunStudioTokens.DangerSubtleFillBrush;
                BorderBrush = WpfBrushes.Transparent;
                _text.Foreground = WinShunStudioTokens.DangerBrush;
                break;
            default:
                Background = WinShunStudioTokens.NavSelectedBrush;
                BorderBrush = WpfBrushes.Transparent;
                _text.Foreground = WinShunStudioTokens.SecondaryTextBrush;
                break;
        }
    }
}

public sealed class StudioInfoBar : Border
{
    private readonly TextBlock _messageBlock;

    public StudioInfoBar(string message = "", StudioBadgeKind kind = StudioBadgeKind.Neutral, UIElement? trailingAction = null)
    {
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(10, 7, 10, 7);
        Margin = new Thickness(0, 6, 0, 2);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (trailingAction is not null)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(trailingAction, 1);
            grid.Children.Add(trailingAction);
        }

        _messageBlock = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_messageBlock, 0);
        grid.Children.Add(_messageBlock);

        Child = grid;
        Update(message, kind);
    }

    public void Update(string message, StudioBadgeKind kind)
    {
        _messageBlock.Text = message;
        switch (kind)
        {
            case StudioBadgeKind.Success:
                Background = WinShunStudioTokens.SuccessSubtleFillBrush;
                _messageBlock.Foreground = WinShunStudioTokens.SuccessBrush;
                break;
            case StudioBadgeKind.Warning:
                Background = WinShunStudioTokens.WarningSubtleFillBrush;
                _messageBlock.Foreground = WinShunStudioTokens.WarningBrush;
                break;
            case StudioBadgeKind.Danger:
                Background = WinShunStudioTokens.DangerSubtleFillBrush;
                _messageBlock.Foreground = WinShunStudioTokens.DangerBrush;
                break;
            case StudioBadgeKind.Accent:
                Background = WinShunStudioTokens.AccentSubtleFillBrush;
                _messageBlock.Foreground = WinShunStudioTokens.AccentCyanBrush;
                break;
            default:
                Background = WinShunStudioTokens.PillTrackBrush;
                _messageBlock.Foreground = WinShunStudioTokens.SecondaryTextBrush;
                break;
        }
    }
}

public static class SettingRow
{
    public static FrameworkElement Inline(
        string title,
        UIElement control,
        string? subtitle = null,
        bool indentDependent = false,
        TextBlock? subtitleOutRef = null)
    {
        var grid = new Grid
        {
            MinHeight = WinShunStudioTokens.RowMinHeightDip,
            Margin = new Thickness(indentDependent ? 18 : 0, 2, 0, 2)
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labelStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 4, 16, 4)
        };
        labelStack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            Foreground = WinShunStudioTokens.PrimaryTextBrush,
            TextWrapping = TextWrapping.Wrap
        });

        if (subtitle is not null || subtitleOutRef is not null)
        {
            TextBlock sub = subtitleOutRef ?? new TextBlock();
            sub.Text = subtitle ?? sub.Text;
            sub.FontSize = 11.5;
            sub.Foreground = WinShunStudioTokens.SecondaryTextBrush;
            sub.TextWrapping = TextWrapping.Wrap;
            sub.Margin = new Thickness(0, 2, 0, 0);
            labelStack.Children.Add(sub);
        }

        if (control is FrameworkElement fe)
        {
            fe.VerticalAlignment = VerticalAlignment.Center;
            System.Windows.Automation.AutomationProperties.SetName(fe, title);
        }

        SetColumn(labelStack, 0);
        SetColumn(control, 1);
        grid.Children.Add(labelStack);
        grid.Children.Add(control);
        return grid;
    }

    public static FrameworkElement Stacked(
        string title,
        UIElement fullWidthControl,
        string? subtitle = null,
        UIElement? headerRight = null)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 6, 0, 6) };

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel();
        left.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            Foreground = WinShunStudioTokens.PrimaryTextBrush
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            left.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11.5,
                Foreground = WinShunStudioTokens.SecondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }
        SetColumn(left, 0);
        header.Children.Add(left);

        if (headerRight is not null)
        {
            if (headerRight is FrameworkElement rfe)
            {
                rfe.VerticalAlignment = VerticalAlignment.Center;
            }
            SetColumn(headerRight, 1);
            header.Children.Add(headerRight);
        }

        stack.Children.Add(header);

        if (fullWidthControl is FrameworkElement cfe)
        {
            cfe.Margin = new Thickness(0, 8, 0, 0);
            System.Windows.Automation.AutomationProperties.SetName(cfe, title);
        }
        stack.Children.Add(fullWidthControl);
        return stack;
    }

    private static void SetColumn(UIElement element, int col) => Grid.SetColumn(element, col);
}

public sealed class SectionCard : Border
{
    private readonly StackPanel _rowsPanel;

    public SectionCard(string title, string? subtitle = null, UIElement? headerRight = null)
    {
        Background = WinShunStudioTokens.CardSurfaceBrush;
        BorderBrush = WinShunStudioTokens.CardBorderBrush;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(WinShunStudioTokens.CardCornerRadiusDip);
        Margin = new Thickness(0, 0, 0, 12);
        SnapsToDevicePixels = true;

        var outerGrid = new Grid();
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Subtle 1px inner specular top highlight inset by corner radius
        var topHighlight = new Border
        {
            Height = 1,
            Margin = new Thickness(10, 0, 10, 0),
            Background = WinShunStudioTokens.CardTopHighlightBrush,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        Grid.SetRow(topHighlight, 0);
        outerGrid.Children.Add(topHighlight);

        var bodyStack = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = WinShunStudioTokens.PrimaryTextBrush
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11.5,
                Foreground = WinShunStudioTokens.SecondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }
        Grid.SetColumn(titleStack, 0);
        headerGrid.Children.Add(titleStack);

        if (headerRight is not null)
        {
            if (headerRight is FrameworkElement rfe)
            {
                rfe.VerticalAlignment = VerticalAlignment.Center;
            }
            Grid.SetColumn(headerRight, 1);
            headerGrid.Children.Add(headerRight);
        }

        bodyStack.Children.Add(headerGrid);

        _rowsPanel = new StackPanel();
        bodyStack.Children.Add(_rowsPanel);

        Grid.SetRow(bodyStack, 1);
        outerGrid.Children.Add(bodyStack);

        Child = outerGrid;
    }

    public void AddRow(UIElement row, bool withTopDivider = true)
    {
        if (withTopDivider && _rowsPanel.Children.Count > 0)
        {
            _rowsPanel.Children.Add(new Border
            {
                Height = 1,
                Background = WinShunStudioTokens.RowDividerBrush,
                Margin = new Thickness(0, 2, 0, 2)
            });
        }
        _rowsPanel.Children.Add(row);
    }

    public void ClearRows() => _rowsPanel.Children.Clear();
}
