#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sill.App.Hotkeys;
using Sill.Contracts;
using Xunit;

namespace Sill.App.Tests;

public sealed class GlobalHotkeyManagerTests
{
    private sealed class FakeHotkeyBackend : IWin32HotkeyBackend
    {
        private readonly HashSet<(HotModifiers Mods, int Vk)> _externallyOccupied = new();
        private readonly Dictionary<int, (HotModifiers Mods, int Vk)> _ourRegistrations = new();

        public event Action<int>? HotkeyPressed;
        public IReadOnlyDictionary<int, (HotModifiers Mods, int Vk)> ActiveRegistrations => _ourRegistrations;

        public void OccupyExternally(HotModifiers mods, int vk) => _externallyOccupied.Add((mods, vk));
        public void ReleaseExternally(HotModifiers mods, int vk) => _externallyOccupied.Remove((mods, vk));

        public bool TryRegister(int id, HotModifiers modifiers, int virtualKey, out int win32Error)
        {
            if (id < GlobalHotkeyManager.MinWin32HotkeyId || id > GlobalHotkeyManager.MaxWin32HotkeyId)
            {
                win32Error = 87; // ERROR_INVALID_PARAMETER (Win32 reserves 0xC000..0xFFFF for GlobalAddAtom)
                return false;
            }

            if (_externallyOccupied.Contains((modifiers, virtualKey)) ||
                _ourRegistrations.Values.Any(v => v == (modifiers, virtualKey)))
            {
                win32Error = GlobalHotkeyManager.ErrorHotkeyAlreadyRegistered; // 1409
                return false;
            }

            _ourRegistrations[id] = (modifiers, virtualKey);
            win32Error = 0;
            return true;
        }

        public void Unregister(int id) => _ourRegistrations.Remove(id);

        public T InvokeOnHotkeyThread<T>(Func<T> action) => action();

        public void SimulatePress(HotModifiers mods, int vk)
        {
            foreach (var kvp in _ourRegistrations.ToArray())
            {
                if (kvp.Value == (mods, vk))
                {
                    HotkeyPressed?.Invoke(kvp.Key);
                }
            }
        }

        public void Dispose()
        {
            HotkeyPressed = null;
            _ourRegistrations.Clear();
        }
    }

