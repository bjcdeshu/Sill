using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Sill.Core.Media;

// Single consumer, called by the media background worker only.
internal sealed class NetEaseElogWatcher(string? path = null, Func<int, DateTime?>? processStart = null)
{
    private const int ChunkSize = 1024 * 1024;
    private const int MaxScan = 16 * ChunkSize;
    private readonly string _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NetEase", "CloudMusic", "cloudmusic.elog");
    private readonly NetEasePlaybackReducer _reducer = new();
    private readonly NetEaseElogDecoder _decoder = new();
    private readonly Dictionary<int, DateTime?> _live = [];
    private readonly byte[] _checkpoint = new byte[64];
    private DateTime _created;
    private long _offset;
    private DateTime _wall;
    private long _uptime, _qpc;

    internal void Reset()
    {
        _offset = 0;
        _decoder.Reset();
        _reducer.Reset();
    }

    internal NetEasePlayback? Poll(double rate = 1)
    {
        _live.Clear();
        _wall = DateTime.Now;
        _uptime = Environment.TickCount64;
        _qpc = Stopwatch.GetTimestamp();
        _reducer.Rate = double.IsFinite(rate) && rate is >= 0.25 and <= 4 ? rate : 1;
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1);
            long length = file.Length;
            DateTime created = File.GetCreationTimeUtc(file.SafeFileHandle);
            if (_offset == 0 || length < _offset || created != _created || length - _offset > MaxScan ||
                !CheckpointMatches(file))
            {
                Reset();
                _created = created;
                Replay(file, length);
            }
            else if (length > _offset)
            {
                byte[] block = ArrayPool<byte>.Shared.Rent((int)Math.Min(65536, length - _offset));
                try
                {
                    file.Position = _offset;
                    while (file.Position < length)
                    {
                        var part = block.AsSpan(0, (int)Math.Min(length - file.Position, block.Length));
                        file.ReadExactly(part);
                        _decoder.Feed(part, ProcessLine);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(block, clearArray: true); }
            }
            if (length != _offset)
            {
                _offset = length;
                var tail = _checkpoint.AsSpan(0, (int)Math.Min(length, _checkpoint.Length));
                file.Position = length - tail.Length;
                file.ReadExactly(tail);
            }
            if (_reducer.Current is { } active && !IsLive(active.Pid, active.EventQpc)) _reducer.Reset();
            _reducer.UpdateRate(_qpc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Reset();
        }
        return _reducer.Current;
    }

    // Creation times can survive truncate + regrow or Windows file-name tunneling.
    private bool CheckpointMatches(FileStream file)
    {
        Span<byte> tail = stackalloc byte[(int)Math.Min(_offset, _checkpoint.Length)];
        file.Position = _offset - tail.Length;
        file.ReadExactly(tail);
        return tail.SequenceEqual(_checkpoint.AsSpan(0, tail.Length));
    }

    private void Replay(FileStream file, long length)
    {
        long start = length;
        var chunks = new Stack<byte[]>();
        var scanner = new NetEaseElogDecoder();
        bool found = false;
        void LookForSeed(ReadOnlySpan<byte> line)
        {
            if (!found && (line.IndexOf("DoLoad:"u8) >= 0 || line.IndexOf("appRestore，播放信息恢复"u8) >= 0))
            {
                ProcessLine(line);
                found = _reducer.Current != null;
            }
        }

        // Include the block before the seed for checkPlayPrivilege. Probe through the
        // next block as well so an instance split at the read boundary is visible.
        while (start > 0 && length - start < MaxScan)
        {
            int count = (int)Math.Min(start, ChunkSize);
            start -= count;
            file.Position = start;
            byte[] chunk = new byte[count];
            file.ReadExactly(chunk);
            if (!found)
            {
                scanner.Reset();
                scanner.Feed(chunk, LookForSeed);
                if (!found && chunks.TryPeek(out var next)) scanner.FinishPartialLine(next, LookForSeed);
                chunks.Push(chunk);
            }
            else
            {
                chunks.Push(chunk);
                break;
            }
        }

        _reducer.Reset();
        _decoder.Reset(skipPartial: start > 0);
        foreach (byte[] chunk in chunks) _decoder.Feed(chunk, ProcessLine);
    }

    private void ProcessLine(ReadOnlySpan<byte> line)
    {
        int close = line.IndexOf((byte)']');
        if (close < 1 || line[0] != '[') return;
        var body = line[(close + 1)..].Trim(" \r\t"u8);
        if (body.Length >= 21 && body[0] == '[' && body[20] == ']') body = body[21..].TrimStart((byte)' ');
        if (!body.StartsWith("DoLoad:"u8) && !body.StartsWith("Stop:"u8) &&
            !body.StartsWith("Play "u8) && !body.StartsWith("Pause "u8) &&
            !body.StartsWith("DoSeek pos:"u8) && !body.StartsWith("[audioplayer] NewPlaybackJank "u8) &&
            !body.StartsWith("【playing】,\""u8)) return;
        if (body.StartsWith("【playing】"u8) &&
            !body.StartsWith("【playing】,\"checkPlayPrivilege\","u8) &&
            !body.StartsWith("【playing】,\"playOneTrackInPlayingList\","u8) &&
            !body.StartsWith("【playing】,\"appRestore，播放信息恢复\","u8) &&
            !body.StartsWith("【playing】,\"onPlayEnd handle reason\","u8) &&
            !body.StartsWith("【playing】,\"native播放state\","u8) &&
            !body.StartsWith("【playing】,\"setPlayingPosition\","u8)) return;

        var header = Encoding.ASCII.GetString(line[1..close]).AsSpan();
        Span<Range> fields = stackalloc Range[5];
        if (header.Split(fields, ':') < 5 ||
            !int.TryParse(header[fields[0]], out int pid) ||
            !long.TryParse(header[fields[3]], out long tick) || tick < 0 ||
            !DateTime.TryParseExact(header[fields[2]], "MMdd/HHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)) return;
        if (wall > _wall.AddDays(1)) wall = wall.AddYears(-1);
        long qpc = MapQpc(tick, wall, _uptime, _wall, _qpc);
        if (IsLive(pid, qpc)) _reducer.Apply(pid, Encoding.UTF8.GetString(body), qpc);
    }

    internal static long MapQpc(long tick, DateTime wall, long uptime, DateTime now, long qpc)
    {
        double age = uptime - tick;
        double wallAge = (now - wall).TotalMilliseconds;
        if (Math.Abs(wallAge - age) > 5000) age = wallAge;
        return qpc - (long)Math.Round(Math.Max(0, age) * Stopwatch.Frequency / 1000.0);
    }

    private bool IsLive(int pid, long qpc)
    {
        if (!_live.TryGetValue(pid, out var start))
        {
            start = processStart == null ? CloudMusicStart(pid) : processStart(pid);
            _live[pid] = start;
        }
        // Reject old boots and reused PIDs, allowing for the wall header's 1s precision.
        return start.HasValue && (_qpc - qpc) * 1000.0 / Stopwatch.Frequency <= (_wall - start.Value).TotalMilliseconds + 1000;
    }

    private static DateTime? CloudMusicStart(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName.Equals("cloudmusic", StringComparison.OrdinalIgnoreCase)
                ? process.StartTime : null;
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }
}
