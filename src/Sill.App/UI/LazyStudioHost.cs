#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Sill.App.Hotkeys;
using Sill.App.Services;

namespace Sill.App.UI;

public enum StudioInitialTab
{
    Appearance = 0,
    LyricsAndMotion = 1,
    PlayersAndFiltering = 2,
    HotkeysAndBehavior = 3,
    SearchAndMigration = 4,
    About = 5
}

/// <summary>
/// Strictly lazy-loaded host for the WinShun-styled dark Settings &amp; Lyric Search Studio.
/// Zero WPF types are JIT-loaded while Sill runs quietly in the background tray; when opened,
/// runs on an isolated STA Dispatcher thread and tears down 100% of UI objects on close.
/// </summary>
public sealed class LazyStudioHost : IDisposable
{
    private readonly SceneCoordinator _coordinator;
    private readonly GlobalHotkeyManager _hotkeyManager;
    private readonly object _gate = new();
    private Action<StudioInitialTab>? _activateExistingCallback;
    private Action? _closeExistingCallback;
    private Thread? _activeStudioThread;
    private bool _disposed;

    public LazyStudioHost(SceneCoordinator coordinator, GlobalHotkeyManager hotkeyManager)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _hotkeyManager = hotkeyManager ?? throw new ArgumentNullException(nameof(hotkeyManager));
    }

    public bool IsStudioOpen
    {
        get
        {
            lock (_gate)
            {
                return _activeStudioThread is { IsAlive: true };
            }
        }
    }

    public void OpenSettings() => OpenStudio(StudioInitialTab.Appearance);

    public void OpenLyricSearch() => OpenStudio(StudioInitialTab.SearchAndMigration);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OpenStudio(StudioInitialTab initialTab)
    {
        Action<StudioInitialTab>? existingActivator = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_activeStudioThread is { IsAlive: true } && _activateExistingCallback is not null)
            {
                existingActivator = _activateExistingCallback;
            }
            else
            {
                var thread = new Thread(() => RunIsolatedWpfDispatcherLoop(initialTab))
                {
                    Name = "Sill.LazyStudio.STA",
                    IsBackground = true
                };
                thread.SetApartmentState(ApartmentState.STA);
                _activeStudioThread = thread;
                thread.Start();
                return;
            }
        }

        try
        {
            existingActivator.Invoke(initialTab);
        }
        catch
        {
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RunIsolatedWpfDispatcherLoop(StudioInitialTab initialTab)
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        SettingsStudioWindow? window = null;
        try
        {
            window = new SettingsStudioWindow(_coordinator, _hotkeyManager, initialTab);

            lock (_gate)
            {
                if (_disposed)
                {
                    window.DisposeBindings();
                    return;
                }

                _activateExistingCallback = tab =>
                {
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (window is not null && window.IsLoaded)
                        {
                            window.SelectTab(tab);
                            if (window.WindowState == System.Windows.WindowState.Minimized)
                            {
                                window.WindowState = System.Windows.WindowState.Normal;
                            }
                            window.Activate();
                        }
                    }));
                };

                _closeExistingCallback = () =>
                {
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { window?.Close(); } catch { }
                    }));
                };
            }

            window.Closed += (_, _) =>
            {
                try { window.DisposeBindings(); } catch { }
                dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
            };

            window.Show();
            window.Activate();
            System.Windows.Threading.Dispatcher.Run();
        }
        finally
        {
            lock (_gate)
            {
                _activateExistingCallback = null;
                _closeExistingCallback = null;
                _activeStudioThread = null;
            }

            window = null;
            // Reclaim transient WPF visual tree allocations once closed so resident background RAM stays low
            GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
        }
    }

    public void Dispose()
    {
        Action? closeAction;
        Thread? threadToJoin;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            closeAction = _closeExistingCallback;
            threadToJoin = _activeStudioThread;
        }

        try { closeAction?.Invoke(); } catch { }
        if (threadToJoin is { IsAlive: true })
        {
            try { threadToJoin.Join(TimeSpan.FromSeconds(1.5)); } catch { }
        }
    }
}
