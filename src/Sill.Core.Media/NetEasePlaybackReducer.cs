using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Sill.Contracts;

namespace Sill.Core.Media;

internal sealed record NetEasePlayback(
    int Pid, NetEaseRecording Recording, string? PlaybackInstanceId, PlayState State,
    double PositionMs, long EventQpc, bool PendingStart, double Rate)
{
    public double EvaluateMs(long qpc) => PositionMs + (State == PlayState.Playing
        ? Math.Max(0, qpc - EventQpc) * 1000.0 / Stopwatch.Frequency * Rate : 0);
}

internal sealed class NetEasePlaybackReducer
{
    private (int Pid, NetEaseRecording Recording)? _candidate;
    internal NetEasePlayback? Current { get; private set; }
    internal double Rate { get; set; } = 1;

    internal void UpdateRate(long nowQpc)
    {
        if (Current is { State: PlayState.Playing } p && p.Rate != Rate)
            Current = p with { PositionMs = p.EvaluateMs(nowQpc), EventQpc = nowQpc, Rate = Rate };
    }

    internal void Reset()
    {
        _candidate = null;
        Current = null;
    }

    private static bool Seconds(ReadOnlySpan<char> text, out double ms)
    {
        bool valid = double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double seconds);
        ms = seconds * 1000;
        return valid && ms is >= 0 and < 86_400_000;
    }

    private static bool Instance(string token, out string song)
    {
        int i = token.IndexOf('_');
        song = i > 0 ? token[..i] : "";
        return NetEaseRecording.ValidId(song) && token.Length > i + 1 && token.Length <= 80 &&
            token.AsSpan(i + 1).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_") < 0;
    }

    internal void Apply(int pid, string message, long qpc)
    {
        const string playing = "【playing】,\"";
        if (message.StartsWith(playing, StringComparison.Ordinal))
        {
            int end = message.IndexOf("\",", playing.Length, StringComparison.Ordinal);
            if (end < 0) return;
            string name = message[playing.Length..end];
            string args = message[(end + 2)..].Trim();
            if (name is "checkPlayPrivilege" or "playOneTrackInPlayingList" or "appRestore，播放信息恢复" or "onPlayEnd handle reason")
            {
                try
                {
                    using var json = JsonDocument.Parse(args);
                    ApplyJson(pid, name, json.RootElement, qpc);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // Malformed payloads are ignored without logging any content.
                }
                return;
            }
            if (Current is not { } active || pid != active.Pid || active.State == PlayState.Stopped) return;
            if (name == "setPlayingPosition" && Seconds(args, out double ms)) Seek(ms, qpc);
            if (name == "native播放state" && args.Length > 3 && args[1] == ',')
            {
                string instance = args[2..].Trim().Trim('"');
                if (active.PlaybackInstanceId == null && Instance(instance, out var id) && id == active.Recording.SongId)
                    Current = active with { PlaybackInstanceId = instance };
                if (instance != Current.PlaybackInstanceId) return;
                if (args[0] == '1') Resume(qpc);
                if (args[0] == '2') Pause(qpc);
            }
            return; // JS pause starts the fade. Buffering events may be unpaired.
        }

        if (message.StartsWith("DoLoad:", StringComparison.Ordinal))
        {
            string token = message[7..].Split(' ', 2)[0];
            if (!Instance(token, out var songId)) return;
            if (Current?.Pid == pid && Current.PlaybackInstanceId == token) return;
            var recording = _candidate is { } c && c.Pid == pid && c.Recording.SongId == songId ? c.Recording :
                Current?.Pid == pid && Current.Recording.SongId == songId ? Current.Recording :
                new NetEaseRecording(songId, "", [], "", null);
            Current = new(pid, recording, token, PlayState.Paused, 0, qpc, true, Rate);
            return;
        }

        if (Current is not { } p || pid != p.Pid || p.State == PlayState.Stopped) return;
        if (message.StartsWith("Stop:", StringComparison.Ordinal) && message[5..].Trim() == p.PlaybackInstanceId)
            Stop(qpc);
        else if (message.StartsWith("DoSeek pos:", StringComparison.Ordinal) && Seconds(message.AsSpan(11).Trim(), out double pos))
            Seek(pos, qpc);
        else if (message.StartsWith("Play ", StringComparison.Ordinal) || message.StartsWith("Pause ", StringComparison.Ordinal))
        {
            bool resume = message.StartsWith("Play ", StringComparison.Ordinal);
            int separator = message.IndexOf(resume ? "|resume|" : "|pause|", StringComparison.Ordinal);
            if (separator < 0) return;
            string target = message[(resume ? 5 : 6)..separator];
            if (p.PlaybackInstanceId == null && Instance(target, out var song) && song == p.Recording.SongId)
                Current = p with { PlaybackInstanceId = target };
            if (target != Current.PlaybackInstanceId && target != p.Recording.SongId) return;
            if (resume) Resume(qpc);
            else Pause(qpc);
        }
        else if (message.StartsWith("[audioplayer] NewPlaybackJank seek:", StringComparison.Ordinal))
        {
            int progress = message.IndexOf("cur_progress:", StringComparison.Ordinal);
            if (progress < 0 || !long.TryParse(message.AsSpan(progress + 13).Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out long ms) || ms is < 0 or >= 86_400_000) return;
            if (message.Contains("seek:1,", StringComparison.Ordinal)) Seek(ms, qpc);
            else if (message.Contains("seek:0,", StringComparison.Ordinal) && (p.PendingStart || p.State == PlayState.Playing))
                Current = p with { PositionMs = ms, State = PlayState.Playing, EventQpc = qpc, PendingStart = false, Rate = Rate };
        }
    }

    private void ApplyJson(int pid, string name, JsonElement data, long qpc)
    {
        if (name == "onPlayEnd handle reason")
        {
            // "call" is commonly delivered after the next instance has loaded.
            if (Current?.Pid == pid && NetEaseRecording.Field(data, "reason") == "end") Stop(qpc);
            return;
        }
        if (NetEaseRecording.Parse(data) is not { } recording) return;
        if (name == "appRestore，播放信息恢复")
        {
            if (!Seconds(NetEaseRecording.Field(data, "current"), out double position) ||
                !data.TryGetProperty("pause", out var pause) || pause.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
            Current = new(pid, recording, null, pause.GetBoolean() ? PlayState.Paused : PlayState.Playing,
                position, qpc, false, Rate);
            _candidate = null;
            return;
        }

        if (name == "playOneTrackInPlayingList" && recording.DurationMs == null) return;
        _candidate = (pid, recording);
        if (Current is { } active && active.Pid == pid && active.Recording.SongId == recording.SongId)
            Current = active with { Recording = recording };
    }

    private void Seek(double position, long qpc)
    {
        if (Current is { } p) Current = p with { PositionMs = position, EventQpc = qpc };
    }

    private void Pause(long qpc)
    {
        if (Current is { State: PlayState.Playing } p)
            Current = p with { State = PlayState.Paused, PositionMs = p.EvaluateMs(qpc), EventQpc = qpc };
    }

    private void Resume(long qpc)
    {
        if (Current is { State: PlayState.Paused } p)
            Current = p with { State = PlayState.Playing, EventQpc = qpc, PendingStart = false, Rate = Rate };
    }

    private void Stop(long qpc)
    {
        if (Current is { } p && p.State != PlayState.Stopped)
            Current = p with { State = PlayState.Stopped, PositionMs = p.EvaluateMs(qpc), EventQpc = qpc, PendingStart = false };
    }
}
