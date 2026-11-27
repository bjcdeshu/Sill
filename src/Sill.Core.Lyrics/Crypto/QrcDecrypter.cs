#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Sill.Core.Lyrics.Crypto;

/// <summary>
/// Clean-room QQ Music QRC 8-byte modified Triple-DES + zlib payload codec.
/// </summary>
public static class QrcDecrypter
{
    private const int MaxPayloadBytes = 4 * 1024 * 1024;
    private static readonly byte[] QqTripleDesKey = "!\x40#)(*$%123ZXC!@!@#)(NHL"u8.ToArray();
    private static readonly byte[] LocalFilePrefix = "[offset:0]\n"u8.ToArray();

    public static string? DecryptHex(string? hexPayload)
    {
        if (string.IsNullOrWhiteSpace(hexPayload))
        {
            return null;
        }

        ReadOnlySpan<char> trimmed = hexPayload.AsSpan().Trim();
        if (trimmed.Length == 0 || (trimmed.Length & 1) != 0 || trimmed.Length > MaxPayloadBytes * 2)
        {
            return null;
        }

        byte[] cipher;
        try
        {
            cipher = Convert.FromHexString(trimmed);
        }
        catch (FormatException)
        {
            return null;
        }

        return DecryptBytes(cipher);
    }

    public static string? DecryptBytes(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload.Length > MaxPayloadBytes)
        {
            return null;
        }

        // Local .qrc cache files sometimes start with an ASCII "[offset:0]\n" prefix before the 8-byte blocks.
        if (payload.Length > LocalFilePrefix.Length &&
            payload[..LocalFilePrefix.Length].SequenceEqual(LocalFilePrefix) &&
            ((payload.Length - LocalFilePrefix.Length) & 7) == 0)
        {
            payload = payload[LocalFilePrefix.Length..];
        }

        if ((payload.Length & 7) != 0)
        {
            return null;
        }

        byte[] buffer = payload.ToArray();
        Span<byte> block = stackalloc byte[8];

        for (int offset = 0; offset < buffer.Length; offset += 8)
        {
            buffer.AsSpan(offset, 8).CopyTo(block);
            TransformBlock(block, DecryptSchedule[0]);
            TransformBlock(block, DecryptSchedule[1]);
            TransformBlock(block, DecryptSchedule[2]);
            block.CopyTo(buffer.AsSpan(offset, 8));
        }

