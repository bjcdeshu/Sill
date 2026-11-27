#nullable enable
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Sill.App.Hotkeys;
using Sill.Contracts;

using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Sill.App.UI.Controls;

/// <summary>
/// Interactive Global Hotkey Recorder with live Win32 capture suspension, Chinese IME bypass,
/// keycap pill rendering, OS-reserved chord validation, and 1-click default reset.
/// </summary>
public sealed class StudioHotkeyRecorder : Grid, IDisposable
{
    private readonly GlobalHotkeyManager _hotkeyManager;
    private readonly AppCommandKind _command;
    private readonly HotkeyBinding _defaultBinding;
    private readonly Func<HotModifiers, int, string?>? _customValidator;

    private readonly Border _pillBorder;
    private readonly StackPanel _keycapHost;
    private readonly WpfButton _resetButton;
    private readonly TextBlock _hintOrErrorText;

    private HotkeyBinding _currentBinding;
    private IDisposable? _captureSuspensionToken;
    private DispatcherTimer? _errorClearTimer;
    private bool _isRecording;
    private bool _disposed;

    public StudioHotkeyRecorder(
        GlobalHotkeyManager hotkeyManager,
        AppCommandKind command,
        HotkeyBinding initialBinding,
        HotkeyBinding defaultBinding,
        Func<HotModifiers, int, string?>? customValidator = null)
    {
        _hotkeyManager = hotkeyManager ?? throw new ArgumentNullException(nameof(hotkeyManager));
        _command = command;
        _currentBinding = initialBinding;
        _defaultBinding = defaultBinding;
        _customValidator = customValidator;

        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topBar = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _keycapHost = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _pillBorder = new Border
        {
            MinWidth = 176,
            Height = 32,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 0, 8, 0),
            Background = WinShunStudioTokens.PillTrackBrush,
            BorderBrush = WinShunStudioTokens.PillActiveBorderBrush,
            Cursor = WpfCursors.Hand,
            Focusable = true,
            FocusVisualStyle = null,
            Child = _keycapHost
        };
        InputMethod.SetIsInputMethodEnabled(_pillBorder, false);

        _pillBorder.MouseLeftButtonDown += OnPillMouseDown;
        _pillBorder.PreviewKeyDown += OnPillPreviewKeyDown;
        _pillBorder.PreviewKeyUp += OnPillPreviewKeyUp;
        _pillBorder.LostKeyboardFocus += (_, _) => ExitRecording(cancelled: true);

        topBar.Children.Add(_pillBorder);

        _resetButton = StudioWidgets.CreateIconButton(
            StudioIcons.Reset,
            "恢复默认快捷键",
            RestoreDefaultFromUser);
        _resetButton.Margin = new Thickness(6, 0, 0, 0);
        topBar.Children.Add(_resetButton);

        SetRow(topBar, 0);
        Children.Add(topBar);

        _hintOrErrorText = new TextBlock
        {
            FontSize = 11,
            Foreground = WinShunStudioTokens.TertiaryTextBrush,
            Margin = new Thickness(2, 4, 0, 0),
            Visibility = Visibility.Collapsed
        };
        SetRow(_hintOrErrorText, 1);
        Children.Add(_hintOrErrorText);