    [Fact]
    public void HotkeyManager_UsesVsCodeSafeFallbackOn1409AndReclaimsPreferredWhenLyricifyExits()
    {
        using var backend = new FakeHotkeyBackend();
        // Simulate Lyricify Lite.exe holding Alt+Shift+D (0x44) and Alt+Shift+R (0x52)
        backend.OccupyExternally(HotModifiers.Alt | HotModifiers.Shift, 0x44);
        backend.OccupyExternally(HotModifiers.Alt | HotModifiers.Shift, 0x52);

        using var manager = new GlobalHotkeyManager(backend, reclaimInterval: Timeout.InfiniteTimeSpan);
        var triggered = new List<AppCommandKind>();
        int statusEvents = 0;
        manager.CommandTriggered += cmd => triggered.Add(cmd.Kind);
        manager.StatusChanged += _ => statusEvents++;

        IReadOnlyList<HotkeyBindingStatus> initial = manager.ApplyBindings(AppSettings.CreateDefault().Hotkeys);
        Assert.Equal(1, statusEvents);
        Assert.Equal(2, initial.Count);

        // Must NEVER hijack VS Code's Ctrl+Shift+D or Browser's Ctrl+Shift+R!
        Assert.DoesNotContain((HotModifiers.Control | HotModifiers.Shift, 0x44), backend.ActiveRegistrations.Values);
        Assert.DoesNotContain((HotModifiers.Control | HotModifiers.Shift, 0x52), backend.ActiveRegistrations.Values);

        HotkeyBindingStatus toggleStatus = initial.Single(s => s.Command == AppCommandKind.ToggleVisible);
        Assert.Equal(HotkeyRegistrationState.FallbackActive, toggleStatus.State);
        Assert.Equal(GlobalHotkeyManager.ErrorHotkeyAlreadyRegistered, toggleStatus.LastWin32Error);
        Assert.Equal(HotModifiers.Alt | HotModifiers.Shift, toggleStatus.EffectiveModifiers);
        Assert.Equal(GlobalHotkeyManager.VkL, toggleStatus.EffectiveVirtualKey);
        Assert.Equal("Alt+Shift+L · 原 Alt+Shift+D 被占用", toggleStatus.FormatTrayLabelSuffix());

        HotkeyBindingStatus refreshStatus = initial.Single(s => s.Command == AppCommandKind.RefreshLyrics);
        Assert.Equal(HotkeyRegistrationState.FallbackActive, refreshStatus.State);
        Assert.Equal(HotModifiers.Alt | HotModifiers.Shift, refreshStatus.EffectiveModifiers);
        Assert.Equal(GlobalHotkeyManager.VkF5, refreshStatus.EffectiveVirtualKey);
        Assert.Equal("Alt+Shift+F5 · 原 Alt+Shift+R 被占用", refreshStatus.FormatTrayLabelSuffix());

        // Pressing conflict-free fallback Alt+Shift+L & Alt+Shift+F5 works while Lyricify is still running
        backend.SimulatePress(HotModifiers.Alt | HotModifiers.Shift, GlobalHotkeyManager.VkL);
        backend.SimulatePress(HotModifiers.Alt | HotModifiers.Shift, GlobalHotkeyManager.VkF5);
        Assert.Equal(new[] { AppCommandKind.ToggleVisible, AppCommandKind.RefreshLyrics }, triggered);

        // Reclaim while Lyricify still holds Alt+Shift+D should return false and keep fallback alive
        Assert.False(manager.TryReclaimConflictedHotkeys());
        Assert.Contains((HotModifiers.Alt | HotModifiers.Shift, GlobalHotkeyManager.VkL), backend.ActiveRegistrations.Values);

        // Now simulate Lyricify Lite.exe closing and releasing Alt+Shift+D & Alt+Shift+R
        backend.ReleaseExternally(HotModifiers.Alt | HotModifiers.Shift, 0x44);
        backend.ReleaseExternally(HotModifiers.Alt | HotModifiers.Shift, 0x52);

        Assert.True(manager.TryReclaimConflictedHotkeys());
        Assert.Equal(2, statusEvents);

        // Fallback Alt+Shift+L is cleanly released and preferred Alt+Shift+D is now active!
        Assert.DoesNotContain((HotModifiers.Alt | HotModifiers.Shift, GlobalHotkeyManager.VkL), backend.ActiveRegistrations.Values);
        Assert.Contains((HotModifiers.Alt | HotModifiers.Shift, 0x44), backend.ActiveRegistrations.Values);

        HotkeyBindingStatus reclaimedToggle = manager.GetStatusFor(AppCommandKind.ToggleVisible)!;
        Assert.Equal(HotkeyRegistrationState.RegisteredPreferred, reclaimedToggle.State);
        Assert.Equal("Alt+Shift+D", reclaimedToggle.FormatTrayLabelSuffix());

        backend.SimulatePress(HotModifiers.Alt | HotModifiers.Shift, 0x52);
        Assert.Equal(new[] { AppCommandKind.ToggleVisible, AppCommandKind.RefreshLyrics, AppCommandKind.RefreshLyrics }, triggered);
    }

    [Fact]
    public void HotkeyIdAllocator_WrapsWithinWin32AppRangeAndSkipsActiveSlotIds()
    {
        using var backend = new FakeHotkeyBackend();
        // Occupy Alt+Shift+R initially so slot 2 enters fallback and triggers a later reclaim across 0xBFFF wrap
        backend.OccupyExternally(HotModifiers.Alt | HotModifiers.Shift, 0x52);

        using var manager = new GlobalHotkeyManager(
            backend,
            reclaimInterval: Timeout.InfiniteTimeSpan,
            initialIdSeed: GlobalHotkeyManager.MaxWin32HotkeyId - 1);

        manager.ApplyBindings(AppSettings.CreateDefault().Hotkeys);

        // First slot took 0xBFFF (49151); second slot tried preferred on wrapped ID 1 (1409) and registered fallback on ID 2
        Assert.All(backend.ActiveRegistrations.Keys, id =>
            Assert.InRange(id, GlobalHotkeyManager.MinWin32HotkeyId, GlobalHotkeyManager.MaxWin32HotkeyId));
        Assert.Contains(GlobalHotkeyManager.MaxWin32HotkeyId, backend.ActiveRegistrations.Keys);
        Assert.Contains(2, backend.ActiveRegistrations.Keys);

        // Release Alt+Shift+R and reclaim: allocates ID 3 cleanly while keeping 0xBFFF untouched
        backend.ReleaseExternally(HotModifiers.Alt | HotModifiers.Shift, 0x52);
        Assert.True(manager.TryReclaimConflictedHotkeys());
        Assert.Equal(2, backend.ActiveRegistrations.Count);
        Assert.Contains(GlobalHotkeyManager.MaxWin32HotkeyId, backend.ActiveRegistrations.Keys);
        Assert.Contains(3, backend.ActiveRegistrations.Keys);
        Assert.All(backend.ActiveRegistrations.Keys, id =>
            Assert.InRange(id, GlobalHotkeyManager.MinWin32HotkeyId, GlobalHotkeyManager.MaxWin32HotkeyId));
    }
}
