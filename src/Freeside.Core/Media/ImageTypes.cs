using System.Buffers.Binary;

namespace Freeside.Core.Media;

/// <summary>What an image's own bytes say it is: its format and its pixel size, read from the header.</summary>
public sealed record ImageHeader(string Kind, int Width, int Height)
{
    public long Pixels => (long)Width * Height;
}

/// <summary>
/// PNG, JPEG and WebP recognised by their content, never by the file name (#205). Reads only the
/// header, in managed code, so the web tier can check type and pixel size without decoding
/// anything: decoding (and re-encoding) happens in the worker, after the malware scan.
/// </summary>
public static class ImageTypes
{
    public const string Png = "png";
    public const string Jpeg = "jpeg";
    public const string Webp = "webp";

    /// <summary>The format and size the header shows, or null for anything else or a header that doesn't parse.</summary>
    public static ImageHeader? Read(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return ReadPng(bytes) ?? ReadWebp(bytes) ?? ReadJpeg(bytes);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            // A truncated header.
            return null;
        }
    }

    private static ImageHeader? ReadPng(ReadOnlySpan<byte> b)
    {
        if (!b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return null;
        }

        // The first chunk must be IHDR: length 13, then width and height, big-endian.
        if (BinaryPrimitives.ReadUInt32BigEndian(b.Slice(8, 4)) != 13 || !b.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return null;
        }

        return Sized(Png, BinaryPrimitives.ReadUInt32BigEndian(b.Slice(16, 4)), BinaryPrimitives.ReadUInt32BigEndian(b.Slice(20, 4)));
    }

    private static ImageHeader? ReadWebp(ReadOnlySpan<byte> b)
    {
        if (!b.StartsWith("RIFF"u8) || !b.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return null;
        }

        var chunk = b.Slice(12, 4);
        var data = b[20..];
        if (chunk.SequenceEqual("VP8X"u8))
        {
            // Flags (1), reserved (3), then canvas width - 1 and height - 1 as 24-bit little-endian.
            return Sized(Webp, U24(data[4..]) + 1u, U24(data[7..]) + 1u);
        }

        if (chunk.SequenceEqual("VP8 "u8))
        {
            // A 3-byte frame tag, the start code 9D 01 2A, then 14-bit width and height.
            if (!data.Slice(3, 3).SequenceEqual((ReadOnlySpan<byte>)[0x9D, 0x01, 0x2A]))
            {
                return null;
            }

            return Sized(Webp, BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2)) & 0x3FFFu, BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2)) & 0x3FFFu);
        }

        if (chunk.SequenceEqual("VP8L"u8))
        {
            // Signature 0x2F, then 14 bits of width - 1 and 14 bits of height - 1.
            if (data[0] != 0x2F)
            {
                return null;
            }

            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(1, 4));
            return Sized(Webp, (bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1);
        }

        return null;
    }

    private static ImageHeader? ReadJpeg(ReadOnlySpan<byte> b)
    {
        if (!b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return null;
        }

        var i = 2;
        while (i + 4 <= b.Length)
        {
            if (b[i] != 0xFF)
            {
                return null;
            }

            var marker = b[i + 1];
            if (marker == 0xFF)
            {
                // Fill byte.
                i++;
                continue;
            }

            i += 2;
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                // No length.
                continue;
            }

            if (marker is 0xD9 or 0xDA)
            {
                // End of image or start of scan before any frame header.
                return null;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i, 2));
            if (length < 2)
            {
                return null;
            }

            // SOF0 to SOF15, except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                // Length (2), precision (1), height (2), width (2).
                return Sized(Jpeg, BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i + 5, 2)), BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i + 3, 2)));
            }

            i += length;
        }

        return null;
    }

    private static uint U24(ReadOnlySpan<byte> b) => b[0] | ((uint)b[1] << 8) | ((uint)b[2] << 16);

    private static ImageHeader? Sized(string kind, uint width, uint height) =>
        width is 0 or > int.MaxValue || height is 0 or > int.MaxValue ? null : new ImageHeader(kind, (int)width, (int)height);
}
