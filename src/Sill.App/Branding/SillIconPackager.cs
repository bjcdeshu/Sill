#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace Sill.App.Branding;

public readonly record struct IcoFrameEntry(
    int Width,
    int Height,
    ushort Planes,
    ushort BitCount,
    int PayloadLength,
    int PayloadOffset,
    bool IsPngEncoded);

/// <summary>
/// Deterministic multi-size Windows <c>.ico</c> packager emitting 8 frames
/// (<c>16, 20, 24, 32, 48, 64</c> as 32bpp ARGB BMP DIB + 1bpp AND mask; <c>128, 256</c> as PNG).
/// </summary>
public static class SillIconPackager
{
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static byte[] BuildMultiSizeIcoBytes(ReadOnlySpan<int> sizes = default, bool dimmed = false)
    {
        ReadOnlySpan<int> frameSizes = sizes.IsEmpty ? SillIconGeometry.StandardIcoSizes : sizes;
        int count = frameSizes.Length;
        if (count == 0)
        {
            throw new ArgumentException("At least one icon size is required.", nameof(sizes));
        }

        var payloads = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            int sz = Math.Clamp(frameSizes[i], 16, 256);
            using Bitmap bmp = SillVectorIconFactory.RenderVectorBitmap(sz, dimmed);
            payloads[i] = sz >= 128
                ? EncodePngFrame(bmp)
                : EncodeBmpDib32Frame(bmp);
        }

        int headerAndDirBytes = 6 + count * 16;
        int totalBytes = headerAndDirBytes;
        for (int i = 0; i < count; i++)
        {
            totalBytes += payloads[i].Length;
        }

        byte[] ico = new byte[totalBytes];
        Span<byte> span = ico;

        // ICONDIR header: idReserved = 0, idType = 1 (.ico), idCount = count
        BinaryPrimitives.WriteUInt16LittleEndian(span[0..2], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..4], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], (ushort)count);

        int runningOffset = headerAndDirBytes;
        for (int i = 0; i < count; i++)
        {
            int sz = Math.Clamp(frameSizes[i], 16, 256);
            byte[] payload = payloads[i];
            Span<byte> entry = span.Slice(6 + i * 16, 16);

            entry[0] = sz >= 256 ? (byte)0 : (byte)sz; // bWidth
            entry[1] = sz >= 256 ? (byte)0 : (byte)sz; // bHeight
            entry[2] = 0; // bColorCount
            entry[3] = 0; // bReserved
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..6], 1);  // wPlanes
            BinaryPrimitives.WriteUInt16LittleEndian(entry[6..8], 32); // wBitCount
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..12], (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..16], (uint)runningOffset);

            payload.CopyTo(span.Slice(runningOffset, payload.Length));
            runningOffset += payload.Length;
        }

        return ico;
    }

    public static void WriteIcoFile(string outputPath, bool dimmed = false)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path must not be empty.", nameof(outputPath));
        }

        string fullPath = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] bytes = BuildMultiSizeIcoBytes(SillIconGeometry.StandardIcoSizes, dimmed);
        File.WriteAllBytes(fullPath, bytes);
    }

    public static IReadOnlyList<IcoFrameEntry> ParseIcoFrames(ReadOnlySpan<byte> icoBytes)
    {
        if (icoBytes.Length < 22)
        {
            throw new InvalidDataException("ICO buffer is smaller than minimum header + 1 entry.");
        }

        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[0..2]);
        ushort iconType = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[2..4]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes[4..6]);
        if (reserved != 0 || iconType != 1 || count == 0)
        {
            throw new InvalidDataException($"Invalid ICONDIR header: reserved={reserved}, type={iconType}, count={count}.");
        }

        int dirEnd = 6 + count * 16;
        if (icoBytes.Length < dirEnd)
        {
            throw new InvalidDataException("ICO buffer truncated inside ICONDIRENTRY table.");
        }

        var entries = new List<IcoFrameEntry>(count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> e = icoBytes.Slice(6 + i * 16, 16);
            int w = e[0] == 0 ? 256 : e[0];
            int h = e[1] == 0 ? 256 : e[1];
            ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(e[4..6]);
            ushort bpp = BinaryPrimitives.ReadUInt16LittleEndian(e[6..8]);
            uint lenU = BinaryPrimitives.ReadUInt32LittleEndian(e[8..12]);
            uint offsetU = BinaryPrimitives.ReadUInt32LittleEndian(e[12..16]);

            if (offsetU < (uint)dirEnd || lenU < 40u || (ulong)offsetU + lenU > (ulong)icoBytes.Length)
            {
                throw new InvalidDataException($"Invalid frame #{i} bounds: offset={offsetU}, length={lenU}.");
            }

            int len = (int)lenU;
            int offset = (int)offsetU;

            ReadOnlySpan<byte> payload = icoBytes.Slice(offset, len);
            bool isPng = payload.Length >= 8 && payload[..8].SequenceEqual(PngSignature);
            if (!isPng)
            {
                uint biSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[0..4]);
                int biWidth = BinaryPrimitives.ReadInt32LittleEndian(payload[4..8]);
                int biHeight = BinaryPrimitives.ReadInt32LittleEndian(payload[8..12]);
                if (biSize != 40 || biWidth != w || biHeight != h * 2)
                {
                    throw new InvalidDataException($"Invalid DIB BITMAPINFOHEADER in frame #{i}: biSize={biSize}, {biWidth}x{biHeight}.");
                }
            }

            entries.Add(new IcoFrameEntry(w, h, planes, bpp, len, offset, isPng));
        }

        return entries;
    }

    private static byte[] EncodePngFrame(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static byte[] EncodeBmpDib32Frame(Bitmap bitmap)
    {
        int w = bitmap.Width;
        int h = bitmap.Height;
        int xorStride = w * 4;
        int xorBytes = xorStride * h;
        int andStride = ((w + 31) / 32) * 4;
        int andBytes = andStride * h;

        byte[] dib = new byte[40 + xorBytes + andBytes];
        Span<byte> span = dib;

        // BITMAPINFOHEADER (40 bytes)
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], 40u);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], w);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..12], h * 2); // XOR + AND combined height
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..14], 1);   // biPlanes
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..16], 32);  // biBitCount
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], 0u);  // BI_RGB
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..24], (uint)(xorBytes + andBytes));

        BitmapData locked = bitmap.LockBits(
            new Rectangle(0, 0, w, h),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            byte[] srcRow = new byte[xorStride];
            int xorStart = 40;
            int andStart = 40 + xorBytes;

            // Bottom-up scanlines (y = h - 1 -> 0)
            for (int srcY = 0; srcY < h; srcY++)
            {
                int dstBottomUpRow = (h - 1) - srcY;
                IntPtr rowPtr = IntPtr.Add(locked.Scan0, srcY * locked.Stride);
                Marshal.Copy(rowPtr, srcRow, 0, xorStride);

                srcRow.AsSpan().CopyTo(span.Slice(xorStart + dstBottomUpRow * xorStride, xorStride));

                Span<byte> andRow = span.Slice(andStart + dstBottomUpRow * andStride, andStride);
                for (int x = 0; x < w; x++)
                {
                    byte alpha = srcRow[x * 4 + 3];
                    if (alpha == 0)
                    {
                        andRow[x >> 3] |= (byte)(1 << (7 - (x & 7)));
                    }
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(locked);
        }

        return dib;
    }
}
