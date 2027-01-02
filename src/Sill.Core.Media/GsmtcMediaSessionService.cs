#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Sill.Contracts;
using Windows.Foundation;
using Windows.Media.Control;

namespace Sill.Core.Media;

/// <summary>
/// Null/COMException-safe WinRT GSMTC media session manager with Music-First session filtering,
/// NetEase hybrid timeline estimation, cover art palette extraction, and reliable track transport.
/// </summary>
public sealed class GsmtcMediaSessionService : IMediaSessionService
{
    private const uint WM_APPCOMMAND = 0x0319;
    private const int APPCOMMAND_MEDIA_NEXTTRACK = 11;
    private const int APPCOMMAND_MEDIA_PREVIOUSTRACK = 12;
    private const int APPCOMMAND_MEDIA_STOP = 13;
    private const int APPCOMMAND_MEDIA_PLAY_PAUSE = 14;
    private const uint SMTO_NORMAL = 0x0000;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _refreshMutex = new(1, 1);
    private readonly Channel<bool> _wakeChannel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false
    });
    private readonly HybridTimelineClock _clock = new();
    private sealed record NetEaseTarget(string Session, TrackMetadata Track, PlayState State, double Rate);
    private readonly NetEaseSessionSource _netEase = new(new(), new());
    private volatile NetEaseTarget? _netEaseTarget;
    private NetEaseSample? _netEaseSample;
    private Task _netEasePoll = Task.CompletedTask;
    private readonly NetEaseUiaProgressProbe _netEaseProbe = new();
    private readonly Dictionary<string, SessionSubscription> _subscriptions = new(StringComparer.Ordinal);

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private MediaSettings _settings = MediaSettings.CreateDefault();
    private MediaSnapshot _current = MediaSnapshot.Empty;
    private long _generation;

    private readonly ArtworkSessionCache _artworkCache = new();
    private CancellationTokenSource? _artworkProbeCts;
    private TrackKey _probedDurationTrackKey = new(string.Empty);
    private long? _probedDurationMs;
    private (string SessionId, string TrackKey, PlayState State, long PosTicks, long EndTicks) _lastUntimestampedTimeline;

    private sealed record PendingPlaybackTransition(string? SessionId, long AtQpc);

    private CancellationTokenSource? _lifetimeCts;
    private Task? _backgroundLoopTask;
    private int _refreshRequested;
    private int _artworkReloadRequested;
    private PendingPlaybackTransition? _pendingTransition;
    private volatile bool _started;
    private volatile bool _disposed;

    public MediaSnapshot Current
    {
        get
        {
            lock (_stateLock)
            {
                return _current;
            }
        }
    }

    public event Action<MediaSnapshot>? Changed;

    public async Task StartAsync(MediaSettings settings, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateLock)
        {
            _settings = settings ?? MediaSettings.CreateDefault();
        }

        if (_started)
        {
            await RequestRefreshNowAsync(cancel).ConfigureAwait(false);
            return;
        }

        _lifetimeCts = new CancellationTokenSource();
        await TryEnsureManagerAsync(cancel).ConfigureAwait(false);
        await RefreshCoreAsync(forceArtworkReload: false, transitionQpc: 0, transitionSessionId: null, cancel).ConfigureAwait(false);

        _started = true;
        _backgroundLoopTask = Task.Run(() => RunBackgroundLoopAsync(_lifetimeCts.Token));
    }

    public async Task ConfigureAsync(MediaSettings settings, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateLock)
        {
            _settings = settings ?? MediaSettings.CreateDefault();
        }

        if (_started)
        {
            await RequestRefreshNowAsync(cancel).ConfigureAwait(false);
        }
    }

    public async Task<bool> ExecuteAsync(string sessionId, MediaCommand command, CancellationToken cancel)
    {
        if (_disposed || command is null)
        {
            return false;
        }

        await TryEnsureManagerAsync(cancel).ConfigureAwait(false);

        GlobalSystemMediaTransportControlsSession? targetSession = null;
        string? targetAppId = null;
        string? resolvedSessionId = null;
        long preGeneration;
        TrackKey? preTrackKey;

        bool isTargetingSelected;
        lock (_stateLock)
        {
            preGeneration = _generation;
            preTrackKey = _current.Track?.Key;

            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                if (!_subscriptions.TryGetValue(sessionId, out SessionSubscription? sub))
                {
                    // Explicit non-empty sessionId no longer exists — never route command to an unrelated player!
                    return false;
                }

                targetSession = sub.Session;
                targetAppId = sub.AppId;
                resolvedSessionId = sub.Id;
                isTargetingSelected = string.Equals(_current.SelectedSessionId, sub.Id, StringComparison.Ordinal);
            }
            else if (!string.IsNullOrWhiteSpace(_current.SelectedSessionId) &&
                     _subscriptions.TryGetValue(_current.SelectedSessionId, out SessionSubscription? selectedSub))
            {
                targetSession = selectedSub.Session;
                targetAppId = selectedSub.AppId;
                resolvedSessionId = selectedSub.Id;
                isTargetingSelected = true;
            }
            else
            {
                isTargetingSelected = false;
            }
        }

        if (targetSession is null)
        {
            targetSession = SafeGetCurrentSession(_manager);
            targetAppId = SafeGetAppId(targetSession);
        }

        if (targetSession is null)
        {
            return false;
        }

        bool succeeded = await TryExecuteSmtcCommandAsync(targetSession, command, cancel).ConfigureAwait(false);

        // Fallback for desktop HWND players (especially stock cloudmusic.exe OrpheusBrowserHost) if SMTC returns false
        if (!succeeded && command.Action is MediaAction.PlayPause or MediaAction.Next or MediaAction.Previous)
        {
            succeeded = TrySendBackgroundAppCommand(targetAppId, command.Action);
        }

        if (succeeded)
        {
            if (command.Action == MediaAction.Seek && command.PositionMs.HasValue && isTargetingSelected && preTrackKey is not null)
            {
                await _refreshMutex.WaitAsync(cancel).ConfigureAwait(false);
                try
                {
                    bool stillSameSelectedTarget;
                    lock (_stateLock)
                    {
                        stillSameSelectedTarget = !_disposed &&
                            string.Equals(_current.SelectedSessionId, resolvedSessionId, StringComparison.Ordinal) &&
                            Equals(_current.Track?.Key, preTrackKey);
                    }

                    if (stillSameSelectedTarget)
                    {
                        long prevRev = _clock.Current.Revision;
                        ClockAnchor updatedClock = _clock.OnExplicitSeek(preTrackKey, command.PositionMs.Value, Stopwatch.GetTimestamp());
                        if (updatedClock.Revision != prevRev)
                        {
                            PublishClockOnlyUpdate(updatedClock);
                        }
                    }
                }
                finally
                {
                    _refreshMutex.Release();
                }
            }

            // Trigger prompt coalesced SMTC re-polls (+75ms and +250ms) so track-skip metadata & cover art update immediately
            ScheduleFollowUpRefresh(reloadArtwork: command.Action is MediaAction.Next or MediaAction.Previous);
        }

        return succeeded;
    }

    public void NotifyExternalTrackDuration(TrackKey key, long inferredDurationMs)
    {
        if (_disposed || inferredDurationMs <= 0 || string.IsNullOrEmpty(key.Value))
        {
            return;
        }

        if (_clock.NotifyExternalDuration(key, inferredDurationMs, Stopwatch.GetTimestamp(), out ClockAnchor updatedAnchor))
        {
            PublishClockOnlyUpdate(updatedAnchor);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _started = false;
        _wakeChannel.Writer.TryComplete();

        try
        {
            _lifetimeCts?.Cancel();
        }
        catch
        {
            // Ignore cancellation races
        }

        try
        {
            _backgroundLoopTask?.Wait(millisecondsTimeout: 250);
        }
        catch
        {
            // Ignore shutdown exceptions
        }

        CancelArtworkProbes();
        DetachAllSubscriptions();
        _netEaseProbe.Dispose();
        _lifetimeCts?.Dispose();
        _refreshMutex.Dispose();
    }

    private async Task RunBackgroundLoopAsync(CancellationToken cancel)
    {
        long freq = Stopwatch.Frequency;
        long nextElogQpc = 0;
        long nextMaintenanceQpc = Stopwatch.GetTimestamp() + freq;
        long nextManagerRetryQpc = Stopwatch.GetTimestamp() + (freq * 2);

        try
        {
            while (!cancel.IsCancellationRequested)
            {
                long nowQpc = Stopwatch.GetTimestamp();
                if (nowQpc >= nextElogQpc && _netEaseTarget is { } target && _netEasePoll.IsCompleted)
                {
                    nextElogQpc = nowQpc + freq / 4;
                    // Neither bounded startup replay nor a locked SQLite database blocks SMTC refresh.
                    _netEasePoll = Task.Run(() => PollNetEaseAsync(target, cancel), cancel);
                }
                if (Volatile.Read(ref _refreshRequested) == 0 && nowQpc < nextMaintenanceQpc)
                {
                    long deadline = nextElogQpc > nowQpc ? Math.Min(nextMaintenanceQpc, nextElogQpc) : nextMaintenanceQpc;
                    int waitMs = (int)Math.Clamp((deadline - nowQpc) * 1000.0 / freq, 1.0, 250.0);
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    waitCts.CancelAfter(waitMs);
                    try
                    {
                        await _wakeChannel.Reader.WaitToReadAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                    {
                        // Periodic maintenance or retry deadline reached
                    }
                }

                while (_wakeChannel.Reader.TryRead(out _))
                {
                }

                cancel.ThrowIfCancellationRequested();
                nowQpc = Stopwatch.GetTimestamp();

                if (_manager is null && nowQpc >= nextManagerRetryQpc)
                {
                    nextManagerRetryQpc = nowQpc + (freq * 2);
                    await TryEnsureManagerAsync(cancel).ConfigureAwait(false);
                    Interlocked.Exchange(ref _refreshRequested, 1);
                }

                bool eventSignaled = Interlocked.Exchange(ref _refreshRequested, 0) != 0;
                PendingPlaybackTransition? pending = Interlocked.Exchange(ref _pendingTransition, null);
                long transitionQpc = pending?.AtQpc ?? 0;
                string? transitionSessionId = pending?.SessionId;

                // Run due 1Hz maintenance BEFORE else-if(eventSignaled) so bursty SMTC events can NEVER starve NetEase UIA probing!
                if (nowQpc >= nextMaintenanceQpc)
                {
                    nextMaintenanceQpc = Stopwatch.GetTimestamp() + freq;
                    await RunOneHertzMaintenanceAsync(transitionQpc, transitionSessionId, eventSignaled, cancel).ConfigureAwait(false);
                }
                else if (eventSignaled)
                {
                    await RefreshCoreAsync(forceArtworkReload: false, transitionQpc: transitionQpc, transitionSessionId: transitionSessionId, cancel).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose
        }
    }

    private async Task PollNetEaseAsync(NetEaseTarget target, CancellationToken cancel)
    {
        try
        {
            var sample = _netEase.Read(target.Track, target.Rate);
            await _refreshMutex.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                var latest = _netEaseTarget;
                var snapshot = Current;
                if (_disposed || latest == null || latest.Session != target.Session || latest.Track.Key != target.Track.Key ||
                    latest.Track.NativeRecordingSource != target.Track.NativeRecordingSource ||
                    snapshot.SelectedSessionId != target.Session || snapshot.Track?.Key != target.Track.Key ||
                    snapshot.Clock.Quality is ClockQuality.Reported or ClockQuality.Bridge) return;

                var previous = _netEaseSample;
                _netEaseSample = sample;
                if (sample == previous) return;
                var track = sample.Enrich(latest.Track);
                if (sample.Playback is { } p)
                {
                    if (previous?.Playback is not { } old || old.EventQpc != p.EventQpc ||
                        old.PlaybackInstanceId != p.PlaybackInstanceId || old.State != p.State ||
                        old.PositionMs != p.PositionMs || old.Rate != p.Rate || snapshot.Clock.Quality != ClockQuality.EventLog)
                    {
                        _clock.OnEventLogTimeline(track.Key, p.PlaybackInstanceId, p.State, p.PositionMs,
                            track.DurationMs, p.Rate, p.EventQpc, forceSnap: true);
                    }
                    else if (track.DurationMs is > 0 && track.DurationMs != snapshot.Track.DurationMs)
                    {
                        _clock.UpdateEventLogDuration(track.Key, track.DurationMs.Value);
                    }
                }
                else if (previous?.Playback != null)
                {
                    long now = Stopwatch.GetTimestamp();
                    _clock.ReleaseEventLog(now);
                    _clock.OnSmtcUpdate(track.Key, latest.State, null, null, latest.Rate, now);
                }

                PublishIfMeaningfullyChanged(target.Session, snapshot.AppId, track, snapshot.Cover,
                    _clock.Current, snapshot.Controls, snapshot.Sessions);
            }
            finally { _refreshMutex.Release(); }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    private async Task RunOneHertzMaintenanceAsync(long transitionQpc, string? transitionSessionId, bool forceRefresh, CancellationToken cancel)
    {
        MediaSnapshot snapshot;
        MediaSettings settings;
        lock (_stateLock)
        {
            snapshot = _current;
            settings = _settings;
        }

        // Refresh timeline properties if signaled, actively playing, or bound to a session
        if (forceRefresh || snapshot.Clock.State == PlayState.Playing || snapshot.SelectedSessionId is not null)
        {
            await RefreshCoreAsync(forceArtworkReload: false, transitionQpc: transitionQpc, transitionSessionId: transitionSessionId, cancel).ConfigureAwait(false);
            lock (_stateLock)
            {
                snapshot = _current;
            }
        }

        // Tier B: Shallow <=15ms MTA UIA probe ONLY for stock NetEase when Playing/Paused and EndTime == 0
        if (_netEasePoll.IsCompleted && settings.EnableNetEaseUiaProbe &&
            snapshot.Track is not null &&
            snapshot.AppId is not null &&
            WildcardMatcher.IsMatch(snapshot.AppId, "cloudmusic*") &&
            snapshot.Clock.State is PlayState.Playing or PlayState.Paused &&
            snapshot.Clock.Quality is ClockQuality.StopwatchAnchored or ClockQuality.Probed)
        {
            ProbedProgress? probed = await _netEaseProbe.TryProbeNetEaseAsync(
                trackToken: snapshot.Track.Key.Value,
                knownDurationMs: snapshot.Track.DurationMs ?? _clock.EffectiveDurationMs,
                cancel: cancel).ConfigureAwait(false);

            if (probed.HasValue && _clock.Current.Quality is ClockQuality.StopwatchAnchored or ClockQuality.Probed)
            {
                long prevRev = _clock.Current.Revision;
                ClockAnchor updated = _clock.OnProbedTimeline(
                    snapshot.Track.Key,
                    probed.Value.ElapsedMs,
                    probed.Value.TotalDurationMs,
                    Stopwatch.GetTimestamp(),
                    ClockQuality.Probed);

                long? probedDurationMs = probed.Value.TotalDurationMs is > 0 ? probed.Value.TotalDurationMs : null;
                PublishProbedTimelineAndDurationUpdate(snapshot.Track.Key, updated, prevRev, probedDurationMs);
            }
        }
    }

    private async Task TryEnsureManagerAsync(CancellationToken cancel)
    {
        if (_manager is not null)
        {
            return;
        }

        await _refreshMutex.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_manager is not null)
            {
                return;
            }

            GlobalSystemMediaTransportControlsSessionManager? mgr =
                await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(cancel).ConfigureAwait(false);

            if (mgr is not null)
            {
                mgr.SessionsChanged += OnManagerSessionsChanged;
                mgr.CurrentSessionChanged += OnManagerCurrentSessionChanged;
                _manager = mgr;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // GSMTC service may be temporarily unavailable in headless/sandbox environments; retry gracefully later
        }
        finally
        {
            _refreshMutex.Release();
        }
    }

    private async Task RequestRefreshNowAsync(CancellationToken cancel)
    {
        Interlocked.Exchange(ref _refreshRequested, 0);
        PendingPlaybackTransition? pending = Interlocked.Exchange(ref _pendingTransition, null);
        await RefreshCoreAsync(
            forceArtworkReload: false,
            transitionQpc: pending?.AtQpc ?? 0,
            transitionSessionId: pending?.SessionId,
            cancel).ConfigureAwait(false);
    }

    internal void SignalRefreshFromEventAtQpc(long eventQpc, string? sessionId = null, bool isPlaybackTransition = true)
    {
        if (_disposed)
        {
            return;
        }

        // Atomically record earliest unprocessed playback-state transition (sessionId + QPC bundled in one immutable reference)
        if (isPlaybackTransition && eventQpc > 0)
        {
            string? selectedId;
            lock (_stateLock)
            {
                selectedId = _current.SelectedSessionId;
            }

            if (sessionId is null || selectedId is null || string.Equals(sessionId, selectedId, StringComparison.Ordinal))
            {
                Interlocked.CompareExchange(ref _pendingTransition, new PendingPlaybackTransition(sessionId, eventQpc), null);
            }
        }

        Interlocked.Exchange(ref _refreshRequested, 1);
        _wakeChannel.Writer.TryWrite(true);
    }

    internal long ConsumePendingTransitionQpcForTests() =>
        Interlocked.Exchange(ref _pendingTransition, null)?.AtQpc ?? 0;

    internal bool ConsumeArtworkReloadRequestedForTests() =>
        Interlocked.Exchange(ref _artworkReloadRequested, 0) != 0;

    internal void SignalMediaPropertiesChanged(string? sessionId = null)
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Exchange(ref _artworkReloadRequested, 1);
        SignalRefreshFromEventAtQpc(0, sessionId: sessionId, isPlaybackTransition: false);
    }

    private void SignalWakeOnly() =>
        SignalRefreshFromEventAtQpc(0, sessionId: null, isPlaybackTransition: false);

    private void SignalPlaybackTransition(string sessionId) =>
        SignalRefreshFromEventAtQpc(Stopwatch.GetTimestamp(), sessionId: sessionId, isPlaybackTransition: true);

    private void CancelArtworkProbes()
    {
        CancellationTokenSource? old;
        lock (_stateLock)
        {
            old = _artworkProbeCts;
            _artworkProbeCts = null;
        }

        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private void ScheduleArtworkFollowUpProbes(TrackKey expectedKey, long startQpc)
    {
        CancelArtworkProbes();
        CancellationTokenSource? probeCts = null;
        lock (_stateLock)
        {
            if (_disposed || _lifetimeCts is null)
            {
                return;
            }

            probeCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _artworkProbeCts = probeCts;
        }

        CancellationToken token = probeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (int targetElapsedMs in ArtworkSessionCache.FollowUpArtworkProbeElapsedMs)
                {
                    double elapsedMs = (Stopwatch.GetTimestamp() - startQpc) * 1000.0 / Stopwatch.Frequency;
                    int delayMs = (int)Math.Ceiling(targetElapsedMs - elapsedMs);
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs, token).ConfigureAwait(false);
                    }

                    token.ThrowIfCancellationRequested();
                    lock (_stateLock)
                    {
                        if (_disposed || (_current.Track is not null && !Equals(_current.Track.Key, expectedKey)))
                        {
                            return;
                        }
                    }

                    SignalMediaPropertiesChanged();
                }
            }
            catch
            {
                // Expected when cancelled on fresh cover arrival, track switch, or dispose
            }
        }, token);
    }

    private void ScheduleFollowUpRefresh(bool reloadArtwork)
    {
        CancellationToken token = _lifetimeCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(75, token).ConfigureAwait(false);
                if (reloadArtwork) SignalMediaPropertiesChanged();
                else SignalWakeOnly();

                await Task.Delay(175, token).ConfigureAwait(false);
                if (reloadArtwork) SignalMediaPropertiesChanged();
                else SignalWakeOnly();
            }
            catch
            {
                // Ignore cancellation
            }
        }, token);
    }

    private async Task RefreshCoreAsync(bool forceArtworkReload, long transitionQpc, string? transitionSessionId, CancellationToken cancel)
    {
        if (_disposed)
        {
            return;
        }

        await _refreshMutex.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            GlobalSystemMediaTransportControlsSessionManager? mgr = _manager;
            if (mgr is null)
            {
                return;
            }

            // Consume pending MediaPropertiesChanged artwork-reload request BEFORE reading session MediaProperties
            // so any concurrent MediaPropertiesChanged firing mid-refresh re-arms _artworkReloadRequested for the next pass!
            bool effectiveForceArtworkReload = forceArtworkReload || Interlocked.Exchange(ref _artworkReloadRequested, 0) != 0;

            MediaSettings settings;
            string? prevSelectedId;
            TrackMetadata? prevTrack;
            PlayState prevPlayState;
            TrackKey prevProbedKey;
            long? prevProbedMs;
            lock (_stateLock)
            {
                settings = _settings;
                prevSelectedId = _current.SelectedSessionId;
                prevTrack = _current.Track;
                prevPlayState = _current.Clock.State;
                prevProbedKey = _probedDurationTrackKey;
                prevProbedMs = _probedDurationMs;
            }

            IReadOnlyList<GlobalSystemMediaTransportControlsSession> rawSessions = SafeGetSessions(mgr);
            GlobalSystemMediaTransportControlsSession? osCurrent = SafeGetCurrentSession(mgr);
            string? osCurrentAppId = SafeGetAppId(osCurrent);

            SyncSessionSubscriptions(rawSessions);

            var inspected = new List<InspectedSession>(rawSessions.Count);
            var summaries = new List<SessionSummary>(rawSessions.Count);
            var candidates = new List<SessionCandidate>(rawSessions.Count);

            foreach ((string sessionId, SessionSubscription sub) in SnapshotSubscriptions())
            {
                InspectedSession? info = await InspectSessionSafeAsync(
                    sessionId,
                    sub.Session,
                    osCurrent,
                    osCurrentAppId,
                    cancel).ConfigureAwait(false);

                if (info is null)
                {
                    continue;
                }

                inspected.Add(info.Value);

                if (SessionSelector.IsSessionAllowed(info.Value.AppId, info.Value.DisplayName, settings))
                {
                    summaries.Add(new SessionSummary(
                        SessionId: info.Value.SessionId,
                        AppId: info.Value.AppId,
                        DisplayName: info.Value.DisplayName,
                        State: info.Value.State,
                        HasReportedTimeline: info.Value.ReportedDurationMs.HasValue));
                }

                candidates.Add(new SessionCandidate(
                    SessionId: info.Value.SessionId,
                    AppId: info.Value.AppId,
                    DisplayName: info.Value.DisplayName,
                    State: info.Value.State,
                    HasTrackMetadata: info.Value.Track is not null,
                    HasReportedTimeline: info.Value.ReportedDurationMs.HasValue,
                    IsSystemCurrent: info.Value.IsSystemCurrent));
            }

            SessionCandidate? winner = SessionSelector.SelectBest(candidates, settings, prevSelectedId);
            long nowQpc = Stopwatch.GetTimestamp();

            if (winner is null)
            {
                _netEaseTarget = null;
                _netEaseSample = null;
                _clock.Reset();
                CancelArtworkProbes();
                _artworkCache.Reset();
                lock (_stateLock)
                {
                    _probedDurationTrackKey = new TrackKey(string.Empty);
                    _probedDurationMs = null;
                }

                PublishIfMeaningfullyChanged(
                    selectedSessionId: null,
                    appId: null,
                    track: null,
                    cover: null,
                    clock: _clock.Current,
                    controls: TransportCapabilities.None,
                    sessions: summaries);
                return;
            }

            InspectedSession selected = default;
            foreach (InspectedSession item in inspected)
            {
                if (string.Equals(item.SessionId, winner.Value.SessionId, StringComparison.Ordinal))
                {
                    selected = item;
                    break;
                }
            }

            TrackMetadata? effectiveTrack = selected.Track;
            if (effectiveTrack is not null)
            {
                if (!Equals(effectiveTrack.Key, prevProbedKey))
                {
                    lock (_stateLock)
                    {
                        if (Equals(_probedDurationTrackKey, prevProbedKey))
                        {
                            _probedDurationTrackKey = new TrackKey(string.Empty);
                            _probedDurationMs = null;
                        }
                    }
                }
                else if (effectiveTrack.DurationMs is null or <= 0 && prevProbedMs is > 0)
                {
                    effectiveTrack = effectiveTrack with { DurationMs = prevProbedMs };
                }
            }

            bool useNetEase = settings.EnableNetEaseUiaProbe && effectiveTrack != null &&
                selected.ReportedDurationMs == null && WildcardMatcher.IsMatch(selected.AppId, "cloudmusic*");
            if (!useNetEase || selected.SessionId != prevSelectedId || prevTrack?.Key != effectiveTrack?.Key ||
                _netEaseTarget?.Track.NativeRecordingSource != effectiveTrack?.NativeRecordingSource)
            {
                _netEaseSample = null;
                _clock.ReleaseEventLog(nowQpc);
            }
            _netEaseTarget = useNetEase ? new(selected.SessionId, effectiveTrack!, selected.State, selected.PlaybackRate) : null;
            if (_netEaseSample != null && effectiveTrack != null) effectiveTrack = _netEaseSample.Enrich(effectiveTrack);

            TrackKey key = effectiveTrack?.Key ?? new TrackKey(string.Empty);
            double? effectiveReportedPositionMs = selected.ReportedPositionMs;

            if (effectiveReportedPositionMs.HasValue && !selected.HasValidLastUpdatedTimestamp)
            {
                var stamp = (selected.SessionId, key.Value, selected.State, selected.RawPositionTicks, selected.RawEndTimeTicks);
                if (selected.State == PlayState.Playing &&
                    stamp == _lastUntimestampedTimeline &&
                    _clock.Current.Quality == ClockQuality.Reported)
                {
                    // Static un-timestamped SMTC timeline on a 1Hz poll: keep extrapolating monotonically instead of snapping backward!
                    effectiveReportedPositionMs = _clock.Current.EvaluateMs(selected.SampleQpc, selected.ReportedDurationMs);
                }
                else
                {
                    _lastUntimestampedTimeline = stamp;
                }
            }
            else
            {
                _lastUntimestampedTimeline = default;
            }

            bool observedSelectedStateChange =
                (transitionSessionId is null || string.Equals(selected.SessionId, transitionSessionId, StringComparison.Ordinal)) &&
                selected.State != prevPlayState;

            long anchorQpc = effectiveReportedPositionMs.HasValue ? selected.SampleQpc :
                (observedSelectedStateChange && transitionQpc > 0 && transitionQpc <= nowQpc)
                ? transitionQpc
                : nowQpc;

            ClockAnchor nextClock = _clock.OnSmtcUpdate(
                trackKey: key,
                state: selected.State,
                reportedPositionMs: effectiveReportedPositionMs,
                reportedDurationMs: selected.ReportedDurationMs,
                reportedRate: selected.PlaybackRate,
                nowQpc: anchorQpc);

            ArtworkResolutionOutcome artworkOutcome = await ResolveArtworkOutcomeForTrackAsync(
                selected.SessionId,
                key,
                effectiveTrack?.Album ?? string.Empty,
                selected.Thumbnail,
                effectiveForceArtworkReload,
                nowQpc,
                cancel).ConfigureAwait(false);

            // Preserve any newer clock revision or probed duration produced while awaiting artwork
            ClockAnchor latestClock = _clock.Current;
            if (latestClock.Revision > nextClock.Revision)
            {
                nextClock = latestClock;
            }

            if (effectiveTrack is { DurationMs: null or <= 0 })
            {
                lock (_stateLock)
                {
                    if (Equals(_probedDurationTrackKey, key) && _probedDurationMs is > 0)
                    {
                        effectiveTrack = effectiveTrack with { DurationMs = _probedDurationMs };
                    }
                }
            }

            PublishIfMeaningfullyChanged(
                selectedSessionId: selected.SessionId,
                appId: selected.AppId,
                track: effectiveTrack,
                cover: artworkOutcome.Artwork,
                clock: nextClock,
                controls: selected.Controls,
                sessions: summaries);

            // Arm or cancel follow-up artwork probes AFTER _current is published so an immediate +150ms probe never sees a stale _current.Track.Key!
            if (artworkOutcome.ShouldCancelProbes)
            {
                CancelArtworkProbes();
            }

            if (artworkOutcome.ShouldScheduleProbes && !string.IsNullOrEmpty(key.Value))
            {
                ScheduleArtworkFollowUpProbes(key, _artworkCache.TrackEnteredAtQpc);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Guard background loop against unexpected transient WinRT errors
        }
        finally
        {
            _refreshMutex.Release();
        }
    }

    private Task<ArtworkResolutionOutcome> ResolveArtworkOutcomeForTrackAsync(
        string sessionId,
        TrackKey key,
        string album,
        Windows.Storage.Streams.IRandomAccessStreamReference? thumbnail,
        bool forceReload,
        long nowQpc,
        CancellationToken cancel)
    {
        return _artworkCache.ResolveAsync(
            sessionId: sessionId,
            key: key,
            album: album,
            nowQpc: nowQpc,
            qpcFrequency: Stopwatch.Frequency,
            getQpc: Stopwatch.GetTimestamp,
            hasThumbnail: thumbnail is not null,
            forceReload: forceReload,
            readThumbnailAsync: ct => CoverArtExtractor.TryReadArtworkAsync(thumbnail, ct),
            cancel: cancel);
    }

    internal void ApplyProbedDurationForTests(TrackKey trackKey, long? probedDurationMs)
    {
        PublishProbedTimelineAndDurationUpdate(trackKey, _clock.Current, _clock.Current.Revision, probedDurationMs);
    }

    internal void SeedCurrentSnapshotForTests(MediaSnapshot snapshot)
    {
        lock (_stateLock)
        {
            _current = snapshot;
            _generation = snapshot.Generation;
        }
    }

    private void PublishProbedTimelineAndDurationUpdate(
        TrackKey trackKey,
        ClockAnchor updatedClock,
        long previousClockRevision,
        long? probedDurationMs)
    {
        Action<MediaSnapshot>? handler;
        MediaSnapshot next;

        lock (_stateLock)
        {
            if (_disposed || _current.Track is null || !Equals(_current.Track.Key, trackKey))
            {
                return;
            }

            TrackMetadata nextTrack = _current.Track;
            bool durationUpdated = false;
            if (probedDurationMs is > 0)
            {
                _probedDurationTrackKey = trackKey;
                _probedDurationMs = probedDurationMs;
                if (nextTrack.DurationMs is null or <= 0)
                {
                    nextTrack = nextTrack with { DurationMs = probedDurationMs };
                    durationUpdated = true;
                }
            }

            bool clockUpdated = updatedClock.Revision != previousClockRevision ||
                                _current.Clock.Revision != updatedClock.Revision ||
                                _current.Clock.State != updatedClock.State;

            if (!clockUpdated && !durationUpdated)
            {
                return;
            }

            _generation++;
            next = _current with
            {
                Generation = _generation,
                Track = nextTrack,
                Clock = updatedClock
            };
            _current = next;
            handler = Changed;
        }

        InvokeChangedSafe(handler, next);
    }

    private void PublishClockOnlyUpdate(ClockAnchor updatedClock)
    {
        Action<MediaSnapshot>? handler;
        MediaSnapshot next;

        lock (_stateLock)
        {
            if (_current.Clock.Revision == updatedClock.Revision &&
                _current.Clock.State == updatedClock.State)
            {
                return;
            }

            _generation++;
            next = _current with
            {
                Generation = _generation,
                Clock = updatedClock
            };
            _current = next;
            handler = Changed;
        }

        InvokeChangedSafe(handler, next);
    }

    private void PublishIfMeaningfullyChanged(
        string? selectedSessionId,
        string? appId,
        TrackMetadata? track,
        ArtworkPayload? cover,
        ClockAnchor clock,
        TransportCapabilities controls,
        IReadOnlyList<SessionSummary> sessions)
    {
        Action<MediaSnapshot>? handler;
        MediaSnapshot next;

        lock (_stateLock)
        {
            if (IsEquivalent(_current, selectedSessionId, appId, track, cover, clock, controls, sessions))
            {
                return;
            }

            _generation++;
            next = new MediaSnapshot(
                Generation: _generation,
                SelectedSessionId: selectedSessionId,
                AppId: appId,
                Track: track,
                Cover: cover,
                Clock: clock,
                Controls: controls,
                Sessions: sessions);
            _current = next;
            handler = Changed;
        }

        InvokeChangedSafe(handler, next);
    }

    private static bool IsEquivalent(
        MediaSnapshot prev,
        string? selectedSessionId,
        string? appId,
        TrackMetadata? track,
        ArtworkPayload? cover,
        ClockAnchor clock,
        TransportCapabilities controls,
        IReadOnlyList<SessionSummary> sessions)
    {
        if (!string.Equals(prev.SelectedSessionId, selectedSessionId, StringComparison.Ordinal) ||
            !string.Equals(prev.AppId, appId, StringComparison.Ordinal) ||
            prev.Controls != controls ||
            prev.Clock.Revision != clock.Revision ||
            prev.Clock.State != clock.State ||
            prev.Clock.Quality != clock.Quality ||
            !string.Equals(prev.Cover?.IdentityHash, cover?.IdentityHash, StringComparison.Ordinal))
        {
            return false;
        }

        if (!TracksEqual(prev.Track, track))
        {
            return false;
        }

        if (prev.Sessions.Count != sessions.Count)
        {
            return false;
        }

        for (int i = 0; i < sessions.Count; i++)
        {
            if (prev.Sessions[i] != sessions[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool TracksEqual(TrackMetadata? a, TrackMetadata? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (!string.Equals(a.Key.Value, b.Key.Value, StringComparison.Ordinal) ||
            !string.Equals(a.Title, b.Title, StringComparison.Ordinal) ||
            !string.Equals(a.Album, b.Album, StringComparison.Ordinal) ||
            a.NativeRecordingSource != b.NativeRecordingSource ||
            a.PlaybackInstanceId != b.PlaybackInstanceId ||
            a.DurationMs != b.DurationMs ||
            a.Artists.Count != b.Artists.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Artists.Count; i++)
        {
            if (!string.Equals(a.Artists[i], b.Artists[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal static SourceRef? ParseNetEaseGenre(IEnumerable<string>? genres)
    {
        if (genres == null) return null;
        foreach (string genre in genres)
        {
            if (genre?.StartsWith("NCM-", StringComparison.OrdinalIgnoreCase) == true && NetEaseRecording.ValidId(genre[4..]))
                return new SourceRef(LyricProvider.NetEase, genre[4..]);
        }
        return null;
    }

    private static async Task<InspectedSession?> InspectSessionSafeAsync(
        string sessionId,
        GlobalSystemMediaTransportControlsSession session,
        GlobalSystemMediaTransportControlsSession? osCurrent,
        string? osCurrentAppId,
        CancellationToken cancel)
    {
        try
        {
            string? appId = SafeGetAppId(session);
            if (string.IsNullOrWhiteSpace(appId))
            {
                return null;
            }

            string displayName = DeriveDisplayName(appId);
            bool isCurrent = ReferenceEquals(session, osCurrent) ||
                             (!string.IsNullOrEmpty(osCurrentAppId) && string.Equals(appId, osCurrentAppId, StringComparison.OrdinalIgnoreCase));

            PlayState state = PlayState.Unknown;
            double playbackRate = 1.0;
            TransportCapabilities controls = TransportCapabilities.None;

            GlobalSystemMediaTransportControlsSessionPlaybackInfo? playback = SafeGetPlaybackInfo(session);
            if (playback is not null)
            {
                state = MapPlaybackStatus(playback.PlaybackStatus);
                if (playback.PlaybackRate.HasValue)
                {
                    playbackRate = playback.PlaybackRate.Value;
                }

                controls = ExtractCapabilities(playback.Controls, appId);
            }

            long? reportedDurationMs = null;
            double? reportedPositionMs = null;
            bool hasValidTimestamp = false;
            long rawPosTicks = 0;
            long rawEndTicks = 0;
            GlobalSystemMediaTransportControlsSessionTimelineProperties? timeline = SafeGetTimeline(session);
            long sampleQpc = 0;
            if (timeline is not null)
            {
                TimeSpan span = timeline.EndTime - timeline.StartTime;
                if (span.TotalMilliseconds >= 1000.0 && span.TotalHours < 24.0)
                {
                    rawPosTicks = timeline.Position.Ticks;
                    rawEndTicks = timeline.EndTime.Ticks;
                    reportedDurationMs = (long)Math.Round(span.TotalMilliseconds);
                    double basePosMs = Math.Max(0.0, (timeline.Position - timeline.StartTime).TotalMilliseconds);

                    // Extrapolate from LastUpdatedTime when OS provides a valid recent timestamp (stock NetEase gives 1601-01-01 when EndTime==0)
                    DateTimeOffset updatedAt = timeline.LastUpdatedTime;
                    if (updatedAt.Year >= 2020)
                    {
                        double ageMs = (DateTimeOffset.UtcNow - updatedAt).TotalMilliseconds;
                        if (ageMs is >= -5000.0 and <= 86_400_000.0)
                        {
                            hasValidTimestamp = true;
                            if (state == PlayState.Playing && ageMs > 0.0)
                            {
                                double rate = playbackRate > 0 ? playbackRate : 1.0;
                                basePosMs += ageMs * rate;
                            }
                        }
                    }

                    sampleQpc = Stopwatch.GetTimestamp();
                    reportedPositionMs = Math.Clamp(basePosMs, 0.0, reportedDurationMs.Value);
                }
            }

            TrackMetadata? track = null;
            Windows.Storage.Streams.IRandomAccessStreamReference? thumbnail = null;

            GlobalSystemMediaTransportControlsSessionMediaProperties? media =
                await TryGetMediaPropertiesSafeAsync(session, cancel).ConfigureAwait(false);

            if (media is not null)
            {
                string title = (media.Title ?? string.Empty).Trim();
                string rawArtist = (media.Artist ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(rawArtist) && !string.IsNullOrWhiteSpace(media.AlbumArtist))
                {
                    rawArtist = media.AlbumArtist.Trim();
                }

                string album = (media.AlbumTitle ?? string.Empty).Trim();
                thumbnail = media.Thumbnail;

                if (!string.IsNullOrEmpty(title))
                {
                    IReadOnlyList<string> artists = TrackIdentity.SplitArtists(rawArtist);
                    TrackKey key = TrackIdentity.CreateKey(title, artists);
                    SourceRef? source = null;
                    try { source = ParseNetEaseGenre(media.Genres); }
                    catch (COMException) { } // Optional InfLink genre collection.
                    track = new TrackMetadata(
                        Key: key,
                        Title: title,
                        Artists: artists,
                        Album: album,
                        DurationMs: reportedDurationMs,
                        NativeRecordingSource: source);

                    // Ensure active music players expose baseline Play/Pause/Next/Prev even if winrt_utils omits control flags
                    if (WildcardMatcher.IsMatch(appId, "cloudmusic*"))
                    {
                        controls |= TransportCapabilities.Play | TransportCapabilities.Pause | TransportCapabilities.Next | TransportCapabilities.Previous;
                    }
                }
            }

            return new InspectedSession(
                SessionId: sessionId,
                AppId: appId,
                DisplayName: displayName,
                State: state,
                PlaybackRate: playbackRate,
                Controls: controls,
                ReportedPositionMs: reportedPositionMs,
                ReportedDurationMs: reportedDurationMs,
                SampleQpc: sampleQpc,
                HasValidLastUpdatedTimestamp: hasValidTimestamp,
                RawPositionTicks: rawPosTicks,
                RawEndTimeTicks: rawEndTicks,
                Track: track,
                Thumbnail: thumbnail,
                IsSystemCurrent: isCurrent);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<GlobalSystemMediaTransportControlsSessionMediaProperties?> TryGetMediaPropertiesSafeAsync(
        GlobalSystemMediaTransportControlsSession session,
        CancellationToken cancel)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            return await session.TryGetMediaPropertiesAsync().AsTask(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal interface ISmtcTransportAdapter
    {
        PlayState CurrentState { get; }
        Task<bool> TryTogglePlayPauseAsync(CancellationToken cancel);
        Task<bool> TryPlayAsync(CancellationToken cancel);
        Task<bool> TryPauseAsync(CancellationToken cancel);
        Task<bool> TrySkipNextAsync(CancellationToken cancel);
        Task<bool> TrySkipPreviousAsync(CancellationToken cancel);
        Task<bool> TryChangePlaybackPositionTicksAsync(long position100NsTicks, CancellationToken cancel);
    }

    private sealed class WinRtSmtcTransportAdapter(GlobalSystemMediaTransportControlsSession session) : ISmtcTransportAdapter
    {
        public PlayState CurrentState => SafeGetPlaybackInfo(session) is { } info
            ? MapPlaybackStatus(info.PlaybackStatus)
            : PlayState.Unknown;

        public Task<bool> TryTogglePlayPauseAsync(CancellationToken cancel) =>
            session.TryTogglePlayPauseAsync().AsTask(cancel);

        public Task<bool> TryPlayAsync(CancellationToken cancel) =>
            session.TryPlayAsync().AsTask(cancel);

        public Task<bool> TryPauseAsync(CancellationToken cancel) =>
            session.TryPauseAsync().AsTask(cancel);

        public Task<bool> TrySkipNextAsync(CancellationToken cancel) =>
            session.TrySkipNextAsync().AsTask(cancel);

        public Task<bool> TrySkipPreviousAsync(CancellationToken cancel) =>
            session.TrySkipPreviousAsync().AsTask(cancel);

        public Task<bool> TryChangePlaybackPositionTicksAsync(long position100NsTicks, CancellationToken cancel) =>
            session.TryChangePlaybackPositionAsync(position100NsTicks).AsTask(cancel);
    }

    private static Task<bool> TryExecuteSmtcCommandAsync(
        GlobalSystemMediaTransportControlsSession session,
        MediaCommand command,
        CancellationToken cancel) =>
        ExecuteTransportAdapterSafeAsync(new WinRtSmtcTransportAdapter(session), command, cancel);

    internal static async Task<bool> ExecuteTransportAdapterSafeAsync(
        ISmtcTransportAdapter adapter,
        MediaCommand command,
        CancellationToken cancel)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2000));
            CancellationToken token = timeoutCts.Token;

            switch (command.Action)
            {
                case MediaAction.PlayPause:
                {
                    bool toggled = await adapter.TryTogglePlayPauseAsync(token).ConfigureAwait(false);
                    if (toggled)
                    {
                        return true;
                    }

                    if (adapter.CurrentState == PlayState.Playing)
                    {
                        return await adapter.TryPauseAsync(token).ConfigureAwait(false);
                    }

                    return await adapter.TryPlayAsync(token).ConfigureAwait(false);
                }

                case MediaAction.Next:
                    return await adapter.TrySkipNextAsync(token).ConfigureAwait(false);

                case MediaAction.Previous:
                    return await adapter.TrySkipPreviousAsync(token).ConfigureAwait(false);

                case MediaAction.Seek:
                {
                    if (!command.PositionMs.HasValue)
                    {
                        return false;
                    }

                    // WinRT TryChangePlaybackPositionAsync expects 100-nanosecond TimeSpan.Ticks!
                    long targetTicks = TimeSpan.FromMilliseconds(Math.Max(0L, command.PositionMs.Value)).Ticks;
                    return await adapter.TryChangePlaybackPositionTicksAsync(targetTicks, token).ConfigureAwait(false);
                }

                default:
                    return false;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static bool TrySendBackgroundAppCommand(string? appId, MediaAction action)
    {
        if (string.IsNullOrWhiteSpace(appId))
        {
            return false;
        }

        nint targetHwnd = 0;
        if (WildcardMatcher.IsMatch(appId, "cloudmusic*"))
        {
            targetHwnd = FindWindowW("OrpheusBrowserHost", null);
        }

        return TrySendAppCommandToHwnd(targetHwnd, action);
    }

    internal static bool TrySendAppCommandToHwnd(nint targetHwnd, MediaAction action)
    {
        if (targetHwnd == 0)
        {
            return false;
        }

        int appCmd = action switch
        {
            MediaAction.Next => APPCOMMAND_MEDIA_NEXTTRACK,
            MediaAction.Previous => APPCOMMAND_MEDIA_PREVIOUSTRACK,
            MediaAction.PlayPause => APPCOMMAND_MEDIA_PLAY_PAUSE,
            _ => 0
        };

        if (appCmd == 0)
        {
            return false;
        }

        // Non-activating background WM_APPCOMMAND directly to target HWND: NEVER steals focus or touches mouse/keyboard!
        nint lParam = (nint)(appCmd << 16);
        nint result = SendMessageTimeoutW(
            targetHwnd,
            WM_APPCOMMAND,
            targetHwnd,
            lParam,
            SMTO_NORMAL | SMTO_ABORTIFHUNG,
            250,
            out nuint handled);

        return result != 0 && handled != 0;
    }

    private void SyncSessionSubscriptions(IReadOnlyList<GlobalSystemMediaTransportControlsSession> liveSessions)
    {
        lock (_stateLock)
        {
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var appCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (GlobalSystemMediaTransportControlsSession session in liveSessions)
            {
                string? appId = SafeGetAppId(session);
                if (string.IsNullOrWhiteSpace(appId))
                {
                    continue;
                }

                appCounts.TryGetValue(appId, out int idx);
                appCounts[appId] = idx + 1;

                // Reuse existing subscription if exact same WinRT session object is already tracked
                string? existingKey = null;
                foreach ((string key, SessionSubscription existing) in _subscriptions)
                {
                    if (ReferenceEquals(existing.Session, session))
                    {
                        existingKey = key;
                        break;
                    }
                }

                if (existingKey is not null)
                {
                    seenIds.Add(existingKey);
                    continue;
                }

                string newId = idx == 0 ? appId : $"{appId}#{idx}";
                while (_subscriptions.ContainsKey(newId))
                {
                    idx++;
                    newId = $"{appId}#{idx}";
                }

                var sub = new SessionSubscription(
                    newId,
                    appId,
                    session,
                    onTransition: () => SignalPlaybackTransition(newId),
                    onMediaChanged: () => SignalMediaPropertiesChanged(newId),
                    onTimelineWake: SignalWakeOnly);
                sub.Attach();
                _subscriptions[newId] = sub;
                seenIds.Add(newId);
            }

            var toRemove = new List<string>();
            foreach (string key in _subscriptions.Keys)
            {
                if (!seenIds.Contains(key))
                {
                    toRemove.Add(key);
                }
            }

            foreach (string deadKey in toRemove)
            {
                if (_subscriptions.Remove(deadKey, out SessionSubscription? dead))
                {
                    dead.Detach();
                }
            }
        }
    }

    private KeyValuePair<string, SessionSubscription>[] SnapshotSubscriptions()
    {
        lock (_stateLock)
        {
            var arr = new KeyValuePair<string, SessionSubscription>[_subscriptions.Count];
            int i = 0;
            foreach (KeyValuePair<string, SessionSubscription> kv in _subscriptions)
            {
                arr[i++] = kv;
            }

            return arr;
        }
    }

    private void DetachAllSubscriptions()
    {
        lock (_stateLock)
        {
            foreach (SessionSubscription sub in _subscriptions.Values)
            {
                sub.Detach();
            }

            _subscriptions.Clear();
        }

        GlobalSystemMediaTransportControlsSessionManager? mgr = Interlocked.Exchange(ref _manager, null);
        if (mgr is not null)
        {
            try
            {
                mgr.SessionsChanged -= OnManagerSessionsChanged;
                mgr.CurrentSessionChanged -= OnManagerCurrentSessionChanged;
            }
            catch
            {
                // Ignore COM teardown errors
            }
        }
    }

    private void OnManagerSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args) =>
        SignalWakeOnly();

    private void OnManagerCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args) =>
        SignalWakeOnly();

    private static IReadOnlyList<GlobalSystemMediaTransportControlsSession> SafeGetSessions(GlobalSystemMediaTransportControlsSessionManager mgr)
    {
        try
        {
            return mgr.GetSessions() ?? Array.Empty<GlobalSystemMediaTransportControlsSession>();
        }
        catch
        {
            return Array.Empty<GlobalSystemMediaTransportControlsSession>();
        }
    }

    private static GlobalSystemMediaTransportControlsSession? SafeGetCurrentSession(GlobalSystemMediaTransportControlsSessionManager? mgr)
    {
        if (mgr is null) return null;
        try
        {
            return mgr.GetCurrentSession();
        }
        catch
        {
            return null;
        }
    }

    private static string? SafeGetAppId(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null) return null;
        try
        {
            return session.SourceAppUserModelId;
        }
        catch
        {
            return null;
        }
    }

    private static GlobalSystemMediaTransportControlsSessionPlaybackInfo? SafeGetPlaybackInfo(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetPlaybackInfo();
        }
        catch
        {
            return null;
        }
    }

    private static GlobalSystemMediaTransportControlsSessionTimelineProperties? SafeGetTimeline(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetTimelineProperties();
        }
        catch
        {
            return null;
        }
    }

    private static PlayState MapPlaybackStatus(GlobalSystemMediaTransportControlsSessionPlaybackStatus status) =>
        status switch
        {
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => PlayState.Playing,
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => PlayState.Paused,
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped => PlayState.Stopped,
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed => PlayState.Stopped,
            _ => PlayState.Unknown
        };

    private static TransportCapabilities ExtractCapabilities(
        GlobalSystemMediaTransportControlsSessionPlaybackControls? controls,
        string appId)
    {
        if (controls is null)
        {
            return TransportCapabilities.None;
        }

        TransportCapabilities caps = TransportCapabilities.None;
        try
        {
            if (controls.IsPlayEnabled || controls.IsPlayPauseToggleEnabled) caps |= TransportCapabilities.Play;
            if (controls.IsPauseEnabled || controls.IsPlayPauseToggleEnabled) caps |= TransportCapabilities.Pause;
            if (controls.IsNextEnabled) caps |= TransportCapabilities.Next;
            if (controls.IsPreviousEnabled) caps |= TransportCapabilities.Previous;
            if (controls.IsPlaybackPositionEnabled) caps |= TransportCapabilities.Seek;
        }
        catch
        {
            // Ignore partial COM failures on control queries
        }

        return caps;
    }

    private static string DeriveDisplayName(string appId)
    {
        if (WildcardMatcher.IsMatch(appId, "cloudmusic*")) return "NetEase Cloud Music";
        if (WildcardMatcher.IsMatch(appId, "*AppleMusic*")) return "Apple Music";
        if (WildcardMatcher.IsMatch(appId, "*Spotify*")) return "Spotify";
        if (WildcardMatcher.IsMatch(appId, "*QQMusic*")) return "QQ Music";
        if (WildcardMatcher.IsMatch(appId, "*YouTube Music*")) return "YouTube Music";
        if (WildcardMatcher.IsMatch(appId, "*PotPlayer*")) return "PotPlayer";
        if (WildcardMatcher.IsMatch(appId, "*ZuneMusic*")) return "Media Player";

        string clean = appId;
        int bang = clean.IndexOf('!');
        if (bang > 0)
        {
            clean = clean[..bang];
        }

        return Path.GetFileNameWithoutExtension(clean);
    }

    private static void InvokeChangedSafe(Action<MediaSnapshot>? handler, MediaSnapshot snapshot)
    {
        if (handler is null) return;
        try
        {
            handler(snapshot);
        }
        catch
        {
            // Isolate subscriber exceptions from GSMTC worker
        }
    }

    private readonly record struct InspectedSession(
        string SessionId,
        string AppId,
        string DisplayName,
        PlayState State,
        double PlaybackRate,
        TransportCapabilities Controls,
        double? ReportedPositionMs,
        long? ReportedDurationMs,
        long SampleQpc,
        bool HasValidLastUpdatedTimestamp,
        long RawPositionTicks,
        long RawEndTimeTicks,
        TrackMetadata? Track,
        Windows.Storage.Streams.IRandomAccessStreamReference? Thumbnail,
        bool IsSystemCurrent);

    internal readonly record struct ArtworkResolutionOutcome(
        ArtworkPayload? Artwork,
        bool ShouldScheduleProbes,
        bool ShouldCancelProbes);

    /// <summary>
    /// Deterministic per-session SMTC artwork cache handling delayed mid-song cover updates,
    /// stale previous-track hash carry-over suppression (common in stock cloudmusic.exe),
    /// and eventual acceptance (~1.8s) for legitimate same-album / same-single consecutive tracks.
    /// </summary>
    internal sealed class ArtworkSessionCache
    {
        public const double StaleCarryOverAcceptAfterMs = 1800.0;
        public static readonly int[] FollowUpArtworkProbeElapsedMs = { 150, 400, 900, 1850, 3200 };

        private string? _sessionId;
        private TrackKey _currentKey = new(string.Empty);
        private string _currentAlbum = string.Empty;
        private ArtworkPayload? _currentArtwork;
        private bool _attempted;
        private long _trackEnteredAtQpc;
        private string? _previousTrackCoverHash;
        private string _previousTrackAlbum = string.Empty;
        private string? _staleCarryOverHash;
        private bool _provisionalSameAlbumVerifyActive;

        public TrackKey CurrentKey => _currentKey;
        public ArtworkPayload? CurrentArtwork => _currentArtwork;
        public bool CurrentAttempted => _attempted;
        public long TrackEnteredAtQpc => _trackEnteredAtQpc;
        public string? PreviousTrackCoverHash => _previousTrackCoverHash;
        public string? StaleCarryOverHash => _staleCarryOverHash;

        public void Reset()
        {
            _sessionId = null;
            _currentKey = new TrackKey(string.Empty);
            _currentAlbum = string.Empty;
            _currentArtwork = null;
            _attempted = false;
            _trackEnteredAtQpc = 0;
            _previousTrackCoverHash = null;
            _previousTrackAlbum = string.Empty;
            _staleCarryOverHash = null;
            _provisionalSameAlbumVerifyActive = false;
        }

        public async Task<ArtworkResolutionOutcome> ResolveAsync(
            string sessionId,
            TrackKey key,
            string album,
            long nowQpc,
            long qpcFrequency,
            Func<long> getQpc,
            bool hasThumbnail,
            bool forceReload,
            Func<CancellationToken, Task<ArtworkPayload?>> readThumbnailAsync,
            CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(key.Value))
            {
                Reset();
                return new ArtworkResolutionOutcome(null, ShouldScheduleProbes: false, ShouldCancelProbes: true);
            }

            string normalizedAlbum = (album ?? string.Empty).Trim();
            bool sameSession = string.Equals(_sessionId, sessionId, StringComparison.Ordinal);
            bool sameTrack = sameSession && string.Equals(_currentKey.Value, key.Value, StringComparison.Ordinal);
            bool cancelExistingProbes = false;

            if (!sameTrack)
            {
                cancelExistingProbes = true;
                if (sameSession)
                {
                    // Preserve last known cover hash even across rapid A -> B -> C multi-skips where B suppressed A's cover!
                    _previousTrackCoverHash = _currentArtwork?.IdentityHash ?? _staleCarryOverHash ?? _previousTrackCoverHash;
                    _previousTrackAlbum = _currentArtwork is not null ? _currentAlbum : _previousTrackAlbum;
                }
                else
                {
                    _previousTrackCoverHash = null;
                    _previousTrackAlbum = string.Empty;
                }

                _sessionId = sessionId;
                _currentKey = key;
                _currentAlbum = normalizedAlbum;
                _currentArtwork = null;
                _attempted = false;
                _staleCarryOverHash = null;
                _provisionalSameAlbumVerifyActive = false;
                _trackEnteredAtQpc = nowQpc;
            }
            else
            {
                if (!string.IsNullOrEmpty(normalizedAlbum))
                {
                    _currentAlbum = normalizedAlbum;
                }

                if (!forceReload)
                {
                    if (_currentArtwork is not null)
                    {
                        return new ArtworkResolutionOutcome(_currentArtwork, ShouldScheduleProbes: false, ShouldCancelProbes: false);
                    }

                    if (_attempted && !hasThumbnail)
                    {
                        return new ArtworkResolutionOutcome(null, ShouldScheduleProbes: false, ShouldCancelProbes: false);
                    }
                }
            }

            if (!hasThumbnail)
            {
                return new ArtworkResolutionOutcome(
                    _currentArtwork,
                    ShouldScheduleProbes: !sameTrack,
                    ShouldCancelProbes: cancelExistingProbes);
            }

            _attempted = true;
            ArtworkPayload? loaded = await readThumbnailAsync(cancel).ConfigureAwait(false);
            if (loaded is null)
            {
                return new ArtworkResolutionOutcome(
                    _currentArtwork,
                    ShouldScheduleProbes: !sameTrack,
                    ShouldCancelProbes: cancelExistingProbes);
            }

            long evalQpc = Math.Max(nowQpc, getQpc());
            long safeFreq = qpcFrequency > 0 ? qpcFrequency : Stopwatch.Frequency;
            double elapsedSinceTrackStartMs = Math.Max(0.0, (evalQpc - _trackEnteredAtQpc) * 1000.0 / safeFreq);

            bool hasMatchingNonEmptyAlbum =
                !string.IsNullOrWhiteSpace(_currentAlbum) &&
                !string.IsNullOrWhiteSpace(_previousTrackAlbum) &&
                string.Equals(_currentAlbum, _previousTrackAlbum, StringComparison.OrdinalIgnoreCase);

            bool matchesPreviousTrackCover =
                _currentArtwork is null &&
                !string.IsNullOrEmpty(_previousTrackCoverHash) &&
                string.Equals(loaded.IdentityHash, _previousTrackCoverHash, StringComparison.Ordinal);

            if (matchesPreviousTrackCover && !hasMatchingNonEmptyAlbum)
            {
                if (elapsedSinceTrackStartMs < StaleCarryOverAcceptAfterMs)
                {
                    bool enteringCarryOverWindow = _staleCarryOverHash is null;
                    _staleCarryOverHash = loaded.IdentityHash;
                    return new ArtworkResolutionOutcome(
                        Artwork: null,
                        ShouldScheduleProbes: enteringCarryOverWindow || !sameTrack,
                        ShouldCancelProbes: cancelExistingProbes);
                }

                // Stream genuinely continues serving the exact same image past ~1.8s (e.g. same-single / same-album tracks in stock NetEase)
                _staleCarryOverHash = null;
                _currentArtwork = loaded;
                return new ArtworkResolutionOutcome(
                    Artwork: _currentArtwork,
                    ShouldScheduleProbes: false,
                    ShouldCancelProbes: false);
            }

            // Fresh distinct cover hash arrived (or explicit matching non-empty Album): accept immediately!
            _staleCarryOverHash = null;
            bool sameHashAsPrevious = !string.IsNullOrEmpty(_previousTrackCoverHash) &&
                                      string.Equals(loaded.IdentityHash, _previousTrackCoverHash, StringComparison.Ordinal);

            if (!sameTrack && hasMatchingNonEmptyAlbum && sameHashAsPrevious)
            {
                _currentArtwork = loaded;
                _provisionalSameAlbumVerifyActive = true;
                return new ArtworkResolutionOutcome(
                    Artwork: _currentArtwork,
                    ShouldScheduleProbes: true,
                    ShouldCancelProbes: false);
            }

            if (sameTrack && _provisionalSameAlbumVerifyActive && sameHashAsPrevious && elapsedSinceTrackStartMs < StaleCarryOverAcceptAfterMs)
            {
                _currentArtwork = loaded;
                return new ArtworkResolutionOutcome(
                    Artwork: _currentArtwork,
                    ShouldScheduleProbes: false,
                    ShouldCancelProbes: false);
            }

            _provisionalSameAlbumVerifyActive = false;
            _currentArtwork = loaded;
            return new ArtworkResolutionOutcome(
                Artwork: _currentArtwork,
                ShouldScheduleProbes: false,
                ShouldCancelProbes: true);
        }
    }

    private sealed class SessionSubscription
    {
        private readonly Action _onTransition;
        private readonly Action _onMediaChanged;
        private readonly Action _onTimelineWake;
        private bool _attached;

        public SessionSubscription(
            string id,
            string appId,
            GlobalSystemMediaTransportControlsSession session,
            Action onTransition,
            Action onMediaChanged,
            Action onTimelineWake)
        {
            Id = id;
            AppId = appId;
            Session = session;
            _onTransition = onTransition;
            _onMediaChanged = onMediaChanged;
            _onTimelineWake = onTimelineWake;
        }

        public string Id { get; }
        public string AppId { get; }
        public GlobalSystemMediaTransportControlsSession Session { get; }

        public void Attach()
        {
            if (_attached) return;
            try
            {
                Session.MediaPropertiesChanged += OnMediaChanged;
                Session.PlaybackInfoChanged += OnPlaybackChanged;
                Session.TimelinePropertiesChanged += OnTimelineChanged;
                _attached = true;
            }
            catch
            {
                // Session may have closed mid-attach
            }
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            try
            {
                Session.MediaPropertiesChanged -= OnMediaChanged;
                Session.PlaybackInfoChanged -= OnPlaybackChanged;
                Session.TimelinePropertiesChanged -= OnTimelineChanged;
            }
            catch
            {
                // Ignore COM disconnect on session exit
            }
        }

        private void OnMediaChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => _onMediaChanged();
        private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => _onTransition();
        private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e) => _onTimelineWake();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(
        nint hWnd,
        uint msg,
        nint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);
}
