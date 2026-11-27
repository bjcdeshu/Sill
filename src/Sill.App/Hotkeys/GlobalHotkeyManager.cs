#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Sill.App.Platform;
using Sill.Contracts;

namespace Sill.App.Hotkeys;

public enum HotkeyRegistrationState
{
    RegisteredPreferred = 0,
    FallbackActive = 1,
    Unavailable = 2
}

public sealed record HotkeyBindingStatus(
    AppCommandKind Command,
    HotModifiers PreferredModifiers,
    int PreferredVirtualKey,
    HotModifiers EffectiveModifiers,
    int EffectiveVirtualKey,
    HotkeyRegistrationState State,
    int LastWin32Error)
{
    public string PreferredChordText => HotkeyFormatter.FormatChord(PreferredModifiers, PreferredVirtualKey);
    public string EffectiveChordText => State == HotkeyRegistrationState.Unavailable
        ? "未绑定"
        : HotkeyFormatter.FormatChord(EffectiveModifiers, EffectiveVirtualKey);

    public string FormatTrayLabelSuffix()
    {
        return State switch
        {
            HotkeyRegistrationState.RegisteredPreferred => PreferredChordText,
            HotkeyRegistrationState.FallbackActive => $"{EffectiveChordText} · 原 {PreferredChordText} 被占用",
            _ => $"{PreferredChordText} 被占用"
        };
    }
}

public static class HotkeyFormatter
{
    public static string FormatChord(HotModifiers modifiers, int virtualKey)
    {
        var parts = new List<string>(4);
        if ((modifiers & HotModifiers.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & HotModifiers.Alt) != 0) parts.Add("Alt");
        if ((modifiers & HotModifiers.Shift) != 0) parts.Add("Shift");
        if ((modifiers & HotModifiers.Win) != 0) parts.Add("Win");

        parts.Add(FormatVirtualKeyName(virtualKey));
        return string.Join("+", parts);
    }

    public static IReadOnlyList<string> SplitKeycaps(HotModifiers modifiers, int virtualKey)
    {
        var caps = new List<string>(4);
        if ((modifiers & HotModifiers.Control) != 0) caps.Add("Ctrl");
        if ((modifiers & HotModifiers.Alt) != 0) caps.Add("Alt");
        if ((modifiers & HotModifiers.Shift) != 0) caps.Add("Shift");
        if ((modifiers & HotModifiers.Win) != 0) caps.Add("Win");
        if (virtualKey > 0) caps.Add(FormatVirtualKeyName(virtualKey));
        return caps;
    }

    public static bool IsSupportedVirtualKey(int virtualKey) => virtualKey switch
    {
        >= 0x41 and <= 0x5A => true, // A-Z
        >= 0x30 and <= 0x39 => true, // 0-9
        >= 0x70 and <= 0x87 => true, // F1-F24
        0x20 => true,                // Space
        >= 0x21 and <= 0x28 => true, // PgUp, PgDn, End, Home, Left, Up, Right, Down
        0x2D or 0x2E => true,        // Insert, Delete
        0xBA or 0xBB or 0xBC or 0xBD or 0xBE or 0xBF or 0xC0 => true, // ; = , - . / `
        0xDB or 0xDC or 0xDD or 0xDE => true, // [ \ ] '
        _ => false
    };

    public static string FormatVirtualKeyName(int virtualKey) => virtualKey switch
    {
        >= 0x41 and <= 0x5A => ((char)virtualKey).ToString(),
        >= 0x30 and <= 0x39 => ((char)virtualKey).ToString(),
        >= 0x70 and <= 0x87 => $"F{virtualKey - 0x6F}",
        0x20 => "Space",
        0x21 => "PgUp",
        0x22 => "PgDn",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0x2D => "Insert",
        0x2E => "Delete",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => $"0x{virtualKey:X2}"
    };
}

public interface IWin32HotkeyBackend : IDisposable
{
    event Action<int>? HotkeyPressed;
    bool TryRegister(int id, HotModifiers modifiers, int virtualKey, out int win32Error);
    void Unregister(int id);
    T InvokeOnHotkeyThread<T>(Func<T> action);
}

public sealed class Win32MessageWindowHotkeyBackend : IWin32HotkeyBackend
{
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly StaMessageWindow _messageWindow;
    private bool _disposed;

    public Win32MessageWindowHotkeyBackend(StaMessageWindow messageWindow)
    {
        _messageWindow = messageWindow ?? throw new ArgumentNullException(nameof(messageWindow));
        _messageWindow.HotkeyPressed += OnWindowHotkeyPressed;
    }

