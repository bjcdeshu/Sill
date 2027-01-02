namespace Sill.Core.Media;

internal sealed class NetEaseElogDecoder
{
    private static readonly byte[] Table = BuildTable();
    private static readonly byte NewLine = (byte)Array.IndexOf(Table, (byte)'\n');
    private const int MaxLine = 1024 * 1024;
    private byte[] _line = new byte[4096];
    private int _count;
    private bool _skip;

    private static byte[] BuildTable()
    {
        var table = new byte[256];
        for (int b = 0; b < table.Length; b++)
        {
            int high = b >> 4, low = b & 0xf;
            int h = (high ^ ((low + 8) & 0xf)) & 0xf;
            table[b] = (byte)(((h << 4) + ((b >> 6) << 2) + ((~high) & 3)) & 0xff);
        }
        return table;
    }

    internal static void Decode(Span<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++) bytes[i] = Table[bytes[i]];
    }

    internal void Reset(bool skipPartial = false)
    {
        _count = 0;
        _skip = skipPartial;
    }

    internal void FinishPartialLine(ReadOnlySpan<byte> next, Action<ReadOnlySpan<byte>> consume)
    {
        if (_count == 0) return;
        int end = next.IndexOf(NewLine);
        if (end >= 0) Feed(next[..(end + 1)], consume);
    }

    // Keep an unfinished line encoded until its terminator, even across UTF-8 code points.
    internal void Feed(ReadOnlySpan<byte> bytes, Action<ReadOnlySpan<byte>> consume)
    {
        while (!bytes.IsEmpty)
        {
            int end = bytes.IndexOf(NewLine);
            var part = end < 0 ? bytes : bytes[..end];
            if (!_skip && _count + part.Length <= MaxLine)
            {
                if (_count + part.Length > _line.Length)
                    Array.Resize(ref _line, Math.Min(MaxLine, Math.Max(_line.Length * 2, _count + part.Length)));
                part.CopyTo(_line.AsSpan(_count));
                _count += part.Length;
            }
            else _skip = true;
            if (end < 0) break;
            if (!_skip && _count > 0)
            {
                var line = _line.AsSpan(0, _count);
                Decode(line);
                consume(line);
                line.Clear();
            }
            Reset();
            bytes = bytes[(end + 1)..];
        }
    }
}
