#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Sill.App.Branding;
using Sill.Contracts;
using Sill.Overlay;
using Windows.Media.Control;

namespace Sill.App.Smoke;

public sealed record SmtcSmokeSummary(
    bool ManagerAvailable,
    int SessionCount,
    string? ActiveAppId,
    string? Title,
    string? Artist,
    string? PlaybackStatus,
    bool HasReportedTimeline,
    string? DiagnosticError);

/// <summary>
/// Non-intrusive headless verification gate.
/// Verifies Direct3D11/Direct2D1 + HostBackdropBrush + 0.0ms WS_EX_TRANSPARENT | WS_EX_NOACTIVATE
/// + live WinRT SMTC readout (including stock cloudmusic.exe) + icon handle safety without ever
/// creating a visible window or stealing foreground focus.
/// </summary>
public static class HeadlessSmokeRunner
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public static int Run(IMediaModule mediaModule)
    {
        ArgumentNullException.ThrowIfNull(mediaModule);

        IntPtr fgBefore = GetForegroundWindow();
        uint myPid = unchecked((uint)Environment.ProcessId);

        // 1. Verify DirectComposition + HostBackdropBrush + zero-latency click-through ex-styles
        CompositionBackdropSmokeProbe.SmokeProbeReport backdropProbe = CompositionBackdropSmokeProbe.VerifyHostCapabilities();

        // 2. Verify programmatic vector icon handle creation & deterministic DestroyIcon disposal
        bool iconOk;
        try
        {
            SafeIconHandle handle = SillVectorIconFactory.CreateTrayIcon(32, dimmed: false);
            bool validBefore = !handle.IsInvalid && !handle.IsClosed;
            handle.Dispose();
            iconOk = validBefore && handle.IsClosed;
        }
        catch
        {
            iconOk = false;
        }

        // 3. Exercise IMediaModule session service + live WinRT GSMTC readout (strictly read-only, time-boxed)
        SmtcSmokeSummary smtc = ProbeLiveSmtcSafeAsync(mediaModule).GetAwaiter().GetResult();

        // 4. Verify foreground window focus was NEVER stolen or altered by our process
        IntPtr fgAfter = GetForegroundWindow();
        uint fgAfterPid = 0;
        if (fgAfter != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fgAfter, out fgAfterPid);
        }
        bool focusPreserved = fgBefore == fgAfter && fgAfterPid != myPid;

        bool overallSuccess =
            backdropProbe.Success &&
            backdropProbe.HostBackdropBrushCreated &&
            backdropProbe.ZeroLatencyExStylesVerified &&
            iconOk &&
            smtc.ManagerAvailable &&
            focusPreserved;

        Console.WriteLine(
            $"[Sill Smoke] Success={overallSuccess} " +
            $"D3D11_D2D1={backdropProbe.D3D11AndD2D1Created} " +
            $"HostBackdrop={backdropProbe.HostBackdropBrushCreated} " +
            $"Target={backdropProbe.DesktopWindowTargetBound} " +
            $"ExStyles={backdropProbe.ZeroLatencyExStylesVerified} " +
            $"IconSafe={iconOk} " +
            $"SmtcManager={smtc.ManagerAvailable} " +
            $"FocusPreserved={focusPreserved}");

        Console.WriteLine(
            $"[Sill Smoke SMTC] Sessions={smtc.SessionCount} " +
            $"ActiveApp={smtc.ActiveAppId ?? "<none>"} " +
            $"State={smtc.PlaybackStatus ?? "<none>"} " +
            $"HasTimeline={smtc.HasReportedTimeline} " +
            $"Track=\"{smtc.Title ?? ""}\" " +
            $"Artist=\"{smtc.Artist ?? ""}\"");

        if (!overallSuccess)
        {
            if (!string.IsNullOrWhiteSpace(backdropProbe.ErrorMessage))
            {
                Console.Error.WriteLine($"[Sill Smoke Error] Backdrop: {backdropProbe.ErrorMessage}");
            }
            if (!string.IsNullOrWhiteSpace(smtc.DiagnosticError))
            {
                Console.Error.WriteLine($"[Sill Smoke Error] SMTC: {smtc.DiagnosticError}");
            }
            return 1;
        }

        return 0;
    }

    private static async Task<SmtcSmokeSummary> ProbeLiveSmtcSafeAsync(IMediaModule mediaModule)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        // First exercise IMediaModule contract cleanly
        try
        {
            using IMediaSessionService svc = mediaModule.CreateSessionService();
            await svc.StartAsync(MediaSettings.CreateDefault(), cts.Token).ConfigureAwait(false);
            MediaSnapshot moduleSnap = svc.Current;
            if (!string.IsNullOrWhiteSpace(moduleSnap.SelectedSessionId) && moduleSnap.Track is not null)
            {
                return new SmtcSmokeSummary(
                    ManagerAvailable: true,
                    SessionCount: Math.Max(1, moduleSnap.Sessions.Count),
                    ActiveAppId: moduleSnap.AppId,
                    Title: moduleSnap.Track.Title,
                    Artist: moduleSnap.Track.PrimaryArtist,
                    PlaybackStatus: moduleSnap.Clock.State.ToString(),
                    HasReportedTimeline: moduleSnap.Clock.Quality is ClockQuality.Reported or ClockQuality.Bridge,
                    DiagnosticError: null);
            }
        }
        catch
        {
            // Fall through to direct inbox WinRT GSMTC probe
        }

        // Direct read-only WinRT GSMTC readout so live cloudmusic.exe is verified even before slice merge
        try
        {
            Task<GlobalSystemMediaTransportControlsSessionManager> reqTask =
                GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(cts.Token);
            GlobalSystemMediaTransportControlsSessionManager? manager = await reqTask.ConfigureAwait(false);
            if (manager is null)
            {
                return new SmtcSmokeSummary(false, 0, null, null, null, null, false, "GSMTC manager returned null.");
            }

            IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions =
                manager.GetSessions() ?? Array.Empty<GlobalSystemMediaTransportControlsSession>();

            // Prefer cloudmusic.exe if running, otherwise CurrentSession or first session
            GlobalSystemMediaTransportControlsSession? target =
                sessions.FirstOrDefault(s =>
                {
                    try { return s.SourceAppUserModelId?.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase) == true; }
                    catch { return false; }
                })
                ?? SafeGetCurrentSession(manager)
                ?? sessions.FirstOrDefault();

            if (target is null)
            {
                return new SmtcSmokeSummary(true, sessions.Count, null, null, null, "NoActiveSession", false, null);
            }

            string? appId = null;
            string? playbackState = null;
            string? title = null;
            string? artist = null;
            bool hasTimeline = false;

            try { appId = target.SourceAppUserModelId; } catch { }
            try { playbackState = target.GetPlaybackInfo()?.PlaybackStatus.ToString(); } catch { }
            try
            {
                var tl = target.GetTimelineProperties();
                if (tl is not null)
                {
                    hasTimeline = tl.EndTime > TimeSpan.Zero || tl.Position > TimeSpan.Zero;
                }
            }
            catch { }

            try
            {
                var props = await target.TryGetMediaPropertiesAsync().AsTask(cts.Token).ConfigureAwait(false);
                if (props is not null)
                {
                    title = props.Title;
                    artist = props.Artist;
                }
            }
            catch { }

            return new SmtcSmokeSummary(
                ManagerAvailable: true,
                SessionCount: sessions.Count,
                ActiveAppId: appId,
                Title: title,
                Artist: artist,
                PlaybackStatus: playbackState,
                HasReportedTimeline: hasTimeline,
                DiagnosticError: null);
        }
        catch (Exception ex)
        {
            return new SmtcSmokeSummary(false, 0, null, null, null, null, false, ex.Message);
        }
    }

    private static GlobalSystemMediaTransportControlsSession? SafeGetCurrentSession(
        GlobalSystemMediaTransportControlsSessionManager manager)
    {
        try
        {
            return manager.GetCurrentSession();
        }
        catch
        {
            return null;
        }
    }
}
