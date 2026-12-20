using System.Buffers.Binary;
using System.IO.Compression;

namespace Fleeto.Web.Services;

/// <summary>
/// Makes a new PNG of an uploaded logo (0.9.0, STATUS-PAGES.md §4). The browser made the upload a plain PNG; here its pixels are unpacked and
/// packed again into a file of our own with nothing but the image, so no text, location or appended data of the original is published.
/// </summary>
public static class LogoImage
{
    public const int MaxWidth = 400;
    public const int MaxHeight = 160;

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The new file, or null when this is not an 8-bit RGB or RGBA PNG within the limits.</summary>
    public static byte[]? Encode(ReadOnlySpan<byte> png)
    {
        if (!png.StartsWith(Signature))
        {
            return null;
        }

        var rest = png[Signature.Length..];
        byte[]? header = null;
        using var packed = new MemoryStream();
        while (true)
        {
            if (rest.Length < 12)
            {
                return null;
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(rest);
            if (length > rest.Length - 12)
            {
                return null;
            }

            var typeAndData = rest.Slice(4, 4 + (int)length);
            if (Checksum(typeAndData) != BinaryPrimitives.ReadUInt32BigEndian(rest[(8 + (int)length)..]))
            {
                return null;
            }

            var type = typeAndData[..4];
            if (header is null != type.SequenceEqual("IHDR"u8))
            {
                return null;
            }

            if (type.SequenceEqual("IHDR"u8))
            {
                header = typeAndData[4..].ToArray();
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                packed.Write(typeAndData[4..]);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                break;
            }

            rest = rest[(12 + (int)length)..];
        }

        return Pixels(header, packed) is { } pixels ? Write(header!, pixels) : null;
    }

    private static byte[]? Pixels(byte[]? header, MemoryStream packed)
    {
        // 8 bits per channel, RGB (2) or RGBA (6), not interlaced: what a canvas makes.
        if (header is not { Length: 13 } || header[8] != 8 || header[9] is not (2 or 6) || header[10] != 0 || header[11] != 0 || header[12] != 0)
        {
            return null;
        }

        var width = BinaryPrimitives.ReadUInt32BigEndian(header);
        var height = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
        if (width is 0 or > MaxWidth || height is 0 or > MaxHeight)
        {
            return null;
        }

        var row = 1 + ((int)width * (header[9] == 6 ? 4 : 3));
        var pixels = new byte[row * (int)height];
        packed.Position = 0;
        try
        {
            using var unpack = new ZLibStream(packed, CompressionMode.Decompress);
            // Exactly the size of the image: a file that unpacks to more is refused before it is read.
            if (unpack.ReadAtLeast(pixels, pixels.Length, throwOnEndOfStream: false) != pixels.Length || unpack.ReadByte() != -1)
            {
                return null;
            }
        }
        catch (InvalidDataException)
        {
            return null;
        }

        for (var i = 0; i < pixels.Length; i += row)
        {
            if (pixels[i] > 4)
            {
                return null;
            }
        }

        return pixels;
    }

    private static byte[] Write(byte[] header, byte[] pixels)
    {
        using var packed = new MemoryStream();
        using (var pack = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            pack.Write(pixels);
        }

        using var file = new MemoryStream();
        file.Write(Signature);
        Chunk(file, "IHDR"u8, header);
        Chunk(file, "IDAT"u8, packed.ToArray());
        Chunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    /// <summary>The CRC-32 of PNG (ISO 3309), bit by bit: at most 48 KB, a few times a year.</summary>
    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
            }
        }

        return ~crc;
    }

    private static void Chunk(MemoryStream file, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
        file.Write(number);
        byte[] typeAndData = [.. type, .. data];
        file.Write(typeAndData);
        BinaryPrimitives.WriteUInt32BigEndian(number, Checksum(typeAndData));
        file.Write(number);
    }
}
