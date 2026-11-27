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
/// Guards against rapid double-open races during startup and reopen-during-close transitions.
/// </summary>
public sealed class LazyStudioHost : IDisposable
{
    private readonly SceneCoordinator _coordinator;
    private readonly GlobalHotkeyManager _hotkeyManager;
    private readonly bool _headlessTestMode;
    private readonly object _gate = new();
    private Action<StudioInitialTab>? _activateExistingCallback;
    private Action? _closeExistingCallback;
    private Func<StudioInitialTab>? _readCurrentTabCallback;
    private Thread? _activeStudioThread;
    private StudioInitialTab _pendingInitialTab;
    private int _spawnedThreadCount;
    private bool _isWindowClosing;
    private bool _reopenRequestedAfterClose;
    private bool _disposed;

    public LazyStudioHost(SceneCoordinator coordinator, GlobalHotkeyManager hotkeyManager, bool headlessTestMode = false)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _hotkeyManager = hotkeyManager ?? throw new ArgumentNullException(nameof(hotkeyManager));
        _headlessTestMode = headlessTestMode;
    }

    public int SpawnedThreadCount => Volatile.Read(ref _spawnedThreadCount);

    public StudioInitialTab? CurrentTabSnapshot
    {
        get
        {
            Func<StudioInitialTab>? reader;
            lock (_gate)
            {
                reader = _readCurrentTabCallback;
            }
            try { return reader?.Invoke(); } catch { return null; }
        }
    }

    public bool IsStudioOpen
    {
        get
        {
            lock (_gate)
            {
                return _activeStudioThread is { IsAlive: true } && !_isWindowClosing;
            }
        }
    }

    public void OpenSettings() => OpenStudio(StudioInitialTab.Appearance);

    public void OpenLyricSearch() => OpenStudio(StudioInitialTab.SearchAndMigration);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void OpenStudio(StudioInitialTab initialTab)
    {
        Action<StudioInitialTab>? existingActivator = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _pendingInitialTab = initialTab;

            if (_activeStudioThread is { IsAlive: true })
            {
                if (_isWindowClosing)
                {
                    // Window is currently tearing down; queue seamless reopen once its Dispatcher exits
                    _reopenRequestedAfterClose = true;
                    return;
                }

                if (_activateExistingCallback is not null)
                {
                    existingActivator = _activateExistingCallback;
                }
                else
                {
                    // Existing STA thread is still constructing SettingsStudioWindow; it will read _pendingInitialTab
                    return;
                }
            }
            else
            {
                SpawnStudioThreadNoLock();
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

    private void SpawnStudioThreadNoLock()
    {
        _isWindowClosing = false;
        _reopenRequestedAfterClose = false;
        Interlocked.Increment(ref _spawnedThreadCount);
        var thread = new Thread(RunIsolatedWpfDispatcherLoop)
        {
            Name = "Sill.LazyStudio.STA",
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        _activeStudioThread = thread;
        thread.Start();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RunIsolatedWpfDispatcherLoop()
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
        SettingsStudioWindow? window = null;
        try
        {
            StudioInitialTab initialTab;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }
                initialTab = _pendingInitialTab;
            }

            window = new SettingsStudioWindow(_coordinator, _hotkeyManager, initialTab);

            StudioInitialTab postBuildTab;
            lock (_gate)
            {
                if (_disposed)
                {
                    window.DisposeBindings();
                    return;
                }

                postBuildTab = _pendingInitialTab;

                _activateExistingCallback = tab =>
                {
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (window is not null && (window.IsLoaded || _headlessTestMode))
                        {
                            window.SelectTab(tab);
                            if (!_headlessTestMode)
                            {
                                if (window.WindowState == System.Windows.WindowState.Minimized)
                                {
                                    window.WindowState = System.Windows.WindowState.Normal;
                                }
                                window.Activate();
                            }
                        }
                    }));
                };

                _readCurrentTabCallback = () => dispatcher.Invoke(() => window?.SelectedTab ?? StudioInitialTab.Appearance);

                _closeExistingCallback = () =>
                {
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_headlessTestMode)
                        {
                            lock (_gate)
                            {
                                _isWindowClosing = true;
                                _activateExistingCallback = null;
                                _closeExistingCallback = null;
                                _readCurrentTabCallback = null;
                            }
                            try { window?.DisposeBindings(); } catch { }
                            dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
                        }
                        else
                        {
                            try { window?.Close(); } catch { }
                        }
                    }));
                };
            }

            if (postBuildTab != initialTab)
            {
                window.SelectTab(postBuildTab);
            }

            window.Closed += (_, _) =>
            {
                lock (_gate)
                {
                    _isWindowClosing = true;
                    _activateExistingCallback = null;
                    _closeExistingCallback = null;
                    _readCurrentTabCallback = null;
                }

                try { window.DisposeBindings(); } catch { }
                dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
            };

            if (!_headlessTestMode)
            {
                window.Show();
                window.Activate();
            }
            System.Windows.Threading.Dispatcher.Run();
        }
        finally
        {
            lock (_gate)
            {
                _activateExistingCallback = null;
                _closeExistingCallback = null;
                _readCurrentTabCallback = null;
                _activeStudioThread = null;
                _isWindowClosing = false;

                if (!_disposed && _reopenRequestedAfterClose)
                {
                    SpawnStudioThreadNoLock();
                }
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
            _reopenRequestedAfterClose = false;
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