    public event Action<int>? HotkeyPressed;

    public bool TryRegister(int id, HotModifiers modifiers, int virtualKey, out int win32Error)
    {
        if (_disposed || _messageWindow.Handle == IntPtr.Zero)
        {
            win32Error = 6; // ERROR_INVALID_HANDLE
            return false;
        }

        uint nativeMods = MOD_NOREPEAT;
        if ((modifiers & HotModifiers.Alt) != 0) nativeMods |= MOD_ALT;
        if ((modifiers & HotModifiers.Control) != 0) nativeMods |= MOD_CONTROL;
        if ((modifiers & HotModifiers.Shift) != 0) nativeMods |= MOD_SHIFT;
        if ((modifiers & HotModifiers.Win) != 0) nativeMods |= MOD_WIN;

        bool ok = RegisterHotKey(_messageWindow.Handle, id, nativeMods, unchecked((uint)virtualKey));
        win32Error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public void Unregister(int id)
    {
        if (_messageWindow.Handle != IntPtr.Zero)
        {
            UnregisterHotKey(_messageWindow.Handle, id);
        }
    }

    public T InvokeOnHotkeyThread<T>(Func<T> action) => _messageWindow.Invoke(action);

    private void OnWindowHotkeyPressed(int id) => HotkeyPressed?.Invoke(id);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _messageWindow.HotkeyPressed -= OnWindowHotkeyPressed;
        HotkeyPressed = null;
    }
}

