using Freeside.Core.Media;
using Freeside.Infrastructure.Media;
using SkiaSharp;

namespace Freeside.Infrastructure.Tests.Media;

/// <summary>Re-encoding title media (#205): WebP out, metadata gone, orientation applied, sizes capped.</summary>
public sealed class ImageReencoderTests
{
    [Fact]
    public void Every_accepted_type_comes_out_as_webp_in_a_full_size_and_a_thumbnail()
    {
        foreach (var (kind, bytes) in new[] { (ImageTypes.Png, TestImages.Png(800, 450)), (ImageTypes.Webp, TestImages.Webp(800, 450)), (ImageTypes.Jpeg, TestImages.JpegWithExif(800, 450)) })
        {
            var (full, thumb) = ImageReencoder.Reencode(bytes, kind);

            Assert.Equal(ImageTypes.Webp, ImageTypes.Read(full.Bytes)?.Kind);
            Assert.Equal((800, 450), (full.Width, full.Height));
            Assert.Equal((800, 450), TestImages.SizeOf(full.Bytes));
            Assert.Equal((640, 360), (thumb.Width, thumb.Height));
            Assert.Equal((640, 360), TestImages.SizeOf(thumb.Bytes));
        }
    }

    [Fact]
    public void Exif_including_a_location_does_not_survive()
    {
        var original = TestImages.JpegWithExif(800, 450);
        Assert.True(original.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(TestImages.GpsMarker)) >= 0);

        var (full, thumb) = ImageReencoder.Reencode(original, ImageTypes.Jpeg);

        foreach (var output in new[] { full.Bytes, thumb.Bytes })
        {
            Assert.True(output.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(TestImages.GpsMarker)) < 0);
            Assert.True(output.AsSpan().IndexOf("Exif"u8) < 0);
            Assert.True(output.AsSpan().IndexOf("EXIF"u8) < 0);
            Assert.True(output.AsSpan().IndexOf("XMP "u8) < 0);
        }
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(8, false)]
    public void Exif_orientation_is_applied_to_the_pixels(ushort orientation, bool redOnTop)
    {
        // Stored 800 × 400, left red and right blue. Turned a quarter, the left half ends up on top (6) or at the bottom (8).
        var (full, _) = ImageReencoder.Reencode(TestImages.JpegWithExif(800, 400, orientation), ImageTypes.Jpeg);

        Assert.Equal((400, 800), (full.Width, full.Height));
        var top = TestImages.PixelAt(full.Bytes, 200, 100);
        var bottom = TestImages.PixelAt(full.Bytes, 200, 700);
        Assert.Equal(redOnTop, IsRed(top));
        Assert.Equal(!redOnTop, IsRed(bottom));
    }

    [Fact]
    public void Big_images_are_scaled_to_fit()
    {
        var (full, thumb) = ImageReencoder.Reencode(TestImages.Png(3840, 2160), ImageTypes.Png);

        Assert.Equal((1920, 1080), (full.Width, full.Height));
        Assert.Equal((640, 360), (thumb.Width, thumb.Height));
    }

    [Fact]
    public void Bytes_that_are_not_the_claimed_type_are_rejected()
    {
        Assert.Throws<ImageRejectedException>(() => ImageReencoder.Reencode(TestImages.Png(800, 450), ImageTypes.Jpeg));

        // A real PNG's signature and header in front of garbage.
        byte[] fake = [.. TestImages.Png(800, 450).AsSpan(0, 33), .. new byte[2000]];
        Assert.Throws<ImageRejectedException>(() => ImageReencoder.Reencode(fake, ImageTypes.Png));
    }

    [Fact]
    public void A_truncated_image_is_rejected()
    {
        var png = TestImages.Png(800, 450);
        var ex = Assert.Throws<ImageRejectedException>(() => ImageReencoder.Reencode(png.AsSpan(0, png.Length / 2).ToArray(), ImageTypes.Png));
        Assert.Contains("cut short", ex.Message, StringComparison.Ordinal);
    }

    private static bool IsRed(SKColor c) => c.Red > 200 && c.Blue < 60;
}
