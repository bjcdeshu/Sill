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

        string keyLabel = virtualKey switch
        {
            >= 0x41 and <= 0x5A => ((char)virtualKey).ToString(),
            >= 0x30 and <= 0x39 => ((char)virtualKey).ToString(),
            >= 0x70 and <= 0x87 => $"F{virtualKey - 0x6F}",
            0x20 => "Space",
            _ => $"0x{virtualKey:X2}"
        };
        parts.Add(keyLabel);
        return string.Join("+", parts);
    }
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

    private readonly IWin32HotkeyBackend _backend;
    private readonly TimeSpan _reclaimInterval;
    private readonly object _gate = new();
    private readonly List<ActiveSlot> _slots = new();
    private readonly Dictionary<int, AppCommandKind> _idToCommand = new();
    private System.Threading.Timer? _reclaimTimer;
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

    public IReadOnlyList<HotkeyBindingStatus> ApplyBindings(IReadOnlyList<HotkeyBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        IReadOnlyList<HotkeyBindingStatus> snapshot = _backend.InvokeOnHotkeyThread(() =>
        {
            lock (_gate)
            {
                UnregisterAllNoLock();

                foreach (HotkeyBinding binding in bindings)
                {
                    if (binding.Modifiers == HotModifiers.None || binding.VirtualKey <= 0)
                    {
                        continue;
                    }

                    int preferredId = AllocateIdNoLock();
                    if (_backend.TryRegister(preferredId, binding.Modifiers, binding.VirtualKey, out int err))
                    {
                        var slot = new ActiveSlot
                        {
                            Configured = binding,
                            ActiveNativeId = preferredId,
                            EffectiveModifiers = binding.Modifiers,
                            EffectiveVirtualKey = binding.VirtualKey,
                            State = HotkeyRegistrationState.RegisteredPreferred,
                            LastError = 0
                        };
                        _slots.Add(slot);
                        _idToCommand[preferredId] = binding.Command;
                        continue;
                    }

                    // Handle ERROR_HOTKEY_ALREADY_REGISTERED (1409) gracefully with VS Code/browser-safe fallback
                    (HotModifiers fallbackMods, int fallbackVk) = ComputeFallbackChord(binding);
                    int fallbackId = AllocateIdNoLock();
                    int fallbackErr = 0;
                    bool hasDistinctFallback = fallbackMods != binding.Modifiers || fallbackVk != binding.VirtualKey;
                    if (hasDistinctFallback &&
                        _backend.TryRegister(fallbackId, fallbackMods, fallbackVk, out fallbackErr))
                    {
                        var slot = new ActiveSlot
                        {
                            Configured = binding,
                            ActiveNativeId = fallbackId,
                            EffectiveModifiers = fallbackMods,
                            EffectiveVirtualKey = fallbackVk,
                            State = HotkeyRegistrationState.FallbackActive,
                            LastError = err != 0 ? err : ErrorHotkeyAlreadyRegistered
                        };
                        _slots.Add(slot);
                        _idToCommand[fallbackId] = binding.Command;
                    }
                    else
                    {
                        _slots.Add(new ActiveSlot
                        {
                            Configured = binding,
                            ActiveNativeId = 0,
                            EffectiveModifiers = binding.Modifiers,
                            EffectiveVirtualKey = binding.VirtualKey,
                            State = HotkeyRegistrationState.Unavailable,
                            LastError = err != 0 ? err : fallbackErr
                        });
                    }
                }

                UpdateReclaimTimerNoLock();
                return SnapshotStatusesNoLock();
            }
        });

        StatusChanged?.Invoke(snapshot);
        return snapshot;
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
        bool hasConflicts = _slots.Any(s => s.State != HotkeyRegistrationState.RegisteredPreferred);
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