        RenderIdleKeycaps();
    }

    public event Action<HotkeyBinding>? UserCaptured;

    public bool IsUserInteracting => _isRecording;

    public static bool IsFocusInsideRecorder(DependencyObject? focusedElement)
    {
        DependencyObject? cur = focusedElement;
        while (cur is not null)
        {
            if (cur is StudioHotkeyRecorder)
            {
                return true;
            }
            cur = cur is Visual || cur is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    public HotkeyBinding Binding
    {
        get => _currentBinding;
        set
        {
            if (_isRecording || Equals(_currentBinding, value))
            {
                return;
            }
            _currentBinding = value;
            RenderIdleKeycaps();
        }
    }

    public static string? ValidateChord(
        HotModifiers mods,
        int virtualKey,
        HotkeyBinding? otherCommandBinding = null,
        string? otherCommandName = null)
    {
        if ((mods & HotModifiers.Win) != 0)
        {
            return "不支持包含 Win 键的系统组合键";
        }

        bool isFunctionKey = virtualKey is >= 0x70 and <= 0x87;
        bool hasCtrlOrAlt = (mods & (HotModifiers.Control | HotModifiers.Alt)) != 0;
        if (!hasCtrlOrAlt && !isFunctionKey)
        {
            return "普通按键必须搭配 Ctrl 或 Alt 修饰键";
        }

        if (!HotkeyFormatter.IsSupportedVirtualKey(virtualKey))
        {
            return "不支持该特殊按键，请换用字母、数字或 F1–F24";
        }

        // Guard OS-reserved system chords
        if ((mods == HotModifiers.Alt && virtualKey is 0x73 or 0x09 or 0x1B or 0x20) || // Alt+F4, Alt+Tab, Alt+Esc, Alt+Space
            (mods == HotModifiers.Control && virtualKey == 0x1B) ||                     // Ctrl+Esc
            (mods == (HotModifiers.Control | HotModifiers.Shift) && virtualKey == 0x1B)) // Ctrl+Shift+Esc
        {
            return "该组合键为 Windows 系统保留热键";
        }

        if (otherCommandBinding is not null &&
            otherCommandBinding.Modifiers == mods &&
            otherCommandBinding.VirtualKey == virtualKey)
        {
            return $"与「{otherCommandName ?? "另一项功能"}」快捷键冲突";
        }

        return null;
    }

    private void OnPillMouseDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (!IsEnabled)
        {
            return;
        }

        _pillBorder.Focus();
        if (!_isRecording)
        {
            EnterRecording();
        }
        e.Handled = true;
    }

    private void OnPillPreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        Key resolvedKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (resolvedKey == Key.ImeProcessed)
        {
            resolvedKey = e.ImeProcessedKey;
        }

        if (!_isRecording)
        {
            if (resolvedKey is Key.Enter or Key.Space)
            {
                EnterRecording();
                e.Handled = true;
            }
            return;
        }

        e.Handled = true;
        if (e.IsRepeat)
        {
            return;
        }

        if (resolvedKey == Key.Escape)
        {
            ExitRecording(cancelled: true);
            return;
        }

        HotModifiers mods = ReadCurrentModifiers();
        if (mods == HotModifiers.None && resolvedKey is Key.Back or Key.Delete)
        {
            ExitRecording(cancelled: true);
            RestoreDefaultFromUser();
            return;
        }

        if (IsPureModifierKey(resolvedKey))
        {
            RenderRecordingLiveModifiers(mods);
            return;
        }

        int vk = KeyInterop.VirtualKeyFromKey(resolvedKey);
        string? error = _customValidator?.Invoke(mods, vk) ?? ValidateChord(mods, vk);
        if (error is not null)
        {
            ShowValidationError(error);
            return;
        }

        var next = new HotkeyBinding(_command, mods, vk);
        _currentBinding = next;
        ExitRecording(cancelled: false);
        UserCaptured?.Invoke(next);
    }

    private void OnPillPreviewKeyUp(object sender, WpfKeyEventArgs e)
    {
        if (!_isRecording)
        {
            return;
        }
        e.Handled = true;
        RenderRecordingLiveModifiers(ReadCurrentModifiers());
    }

    private void EnterRecording()
    {
        if (_isRecording || _disposed)
        {
            return;
        }

        _isRecording = true;
        _errorClearTimer?.Stop();
        _captureSuspensionToken?.Dispose();
        _captureSuspensionToken = _hotkeyManager.SuspendForCapture();

        _pillBorder.Background = WinShunStudioTokens.AccentSubtleFillBrush;
        _pillBorder.BorderBrush = WinShunStudioTokens.AccentCyanBrush;
        _pillBorder.BorderThickness = new Thickness(1.5);

        _hintOrErrorText.Foreground = WinShunStudioTokens.TertiaryTextBrush;
        _hintOrErrorText.Text = "按下新的组合键… (Esc 取消 · Backspace 恢复默认)";
        _hintOrErrorText.Visibility = Visibility.Visible;

        RenderRecordingLiveModifiers(ReadCurrentModifiers());
    }

    private void ExitRecording(bool cancelled)
    {
        if (!_isRecording)
        {
            return;
        }

        _isRecording = false;
        _captureSuspensionToken?.Dispose();
        _captureSuspensionToken = null;

        _pillBorder.Background = WinShunStudioTokens.PillTrackBrush;
        _pillBorder.BorderBrush = WinShunStudioTokens.PillActiveBorderBrush;
        _pillBorder.BorderThickness = new Thickness(1);

        if (cancelled || _errorClearTimer?.IsEnabled != true)
        {
            _hintOrErrorText.Visibility = Visibility.Collapsed;
        }

        RenderIdleKeycaps();
    }

    public void RestoreDefaultFromUser()
    {
        string? error = _customValidator?.Invoke(_defaultBinding.Modifiers, _defaultBinding.VirtualKey)
                        ?? ValidateChord(_defaultBinding.Modifiers, _defaultBinding.VirtualKey);
        if (error is not null)
        {
            ShowValidationError(error);
            return;
        }

        bool changed = !Equals(_currentBinding, _defaultBinding);
        _currentBinding = _defaultBinding;
        RenderIdleKeycaps();
        if (changed)
        {
            UserCaptured?.Invoke(_defaultBinding);
        }
    }

    private void ShowValidationError(string message)
    {
        _pillBorder.BorderBrush = WinShunStudioTokens.DangerBrush;
        _hintOrErrorText.Foreground = WinShunStudioTokens.DangerBrush;
        _hintOrErrorText.Text = message;
        _hintOrErrorText.Visibility = Visibility.Visible;

        if (_errorClearTimer is null)
        {
            _errorClearTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(1400),
                DispatcherPriority.Normal,
                (_, _) =>
                {
                    _errorClearTimer?.Stop();
                    if (_isRecording)
                    {
                        _pillBorder.BorderBrush = WinShunStudioTokens.AccentCyanBrush;
                        _hintOrErrorText.Foreground = WinShunStudioTokens.TertiaryTextBrush;
                        _hintOrErrorText.Text = "按下新的组合键… (Esc 取消 · Backspace 恢复默认)";
                    }
                    else
                    {
                        _hintOrErrorText.Visibility = Visibility.Collapsed;
                    }
                },
                Dispatcher);
        }
        _errorClearTimer.Stop();
        _errorClearTimer.Start();
    }

    private void RenderIdleKeycaps()
    {
        _keycapHost.Children.Clear();
        IReadOnlyList<string> caps = HotkeyFormatter.SplitKeycaps(_currentBinding.Modifiers, _currentBinding.VirtualKey);
        for (int i = 0; i < caps.Count; i++)
        {
            if (i > 0)
            {
                _keycapHost.Children.Add(new TextBlock
                {
                    Text = "+",
                    FontSize = 11,
                    Foreground = WinShunStudioTokens.TertiaryTextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(3, 0, 3, 0)
                });
            }
            _keycapHost.Children.Add(CreateKeycapBadge(caps[i]));
        }

        bool isCustom = !Equals(_currentBinding, _defaultBinding);
        _resetButton.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderRecordingLiveModifiers(HotModifiers mods)
    {
        _keycapHost.Children.Clear();
        IReadOnlyList<string> caps = HotkeyFormatter.SplitKeycaps(mods, 0);
        if (caps.Count == 0)
        {
            _keycapHost.Children.Add(new TextBlock
            {
                Text = "请按下组合键…",
                FontSize = 12,
                Foreground = WinShunStudioTokens.AccentCyanBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        for (int i = 0; i < caps.Count; i++)
        {
            if (i > 0)
            {
                _keycapHost.Children.Add(new TextBlock
                {
                    Text = "+",
                    FontSize = 11,
                    Foreground = WinShunStudioTokens.AccentCyanBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(3, 0, 3, 0)
                });
            }
            _keycapHost.Children.Add(CreateKeycapBadge(caps[i]));
        }

        _keycapHost.Children.Add(new TextBlock
        {
            Text = "+ …",
            FontSize = 12,
            Foreground = WinShunStudioTokens.AccentCyanBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        });
    }

    private static UIElement CreateKeycapBadge(string label)
    {
        return new Border
        {
            Height = 22,
            MinWidth = 24,
            CornerRadius = new CornerRadius(5),
            Background = WinShunStudioTokens.PillActiveBrush,
            BorderBrush = WinShunStudioTokens.PillActiveBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = WinShunStudioTokens.PrimaryTextBrush,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static HotModifiers ReadCurrentModifiers()
    {
        ModifierKeys m = Keyboard.Modifiers;
        HotModifiers res = HotModifiers.None;
        if ((m & ModifierKeys.Control) != 0) res |= HotModifiers.Control;
        if ((m & ModifierKeys.Alt) != 0) res |= HotModifiers.Alt;
        if ((m & ModifierKeys.Shift) != 0) res |= HotModifiers.Shift;
        if ((m & ModifierKeys.Windows) != 0) res |= HotModifiers.Win;
        return res;
    }

    private static bool IsPureModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _isRecording = false;
        _errorClearTimer?.Stop();
        _captureSuspensionToken?.Dispose();
        _captureSuspensionToken = null;
    }
}
