using Sill.Contracts;

namespace Sill.Core.Media;

internal sealed record NetEaseSample(NetEasePlayback? Playback, NetEaseRecording? History)
{
    internal TrackMetadata Enrich(TrackMetadata track)
    {
        NetEaseRecording? recording = Playback?.Recording;
        string? id = recording?.SongId ?? History?.SongId;
        string? album = string.IsNullOrWhiteSpace(recording?.Album) ? History?.Album : recording.Album;
        return track with
        {
            NativeRecordingSource = track.NativeRecordingSource ?? (id == null ? null : new SourceRef(LyricProvider.NetEase, id)),
            PlaybackInstanceId = Playback?.PlaybackInstanceId,
            Album = string.IsNullOrWhiteSpace(track.Album) && !string.IsNullOrWhiteSpace(album) ? album : track.Album,
            DurationMs = recording?.DurationMs ?? History?.DurationMs ?? track.DurationMs
        };
    }
}

internal sealed class NetEaseSessionSource(NetEaseElogWatcher watcher, NetEaseWebDbIdentityReader history)
{
    private (int Pid, string? Instance, string Id, TrackKey Key)? _binding;

    internal NetEaseSample Read(TrackMetadata track, double rate)
    {
        var playback = watcher.Poll(rate);
        string? expected = track.NativeRecordingSource is { Provider: LyricProvider.NetEase } source ? source.Id : null;
        if (playback != null)
        {
            // SMTC and native events arrive independently. Never reuse a prior instance
            // on another title while waiting for its corresponding DoLoad.
            var song = playback.Recording;
            if ((expected != null && expected != song.SongId) || !song.Matches(track, requireBoth: false) ||
                (_binding is { } b && b.Pid == playback.Pid && b.Instance == playback.PlaybackInstanceId &&
                 b.Id == song.SongId && b.Key != track.Key))
            {
                playback = null;
            }
        }

        var row = playback?.Recording.DurationMs is > 0 ? null :
            history.Find(track, playback?.Recording.SongId ?? expected);
        if (playback != null)
            _binding = (playback.Pid, playback.PlaybackInstanceId, playback.Recording.SongId, track.Key);
        return new(playback, row);
    }
}
