#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Sill.Core.Lyrics.Crypto;

/// <summary>
/// Clean-room Kugou <c>krc1</c> 16-byte XOR + zlib payload codec.
/// </summary>
public static class KrcDecrypter
{
    private static readonly byte[] MagicHeader = "krc1"u8.ToArray();

    private static readonly byte[] XorKey =
    {
        0x40, 0x47, 0x61, 0x77, 0x5E, 0x32, 0x74, 0x47,
        0x51, 0x36, 0x31, 0x2D, 0xCE, 0xD2, 0x6E, 0x69
    };

    public static string? DecryptBase64(string? base64Payload)
    {
        if (string.IsNullOrWhiteSpace(base64Payload))
        {
            return null;
        }

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(base64Payload.Trim());
        }
        catch (FormatException)
        {
            return null;
        }

        return DecryptBytes(raw);
    }

    public static string? DecryptBytes(ReadOnlySpan<byte> payload)
    {
        if (payload.Length <= MagicHeader.Length)
        {
            return null;
        }

        if (!payload[..MagicHeader.Length].SequenceEqual(MagicHeader))
        {
            return null;
        }

        ReadOnlySpan<byte> body = payload[MagicHeader.Length..];
        byte[] xored = new byte[body.Length];
        for (int i = 0; i < body.Length; i++)
        {
            xored[i] = (byte)(body[i] ^ XorKey[i & 15]);
        }

        string? text = QrcDecrypter.InflateUtf8(xored);
        return text?.TrimStart('\uFEFF');
    }

    /// <summary>
    /// Encodes plain UTF-8 KRC text into <c>krc1</c> + 16-byte XOR + zlib Base64 (for deterministic tests).
    /// </summary>
    internal static byte[] EncryptToBytes(string plainKrc, bool includeUtf8Bom = true)
    {
        ArgumentNullException.ThrowIfNull(plainKrc);

        using var plainStream = new MemoryStream();
        if (includeUtf8Bom)
        {
            plainStream.Write(Encoding.UTF8.GetPreamble());
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(plainKrc);
        plainStream.Write(utf8, 0, utf8.Length);
        byte[] rawBytes = plainStream.ToArray();

        using var compressedStream = new MemoryStream();
        using (var zlib = new ZLibStream(compressedStream, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rawBytes, 0, rawBytes.Length);
        }

        byte[] compressed = compressedStream.ToArray();
        byte[] output = new byte[MagicHeader.Length + compressed.Length];
        MagicHeader.CopyTo(output, 0);

        for (int i = 0; i < compressed.Length; i++)
        {
            output[MagicHeader.Length + i] = (byte)(compressed[i] ^ XorKey[i & 15]);
        }

        return output;
    }

    internal static string EncryptToBase64(string plainKrc, bool includeUtf8Bom = true) =>
        Convert.ToBase64String(EncryptToBytes(plainKrc, includeUtf8Bom));
}