        return InflateUtf8(buffer);
    }

    /// <summary>
    /// Encrypts plain UTF-8 QRC/XML text into QQ Music's zlib + modified 3DES hex representation
    /// (used for deterministic round-trip verification tests).
    /// </summary>
    internal static string EncryptToHex(string plainText)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        byte[] rawUtf8 = Encoding.UTF8.GetBytes(plainText);

        using var compressedStream = new MemoryStream();
        using (var zlib = new ZLibStream(compressedStream, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rawUtf8, 0, rawUtf8.Length);
        }

        byte[] compressed = compressedStream.ToArray();
        int paddedLength = (compressed.Length + 7) & ~7;
        byte[] buffer = new byte[paddedLength];
        Buffer.BlockCopy(compressed, 0, buffer, 0, compressed.Length);

        Span<byte> block = stackalloc byte[8];
        for (int offset = 0; offset < buffer.Length; offset += 8)
        {
            buffer.AsSpan(offset, 8).CopyTo(block);
            TransformBlock(block, EncryptSchedule[0]);
            TransformBlock(block, EncryptSchedule[1]);
            TransformBlock(block, EncryptSchedule[2]);
            block.CopyTo(buffer.AsSpan(offset, 8));
        }

        return Convert.ToHexString(buffer);
    }

    internal static string? InflateUtf8(byte[] compressed)
    {
        if (compressed.Length <= 2)
        {
            return null;
        }

        byte[]? inflated = TryDecompressZlib(compressed) ?? TryDecompressRawDeflateAfterHeader(compressed);
        if (inflated is null || inflated.Length == 0)
        {
            return null;
        }

        ReadOnlySpan<byte> span = inflated;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        // Trim any trailing NUL bytes from 8-byte block padding if raw deflate leaked them.
        while (!span.IsEmpty && span[^1] == 0)
        {
            span = span[..^1];
        }

        try
        {
            return Encoding.UTF8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static byte[]? TryDecompressZlib(byte[] data)
    {
        try
        {
            using var src = new MemoryStream(data);
            using var zlib = new ZLibStream(src, CompressionMode.Decompress);
            return ReadBounded(zlib);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static byte[]? TryDecompressRawDeflateAfterHeader(byte[] data)
    {
        try
        {
            using var src = new MemoryStream(data, 2, data.Length - 2);
            using var deflate = new DeflateStream(src, CompressionMode.Decompress);
            return ReadBounded(deflate);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    internal static byte[]? ReadBounded(Stream stream)
    {
        using var dst = new MemoryStream();
        byte[] chunk = new byte[8192];
        int total = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > MaxPayloadBytes)
            {
                return null;
            }

            dst.Write(chunk, 0, read);
        }

        return dst.ToArray();
    }

    // ---- QQ Modified DES Primitives ----

    private static readonly uint[][] SBoxes =
    {
        new uint[]
        {
            14, 4, 13, 1, 2, 15, 11, 8, 3, 10, 6, 12, 5, 9, 0, 7,
            0, 15, 7, 4, 14, 2, 13, 1, 10, 6, 12, 11, 9, 5, 3, 8,
            4, 1, 14, 8, 13, 6, 2, 11, 15, 12, 9, 7, 3, 10, 5, 0,
            15, 12, 8, 2, 4, 9, 1, 7, 5, 11, 3, 14, 10, 0, 6, 13
        },
        new uint[]
        {
            15, 1, 8, 14, 6, 11, 3, 4, 9, 7, 2, 13, 12, 0, 5, 10,
            3, 13, 4, 7, 15, 2, 8, 15, 12, 0, 1, 10, 6, 9, 11, 5,
            0, 14, 7, 11, 10, 4, 13, 1, 5, 8, 12, 6, 9, 3, 2, 15,
            13, 8, 10, 1, 3, 15, 4, 2, 11, 6, 7, 12, 0, 5, 14, 9
        },
        new uint[]
        {
            10, 0, 9, 14, 6, 3, 15, 5, 1, 13, 12, 7, 11, 4, 2, 8,
            13, 7, 0, 9, 3, 4, 6, 10, 2, 8, 5, 14, 12, 11, 15, 1,
            13, 6, 4, 9, 8, 15, 3, 0, 11, 1, 2, 12, 5, 10, 14, 7,
            1, 10, 13, 0, 6, 9, 8, 7, 4, 15, 14, 3, 11, 5, 2, 12
        },
        new uint[]
        {
            7, 13, 14, 3, 0, 6, 9, 10, 1, 2, 8, 5, 11, 12, 4, 15,
            13, 8, 11, 5, 6, 15, 0, 3, 4, 7, 2, 12, 1, 10, 14, 9,
            10, 6, 9, 0, 12, 11, 7, 13, 15, 1, 3, 14, 5, 2, 8, 4,
            3, 15, 0, 6, 10, 10, 13, 8, 9, 4, 5, 11, 12, 7, 2, 14
        },
        new uint[]
        {
            2, 12, 4, 1, 7, 10, 11, 6, 8, 5, 3, 15, 13, 0, 14, 9,
            14, 11, 2, 12, 4, 7, 13, 1, 5, 0, 15, 10, 3, 9, 8, 6,
            4, 2, 1, 11, 10, 13, 7, 8, 15, 9, 12, 5, 6, 3, 0, 14,
            11, 8, 12, 7, 1, 14, 2, 13, 6, 15, 0, 9, 10, 4, 5, 3
        },
        new uint[]
        {
            12, 1, 10, 15, 9, 2, 6, 8, 0, 13, 3, 4, 14, 7, 5, 11,
            10, 15, 4, 2, 7, 12, 9, 5, 6, 1, 13, 14, 0, 11, 3, 8,
            9, 14, 15, 5, 2, 8, 12, 3, 7, 0, 4, 10, 1, 13, 11, 6,
            4, 3, 2, 12, 9, 5, 15, 10, 11, 14, 1, 7, 6, 0, 8, 13
        },
        new uint[]
        {
            4, 11, 2, 14, 15, 0, 8, 13, 3, 12, 9, 7, 5, 10, 6, 1,
            13, 0, 11, 7, 4, 9, 1, 10, 14, 3, 5, 12, 2, 15, 8, 6,
            1, 4, 11, 13, 12, 3, 7, 14, 10, 15, 6, 8, 0, 5, 9, 2,
            6, 11, 13, 8, 1, 4, 10, 7, 9, 5, 0, 15, 14, 2, 3, 12
        },
        new uint[]
        {
            13, 2, 8, 4, 6, 15, 11, 1, 10, 9, 3, 14, 5, 0, 12, 7,
            1, 15, 13, 8, 10, 3, 7, 4, 12, 5, 6, 11, 0, 14, 9, 2,
            7, 11, 4, 1, 9, 12, 14, 2, 0, 6, 10, 13, 15, 3, 5, 8,
            2, 1, 14, 7, 4, 10, 8, 13, 15, 12, 9, 0, 3, 5, 6, 11
        }
    };

    private static readonly int[] RoundShifts = { 1, 1, 2, 2, 2, 2, 2, 2, 1, 2, 2, 2, 2, 2, 2, 1 };

    private static readonly int[] KeyPermC =
    {
        56, 48, 40, 32, 24, 16, 8, 0, 57, 49, 41, 33, 25, 17,
        9, 1, 58, 50, 42, 34, 26, 18, 10, 2, 59, 51, 43, 35
    };

    private static readonly int[] KeyPermD =
    {
        62, 54, 46, 38, 30, 22, 14, 6, 61, 53, 45, 37, 29, 21,
        13, 5, 60, 52, 44, 36, 28, 20, 12, 4, 27, 19, 11, 3
    };

    private static readonly int[] Pc2Compression =
    {
        13, 16, 10, 23, 0, 4, 2, 27, 14, 5, 20, 9,
        22, 18, 11, 3, 25, 7, 15, 6, 26, 19, 12, 1,
        40, 51, 30, 36, 46, 54, 29, 39, 50, 44, 32, 47,
        43, 48, 38, 55, 33, 52, 45, 41, 49, 35, 28, 31
    };

    private static readonly int[] InitialPermOdd =
    {
        57, 49, 41, 33, 25, 17, 9, 1, 59, 51, 43, 35, 27, 19, 11, 3,
        61, 53, 45, 37, 29, 21, 13, 5, 63, 55, 47, 39, 31, 23, 15, 7
    };

    private static readonly int[] InversePermByteOrder = { 3, 2, 1, 0, 7, 6, 5, 4 };

    private static readonly int[] PBoxPerm =
    {
        15, 6, 19, 20, 28, 11, 27, 16, 0, 14, 22, 25, 4, 17, 30, 9,
        1, 7, 23, 13, 31, 26, 2, 8, 18, 12, 29, 5, 21, 10, 3, 24
    };

    // Initialized after all permutation and S-box tables above for thread-safe .cctor ordering.
    private static readonly uint[][][] DecryptSchedule = CreateTripleSchedule(encrypt: false);
    private static readonly uint[][][] EncryptSchedule = CreateTripleSchedule(encrypt: true);

    private static uint[][][] CreateTripleSchedule(bool encrypt)
    {
        var schedule = new uint[3][][];
        for (int stage = 0; stage < 3; stage++)
        {
            schedule[stage] = new uint[16][];
            for (int r = 0; r < 16; r++)
            {
                schedule[stage][r] = new uint[6];
            }
        }

        if (encrypt)
        {
            BuildSubkeys(QqTripleDesKey.AsSpan(0, 8), schedule[0], reverseRounds: false);
            BuildSubkeys(QqTripleDesKey.AsSpan(8, 8), schedule[1], reverseRounds: true);
            BuildSubkeys(QqTripleDesKey.AsSpan(16, 8), schedule[2], reverseRounds: false);
        }
        else
        {
            BuildSubkeys(QqTripleDesKey.AsSpan(0, 8), schedule[2], reverseRounds: true);
            BuildSubkeys(QqTripleDesKey.AsSpan(8, 8), schedule[1], reverseRounds: false);
            BuildSubkeys(QqTripleDesKey.AsSpan(16, 8), schedule[0], reverseRounds: true);
        }

        return schedule;
    }

    private static void BuildSubkeys(ReadOnlySpan<byte> key8, uint[][] roundKeys, bool reverseRounds)
    {
        uint c = 0;
        uint d = 0;
        for (int i = 0; i < 28; i++)
        {
            c |= ExtractWordBit(key8, KeyPermC[i], 31 - i);
            d |= ExtractWordBit(key8, KeyPermD[i], 31 - i);
        }

        for (int round = 0; round < 16; round++)
        {
            int shift = RoundShifts[round];
            c = ((c << shift) | (c >> (28 - shift))) & 0xFFFF_FFF0u;
            d = ((d << shift) | (d >> (28 - shift))) & 0xFFFF_FFF0u;

            int dstRound = reverseRounds ? 15 - round : round;
            uint[] rk = roundKeys[dstRound];
            Array.Clear(rk, 0, rk.Length);

            for (int j = 0; j < 24; j++)
            {
                rk[j / 8] |= ExtractStateBit(c, Pc2Compression[j], 7 - (j % 8));
            }

            for (int j = 24; j < 48; j++)
            {
                rk[j / 8] |= ExtractStateBit(d, Pc2Compression[j] - 27, 7 - (j % 8));
            }
        }
    }

    private static void TransformBlock(Span<byte> block8, uint[][] roundKeys)
    {
        uint left = 0;
        uint right = 0;
        for (int i = 0; i < 32; i++)
        {
            int bitPos = InitialPermOdd[i];
            left |= ExtractWordBit(block8, bitPos, 31 - i);
            right |= ExtractWordBit(block8, bitPos - 1, 31 - i);
        }

        for (int r = 0; r < 15; r++)
        {
            uint nextLeft = right;
            right = Feistel(right, roundKeys[r]) ^ left;
            left = nextLeft;
        }

        left = Feistel(right, roundKeys[15]) ^ left;

        for (int idx = 0; idx < 8; idx++)
        {
            int bit = 7 - idx;
            block8[InversePermByteOrder[idx]] = (byte)(
                ExtractStateBit(right, bit, 7) |
                ExtractStateBit(left, bit, 6) |
                ExtractStateBit(right, bit + 8, 5) |
                ExtractStateBit(left, bit + 8, 4) |
                ExtractStateBit(right, bit + 16, 3) |
                ExtractStateBit(left, bit + 16, 2) |
                ExtractStateBit(right, bit + 24, 1) |
                ExtractStateBit(left, bit + 24, 0));
        }
    }

    private static uint Feistel(uint half, uint[] rk)
    {
        uint expHi =
            ShiftTopBit(half, 31, 0) | ((half & 0xF000_0000u) >> 1) | ShiftTopBit(half, 4, 5) |
            ShiftTopBit(half, 3, 6) | ((half & 0x0F00_0000u) >> 3) | ShiftTopBit(half, 8, 11) |
            ShiftTopBit(half, 7, 12) | ((half & 0x00F0_0000u) >> 5) | ShiftTopBit(half, 12, 17) |
            ShiftTopBit(half, 11, 18) | ((half & 0x000F_0000u) >> 7) | ShiftTopBit(half, 16, 23);

        uint expLo =
            ShiftTopBit(half, 15, 0) | ((half & 0x0000_F000u) << 15) | ShiftTopBit(half, 20, 5) |
            ShiftTopBit(half, 19, 6) | ((half & 0x0000_0F00u) << 13) | ShiftTopBit(half, 24, 11) |
            ShiftTopBit(half, 23, 12) | ((half & 0x0000_00F0u) << 11) | ShiftTopBit(half, 28, 17) |
            ShiftTopBit(half, 27, 18) | ((half & 0x0000_000Fu) << 9) | ShiftTopBit(half, 0, 23);

        uint b0 = ((expHi >> 24) & 0xFFu) ^ rk[0];
        uint b1 = ((expHi >> 16) & 0xFFu) ^ rk[1];
        uint b2 = ((expHi >> 8) & 0xFFu) ^ rk[2];
        uint b3 = ((expLo >> 24) & 0xFFu) ^ rk[3];
        uint b4 = ((expLo >> 16) & 0xFFu) ^ rk[4];
        uint b5 = ((expLo >> 8) & 0xFFu) ^ rk[5];

        uint sOut =
            (SBoxes[0][MapSBoxIndex(b0 >> 2)] << 28) |
            (SBoxes[1][MapSBoxIndex(((b0 & 0x03u) << 4) | (b1 >> 4))] << 24) |
            (SBoxes[2][MapSBoxIndex(((b1 & 0x0Fu) << 2) | (b2 >> 6))] << 20) |
            (SBoxes[3][MapSBoxIndex(b2 & 0x3Fu)] << 16) |
            (SBoxes[4][MapSBoxIndex(b3 >> 2)] << 12) |
            (SBoxes[5][MapSBoxIndex(((b3 & 0x03u) << 4) | (b4 >> 4))] << 8) |
            (SBoxes[6][MapSBoxIndex(((b4 & 0x0Fu) << 2) | (b5 >> 6))] << 4) |
            SBoxes[7][MapSBoxIndex(b5 & 0x3Fu)];

        uint permuted = 0;
        for (int i = 0; i < PBoxPerm.Length; i++)
        {
            permuted |= ShiftTopBit(sOut, PBoxPerm[i], i);
        }

        return permuted;
    }

    private static uint ExtractWordBit(ReadOnlySpan<byte> bytes, int bitIndex, int dstShift)
    {
        int byteIdx = (bitIndex / 32) * 4 + 3 - ((bitIndex % 32) / 8);
        return (uint)((bytes[byteIdx] >> (7 - (bitIndex % 8))) & 1) << dstShift;
    }

    private static uint ExtractStateBit(uint value, int srcBitFromMsb, int dstShift)
    {
        return ((value >> (31 - srcBitFromMsb)) & 1u) << dstShift;
    }

    private static uint ShiftTopBit(uint value, int leftShift, int rightShift)
    {
        return ((value << leftShift) & 0x8000_0000u) >> rightShift;
    }

    private static int MapSBoxIndex(uint sixBits)
    {
        return (int)((sixBits & 0x20u) | ((sixBits & 0x1Fu) >> 1) | ((sixBits & 0x01u) << 4));
    }
}