/// <summary>
/// Manages global Win32 hotkeys with silent conflict handling for ERROR_HOTKEY_ALREADY_REGISTERED (1409).
/// Avoids hijacking VS Code / browser shortcuts (Ctrl+Shift+D / Ctrl+Shift+R) by falling back to
/// conflict-free Alt+Shift+L (ToggleVisible) and Alt+Shift+F5 (RefreshLyrics), while periodically
/// retrying to reclaim Alt+Shift+D / Alt+Shift+R once Lyricify Lite.exe exits.
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    public const int ErrorHotkeyAlreadyRegistered = 1409;
    public const int MinWin32HotkeyId = 1;
    public const int MaxWin32HotkeyId = 0xBFFF;
    public const int VkL = 0x4C;
    public const int VkF5 = 0x74;

    private sealed class ActiveSlot
    {
        public required HotkeyBinding Configured { get; init; }
        public int ActiveNativeId { get; set; }
        public HotModifiers EffectiveModifiers { get; set; }
        public int EffectiveVirtualKey { get; set; }
        public HotkeyRegistrationState State { get; set; }
        public int LastError { get; set; }
    }

    private sealed class CaptureSuspensionToken : IDisposable
    {
        private GlobalHotkeyManager? _owner;

        public CaptureSuspensionToken(GlobalHotkeyManager owner) => _owner = owner;

        public void Dispose()
        {
            GlobalHotkeyManager? owner = Interlocked.Exchange(ref _owner, null);
            owner?.EndCaptureSuspension();
        }
    }

    private readonly IWin32HotkeyBackend _backend;
    private readonly TimeSpan _reclaimInterval;
    private readonly object _gate = new();
    private readonly List<ActiveSlot> _slots = new();
    private readonly Dictionary<int, AppCommandKind> _idToCommand = new();
    private List<HotkeyBinding>? _pendingSuspendedBindings;
    private System.Threading.Timer? _reclaimTimer;
    private int _captureSuspendDepth;
    private int _nextId;
    private bool _disposed;

    public GlobalHotkeyManager(
        IWin32HotkeyBackend backend,
        TimeSpan? reclaimInterval = null,
        int initialIdSeed = 0)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _reclaimInterval = reclaimInterval ?? TimeSpan.FromSeconds(8);
        _nextId = Math.Clamp(initialIdSeed, 0, MaxWin32HotkeyId);
        _backend.HotkeyPressed += OnBackendHotkeyPressed;
    }

    public event Action<AppCommand>? CommandTriggered;
    public event Action<IReadOnlyList<HotkeyBindingStatus>>? StatusChanged;

    public IReadOnlyList<HotkeyBindingStatus> GetStatuses()
    {
        lock (_gate)
        {
            return SnapshotStatusesNoLock();
        }
    }

    public HotkeyBindingStatus? GetStatusFor(AppCommandKind command)
    {
        lock (_gate)
        {
            ActiveSlot? slot = _slots.FirstOrDefault(s => s.Configured.Command == command);
            return slot is null ? null : ToStatus(slot);
        }
    }

    /// <summary>
    /// Temporarily unregisters native Win32 hotkeys while a StudioHotkeyRecorder is capturing input
    /// so pressing an already-bound chord (e.g. Alt+Shift+D) reaches WPF PreviewKeyDown instead of
    /// triggering WM_HOTKEY. Re-registers cleanly when the returned token is disposed.
    /// </summary>
    public IDisposable SuspendForCapture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _backend.InvokeOnHotkeyThread(() =>
        {
            lock (_gate)
            {
                _captureSuspendDepth++;
                if (_captureSuspendDepth == 1)
                {
                    _reclaimTimer?.Dispose();
                    _reclaimTimer = null;

                    foreach (ActiveSlot slot in _slots)
                    {
                        if (slot.ActiveNativeId != 0)
                        {
                            _backend.Unregister(slot.ActiveNativeId);
                            slot.ActiveNativeId = 0;
                        }
                    }
                    _idToCommand.Clear();
                }
            }
            return true;
        });

        return new CaptureSuspensionToken(this);
    }

    private void EndCaptureSuspension()
    {
        if (_disposed)
        {
            return;
        }

        IReadOnlyList<HotkeyBindingStatus>? resumedSnapshot = null;
        try
        {
            resumedSnapshot = _backend.InvokeOnHotkeyThread(() =>
            {
                lock (_gate)
                {
                    if (_captureSuspendDepth <= 0)
                    {
                        return null;
                    }

                    _captureSuspendDepth--;
                    if (_captureSuspendDepth > 0)
                    {
                        return null;
                    }

                    IReadOnlyList<HotkeyBinding> toRegister = _pendingSuspendedBindings is not null
                        ? _pendingSuspendedBindings
                        : _slots.Select(s => s.Configured).ToList();
                    _pendingSuspendedBindings = null;

                    RegisterBindingsCoreNoLock(toRegister);
                    return SnapshotStatusesNoLock();
                }
            });
        }
        catch
        {
        }

        if (resumedSnapshot is not null)
        {
            StatusChanged?.Invoke(resumedSnapshot);
        }
    }

    public IReadOnlyList<HotkeyBindingStatus> ApplyBindings(IReadOnlyList<HotkeyBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool wasSuspended = false;
        IReadOnlyList<HotkeyBindingStatus> snapshot = _backend.InvokeOnHotkeyThread(() =>
        {
            lock (_gate)
            {
                if (_captureSuspendDepth > 0)
                {
                    wasSuspended = true;
                    _pendingSuspendedBindings = bindings.ToList();
                    return SnapshotStatusesNoLock();
                }

                RegisterBindingsCoreNoLock(bindings);
                return SnapshotStatusesNoLock();
            }
        });

        if (!wasSuspended)
        {
            StatusChanged?.Invoke(snapshot);
        }
        return snapshot;
    }

    private void RegisterBindingsCoreNoLock(IReadOnlyList<HotkeyBinding> bindings)
    {
        UnregisterAllNoLock();

        var pendingFallbacks = new List<(int SlotIndex, HotkeyBinding Binding, int PreferredErr)>();
        var claimedChords = new HashSet<(HotModifiers Modifiers, int VirtualKey)>();
        var slotBuffer = new ActiveSlot?[bindings.Count];

        // Pass 1: Register all preferred chords first so no fallback can steal another command's preferred shortcut!
        for (int i = 0; i < bindings.Count; i++)
        {
            HotkeyBinding binding = bindings[i];
            bool isStandaloneFunctionKey = binding.Modifiers == HotModifiers.None && binding.VirtualKey is >= 0x70 and <= 0x87;
            if (binding.VirtualKey <= 0 || (binding.Modifiers == HotModifiers.None && !isStandaloneFunctionKey))
            {
                continue;
            }

            claimedChords.Add((binding.Modifiers, binding.VirtualKey));

            int preferredId = AllocateIdNoLock();
            if (_backend.TryRegister(preferredId, binding.Modifiers, binding.VirtualKey, out int err))
            {
                slotBuffer[i] = new ActiveSlot
                {
                    Configured = binding,
                    ActiveNativeId = preferredId,
                    EffectiveModifiers = binding.Modifiers,
                    EffectiveVirtualKey = binding.VirtualKey,
                    State = HotkeyRegistrationState.RegisteredPreferred,
                    LastError = 0
                };
                _idToCommand[preferredId] = binding.Command;
            }
            else
            {
                pendingFallbacks.Add((i, binding, err));
            }
        }

        // Pass 2: Assign conflict fallbacks only when distinct and not colliding with any configured/claimed chord
        foreach ((int idx, HotkeyBinding binding, int err) in pendingFallbacks)
        {
            (HotModifiers fallbackMods, int fallbackVk) = ComputeFallbackChord(binding);
            int fallbackErr = 0;
            bool hasDistinctFallback = (fallbackMods != binding.Modifiers || fallbackVk != binding.VirtualKey) &&
                                       !claimedChords.Contains((fallbackMods, fallbackVk));
            if (hasDistinctFallback)
            {
                int fallbackId = AllocateIdNoLock();
                if (_backend.TryRegister(fallbackId, fallbackMods, fallbackVk, out fallbackErr))
                {
                    claimedChords.Add((fallbackMods, fallbackVk));
                    slotBuffer[idx] = new ActiveSlot
                    {
                        Configured = binding,
                        ActiveNativeId = fallbackId,
                        EffectiveModifiers = fallbackMods,
                        EffectiveVirtualKey = fallbackVk,
                        State = HotkeyRegistrationState.FallbackActive,
                        LastError = err != 0 ? err : ErrorHotkeyAlreadyRegistered
                    };
                    _idToCommand[fallbackId] = binding.Command;
                    continue;
                }
            }

            slotBuffer[idx] = new ActiveSlot
            {
                Configured = binding,
                ActiveNativeId = 0,
                EffectiveModifiers = binding.Modifiers,
                EffectiveVirtualKey = binding.VirtualKey,
                State = HotkeyRegistrationState.Unavailable,
                LastError = err != 0 ? err : fallbackErr
            };
        }

        foreach (ActiveSlot? s in slotBuffer)
        {
            if (s is not null)
            {
                _slots.Add(s);
            }
        }

        UpdateReclaimTimerNoLock();
    }

    /// <summary>
    /// Attempts to reclaim any conflicted preferred hotkeys (e.g. Alt+Shift+D once Lyricify Lite.exe closes).
    /// Binds preferred BEFORE releasing fallback so there is never an unprotected window.
    /// </summary>
    public bool TryReclaimConflictedHotkeys()
    {
        if (_disposed)
        {
            return false;
        }

        IReadOnlyList<HotkeyBindingStatus>? updatedSnapshot = null;
        bool anyReclaimed = _backend.InvokeOnHotkeyThread(() =>
        {
            lock (_gate)
            {
                if (_captureSuspendDepth > 0)
                {
                    return false;
                }

                bool changed = false;
                foreach (ActiveSlot slot in _slots)
                {
                    if (slot.State == HotkeyRegistrationState.RegisteredPreferred)
                    {
                        continue;
                    }

                    int candidateId = AllocateIdNoLock();
                    if (_backend.TryRegister(candidateId, slot.Configured.Modifiers, slot.Configured.VirtualKey, out int err))
                    {
                        if (slot.ActiveNativeId != 0)
                        {
                            _backend.Unregister(slot.ActiveNativeId);
                            _idToCommand.Remove(slot.ActiveNativeId);
                        }

                        slot.ActiveNativeId = candidateId;
                        slot.EffectiveModifiers = slot.Configured.Modifiers;
                        slot.EffectiveVirtualKey = slot.Configured.VirtualKey;
                        slot.State = HotkeyRegistrationState.RegisteredPreferred;
                        slot.LastError = 0;
                        _idToCommand[candidateId] = slot.Configured.Command;
                        changed = true;
                    }
                    else if (slot.State == HotkeyRegistrationState.Unavailable)
                    {
                        (HotModifiers fallbackMods, int fallbackVk) = ComputeFallbackChord(slot.Configured);
                        int fbId = AllocateIdNoLock();
                        bool hasDistinctFallback = fallbackMods != slot.Configured.Modifiers || fallbackVk != slot.Configured.VirtualKey;
                        if (hasDistinctFallback &&
                            _backend.TryRegister(fbId, fallbackMods, fallbackVk, out _))
                        {
                            slot.ActiveNativeId = fbId;
                            slot.EffectiveModifiers = fallbackMods;
                            slot.EffectiveVirtualKey = fallbackVk;
                            slot.State = HotkeyRegistrationState.FallbackActive;
                            slot.LastError = err;
                            _idToCommand[fbId] = slot.Configured.Command;
                            changed = true;
                        }
                    }
                }

                UpdateReclaimTimerNoLock();
                if (changed)
                {
                    updatedSnapshot = SnapshotStatusesNoLock();
                }

                return changed;
            }
        });

        if (anyReclaimed && updatedSnapshot is not null)
        {
            StatusChanged?.Invoke(updatedSnapshot);
        }

        return anyReclaimed;
    }

    public static (HotModifiers Modifiers, int VirtualKey) ComputeFallbackChord(HotkeyBinding preferred)
    {
        ArgumentNullException.ThrowIfNull(preferred);

        // Avoid Ctrl+Shift+D (VS Code Run & Debug) and Ctrl+Shift+R (Browser Hard Reload).
        // Use Alt+Shift+L for ToggleVisible and Alt+Shift+F5 for RefreshLyrics.
        if (preferred.Command == AppCommandKind.ToggleVisible)
        {
            const HotModifiers altShift = HotModifiers.Alt | HotModifiers.Shift;
            if (preferred.Modifiers != altShift || preferred.VirtualKey != VkL)
            {
                return (altShift, VkL);
            }
            return (HotModifiers.Control | HotModifiers.Alt | HotModifiers.Shift, VkL);
        }

        if (preferred.Command == AppCommandKind.RefreshLyrics)
        {
            const HotModifiers altShift = HotModifiers.Alt | HotModifiers.Shift;
            if (preferred.Modifiers != altShift || preferred.VirtualKey != VkF5)
            {
                return (altShift, VkF5);
            }
            return (HotModifiers.Control | HotModifiers.Alt | HotModifiers.Shift, VkF5);
        }

        const HotModifiers tripleMods = HotModifiers.Control | HotModifiers.Alt | HotModifiers.Shift;
        if (preferred.Modifiers != tripleMods)
        {
            return (tripleMods, preferred.VirtualKey);
        }

        return (HotModifiers.Alt | HotModifiers.Shift, VkF5);
    }

    private void OnBackendHotkeyPressed(int id)
    {
        AppCommandKind? commandKind = null;
        lock (_gate)
        {
            if (_idToCommand.TryGetValue(id, out AppCommandKind found))
            {
                commandKind = found;
            }
        }

        if (commandKind.HasValue)
        {
            CommandTriggered?.Invoke(new AppCommand(commandKind.Value));
        }
    }

    private int AllocateIdNoLock()
    {
        for (int attempt = 0; attempt < MaxWin32HotkeyId; attempt++)
        {
            _nextId = _nextId >= MaxWin32HotkeyId ? MinWin32HotkeyId : _nextId + 1;
            if (!_idToCommand.ContainsKey(_nextId))
            {
                return _nextId;
            }
        }

        throw new InvalidOperationException("Exhausted Win32 RegisterHotKey application ID range (1..0xBFFF).");
    }

    private void UnregisterAllNoLock()
    {
        foreach (ActiveSlot slot in _slots)
        {
            if (slot.ActiveNativeId != 0)
            {
                _backend.Unregister(slot.ActiveNativeId);
            }
        }
        _slots.Clear();
        _idToCommand.Clear();
    }

    private void UpdateReclaimTimerNoLock()
    {
        bool hasConflicts = _captureSuspendDepth == 0 && _slots.Any(s => s.State != HotkeyRegistrationState.RegisteredPreferred);
        if (!hasConflicts)
        {
            _reclaimTimer?.Dispose();
            _reclaimTimer = null;
            return;
        }

        if (_reclaimTimer is null && _reclaimInterval > TimeSpan.Zero && _reclaimInterval != Timeout.InfiniteTimeSpan)
        {
            _reclaimTimer = new System.Threading.Timer(_ =>
            {
                try { TryReclaimConflictedHotkeys(); } catch { }
            }, null, _reclaimInterval, _reclaimInterval);
        }
    }

    private List<HotkeyBindingStatus> SnapshotStatusesNoLock() =>
        _slots.Select(ToStatus).ToList();

    private static HotkeyBindingStatus ToStatus(ActiveSlot slot) =>
        new(
            slot.Configured.Command,
            slot.Configured.Modifiers,
            slot.Configured.VirtualKey,
            slot.EffectiveModifiers,
            slot.EffectiveVirtualKey,
            slot.State,
            slot.LastError);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _backend.HotkeyPressed -= OnBackendHotkeyPressed;
        CommandTriggered = null;
        StatusChanged = null;

        lock (_gate)
        {
            _reclaimTimer?.Dispose();
            _reclaimTimer = null;
        }

        try
        {
            _backend.InvokeOnHotkeyThread(() =>
            {
                lock (_gate)
                {
                    UnregisterAllNoLock();
                }
                return true;
            });
        }
        catch
        {
            // Ignore shutdown teardown race if message window already destroyed.
        }
    }
}
