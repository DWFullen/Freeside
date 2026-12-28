using System.Buffers.Binary;
using Freeside.Core.Media;

namespace Freeside.Core.Tests.Media;

/// <summary>Image type and pixel size read from the header, never the name (#205).</summary>
public sealed class ImageTypesTests
{
    [Fact]
    public void A_png_header_gives_its_size()
    {
        Assert.Equal(new ImageHeader(ImageTypes.Png, 1920, 1080), ImageTypes.Read(Png(1920, 1080)));
    }

    [Fact]
    public void A_jpeg_size_comes_from_its_frame_header_after_other_segments()
    {
        Assert.Equal(new ImageHeader(ImageTypes.Jpeg, 800, 600), ImageTypes.Read(Jpeg(800, 600, sof: 0xC0)));
        Assert.Equal(new ImageHeader(ImageTypes.Jpeg, 640, 480), ImageTypes.Read(Jpeg(640, 480, sof: 0xC2)));
    }

    [Fact]
    public void A_jpeg_without_a_frame_header_is_not_an_image()
    {
        byte[] bytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0, 0, 0xFF, 0xDA, 0x00, 0x02];
        Assert.Null(ImageTypes.Read(bytes));
    }

    [Fact]
    public void Webp_headers_of_each_kind_give_their_size()
    {
        Assert.Equal(new ImageHeader(ImageTypes.Webp, 1280, 720), ImageTypes.Read(WebpLossy(1280, 720)));
        Assert.Equal(new ImageHeader(ImageTypes.Webp, 400, 300), ImageTypes.Read(WebpLossless(400, 300)));
        Assert.Equal(new ImageHeader(ImageTypes.Webp, 5000, 4000), ImageTypes.Read(WebpExtended(5000, 4000)));
    }

    [Theory]
    [InlineData("%PDF-1.7\n")]
    [InlineData("GIF89a")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>")]
    [InlineData("")]
    public void Anything_else_is_not_an_image(string text) =>
        Assert.Null(ImageTypes.Read(System.Text.Encoding.ASCII.GetBytes(text)));

    [Fact]
    public void A_truncated_header_is_not_an_image()
    {
        Assert.Null(ImageTypes.Read(Png(100, 100).AsSpan(0, 18)));
        Assert.Null(ImageTypes.Read(WebpLossy(100, 100).AsSpan(0, 24)));
        Assert.Null(ImageTypes.Read(Jpeg(100, 100, 0xC0).AsSpan(0, 10)));
    }

    [Fact]
    public void A_zero_size_is_not_an_image() => Assert.Null(ImageTypes.Read(Png(0, 100)));

    internal static byte[] Png(uint width, uint height)
    {
        var b = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), 13);
        "IHDR"u8.CopyTo(b.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(20), height);
        return b;
    }

    private static byte[] Jpeg(ushort width, ushort height, byte sof)
    {
        var b = new List<byte> { 0xFF, 0xD8 };

        // An APP1 segment (where EXIF lives) and a fill byte before the frame header.
        b.AddRange([0xFF, 0xE1, 0x00, 0x08, .. "Exif"u8, 0, 0]);
        b.Add(0xFF);
        b.AddRange([0xFF, sof, 0x00, 0x11, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3]);
        b.AddRange(new byte[9]);
        return [.. b];
    }

    private static byte[] Riff(string chunk, byte[] data)
    {
        var b = new byte[20 + data.Length];
        "RIFF"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)(b.Length - 8));
        "WEBP"u8.CopyTo(b.AsSpan(8));
        System.Text.Encoding.ASCII.GetBytes(chunk).CopyTo(b, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), (uint)data.Length);
        data.CopyTo(b, 20);
        return b;
    }

    private static byte[] WebpLossy(ushort width, ushort height)
    {
        var d = new byte[10];
        d[3] = 0x9D;
        d[4] = 0x01;
        d[5] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(6), width);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), height);
        return Riff("VP8 ", d);
    }

    private static byte[] WebpLossless(uint width, uint height)
    {
        var d = new byte[5];
        d[0] = 0x2F;
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(1), (width - 1) | ((height - 1) << 14));
        return Riff("VP8L", d);
    }

    private static byte[] WebpExtended(uint width, uint height)
    {
        var d = new byte[10];
        d[4] = (byte)(width - 1);
        d[5] = (byte)((width - 1) >> 8);
        d[6] = (byte)((width - 1) >> 16);
        d[7] = (byte)(height - 1);
        d[8] = (byte)((height - 1) >> 8);
        d[9] = (byte)((height - 1) >> 16);
        return Riff("VP8X", d);
    }
}
