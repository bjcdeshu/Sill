#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Sill.App.Hotkeys;
using Sill.App.Ipc;
using Sill.App.Platform;
using Sill.App.Services;
using Sill.App.Tray;
using Sill.App.UI;
using Sill.Contracts;

namespace Sill.App;

public static class SillApplicationHost
{
    public static int Run(
        IMediaModule mediaModule,
        ILyricsModule lyricsModule,
        IOverlayModule overlayModule,
        string? dataRootOverride)
    {
        ArgumentNullException.ThrowIfNull(mediaModule);
        ArgumentNullException.ThrowIfNull(lyricsModule);
        ArgumentNullException.ThrowIfNull(overlayModule);

        using var ipc = new SingleInstanceIpcService();
        if (!ipc.TryAcquirePrimaryInstance())
        {
            // Another primary Sill instance is already running; open its Settings Studio cleanly and exit.
            bool forwarded = ipc.TrySendCommandAsync(new AppCommand(AppCommandKind.OpenSettings), timeoutMs: 1500)
                .GetAwaiter()
                .GetResult();
            return forwarded ? 0 : 2;
        }

        System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);

        string dataRoot = ResolveDataRoot(dataRootOverride);
        Directory.CreateDirectory(dataRoot);

        using var startupCts = new CancellationTokenSource();
        using var messageWindow = new StaMessageWindow();
        using var hotkeyBackend = new Win32MessageWindowHotkeyBackend(messageWindow);
        using var hotkeyManager = new GlobalHotkeyManager(hotkeyBackend);
        using var coordinator = new SceneCoordinator(mediaModule, lyricsModule, overlayModule, dataRoot);
        using var studioHost = new LazyStudioHost(coordinator, hotkeyManager);
        using var trayController = new SystemTrayController(messageWindow, coordinator, hotkeyManager);

        object hotkeySyncLock = new();
        IReadOnlyList<HotkeyBinding>? appliedHotkeys = null;

        // Wire cross-component events
        ipc.CommandReceived += cmd => _ = coordinator.HandleCommandAsync(cmd);
        hotkeyManager.CommandTriggered += cmd => _ = coordinator.HandleCommandAsync(cmd);
        coordinator.SettingsChanged += updated =>
        {
            bool shouldRebind = false;
            lock (hotkeySyncLock)
            {
                if (appliedHotkeys is null || !appliedHotkeys.SequenceEqual(updated.Hotkeys))
                {
                    appliedHotkeys = updated.Hotkeys;
                    shouldRebind = true;
                }
            }

            if (shouldRebind)
            {
                hotkeyManager.ApplyBindings(updated.Hotkeys);
            }
        };
        coordinator.OpenSettingsRequested += () => studioHost.OpenSettings();
        coordinator.OpenLyricSearchRequested += () => studioHost.OpenLyricSearch();
        coordinator.QuitRequested += () => messageWindow.RequestQuit(0);
        messageWindow.SessionEnding += () => messageWindow.RequestQuit(0);

        // Kick off async startup on the STA message loop without blocking pump creation
        messageWindow.Post(async () =>
        {
            try
            {
                await coordinator.StartAsync(startupCts.Token).ConfigureAwait(true);
                IReadOnlyList<HotkeyBinding> initialHotkeys = coordinator.CurrentScene.Settings.Hotkeys;
                lock (hotkeySyncLock)
                {
                    appliedHotkeys = initialHotkeys;
                }
                hotkeyManager.ApplyBindings(initialHotkeys);
                trayController.Start();
                ipc.StartPipeServer();
            }
            catch
            {
                messageWindow.RequestQuit(1);
            }
        });

        try
        {
            return messageWindow.RunMessageLoop();
        }
        finally
        {
            try { startupCts.Cancel(); } catch { }
        }
    }

    public static int ForwardCliCommand(AppCommand command)
    {
        using var ipc = new SingleInstanceIpcService();
        bool sent = ipc.TrySendCommandAsync(command, timeoutMs: 1800).GetAwaiter().GetResult();
        if (!sent && command.Kind == AppCommandKind.Quit)
        {
            // Quitting an already-stopped instance is idempotent success.
            return 0;
        }
        return sent ? 0 : 2;
    }

    public static string ResolveDataRoot(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Sill");
    }
}
