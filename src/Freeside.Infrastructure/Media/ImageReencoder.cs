using Freeside.Core.Media;
using SkiaSharp;

namespace Freeside.Infrastructure.Media;

/// <summary>One re-encoded image: WebP bytes and their pixel size.</summary>
public sealed record EncodedImage(byte[] Bytes, int Width, int Height)
{
    public string Sha256 => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Bytes));
}

/// <summary>An original that can't be used, with a reason safe to show the developer.</summary>
public sealed class ImageRejectedException(string message) : Exception(message);

/// <summary>
/// Decodes an original and re-encodes it as WebP in a full size and a thumbnail (#205, ADR 0017).
/// Only pixels survive: no EXIF (GPS, camera, timestamps), XMP, ICC profile or other chunk of the
/// original reaches the output, and the pixels are converted to sRGB first. EXIF orientation is
/// applied before it's dropped, so photos still face the right way. Animated originals keep their
/// first frame. Runs in the worker only, after the malware scan, on originals that already passed
/// the header checks in <see cref="ImageTypes"/>.
/// </summary>
public static class ImageReencoder
{
    public const int FullQuality = 90;
    public const int ThumbQuality = 80;

    public static (EncodedImage Full, EncodedImage Thumb) Reencode(byte[] original, string expectedKind)
    {
        ArgumentNullException.ThrowIfNull(original);
        using var data = SKData.CreateCopy(original);
        using var codec = SKCodec.Create(data) ?? throw new ImageRejectedException("The file couldn't be read as an image.");
        var kind = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => ImageTypes.Png,
            SKEncodedImageFormat.Jpeg => ImageTypes.Jpeg,
            SKEncodedImageFormat.Webp => ImageTypes.Webp,
            _ => null,
        };
        if (kind != expectedKind)
        {
            throw new ImageRejectedException("The file isn't the image type its header says.");
        }

        var header = new ImageHeader(kind, codec.Info.Width, codec.Info.Height);
        if (TitleMedia.CheckSize(header) is { } problem)
        {
            throw new ImageRejectedException(problem);
        }

        using var decoded = Decode(codec);
        using var upright = Orient(decoded, codec.EncodedOrigin);
        return (Encode(upright, TitleMedia.FullMaxSide, FullQuality), Encode(upright, TitleMedia.ThumbMaxSide, ThumbQuality));
    }

    private static SKBitmap Decode(SKCodec codec)
    {
        using var srgb = SKColorSpace.CreateSrgb();
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul, srgb);
        var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result != SKCodecResult.Success)
        {
            bitmap.Dispose();
            throw new ImageRejectedException(result == SKCodecResult.IncompleteInput
                ? "The image is cut short; upload the whole file."
                : "The image couldn't be decoded.");
        }

        return bitmap;
    }

    // EXIF orientation, applied to the pixels because the tag itself is dropped. Each case says
    // which source pixel lands at (x, y) in the upright image.
    internal static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin is <= SKEncodedOrigin.TopLeft or > SKEncodedOrigin.LeftBottom)
        {
            return source.Copy();
        }

        int w = source.Width, h = source.Height;
        var swap = origin >= SKEncodedOrigin.LeftTop;
        var result = new SKBitmap(new SKImageInfo(swap ? h : w, swap ? w : h, source.ColorType, source.AlphaType, source.ColorSpace));
        var from = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(source.GetPixelSpan());
        var to = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.GetPixelSpan());
        var fromStride = source.RowBytes / 4;
        var toStride = result.RowBytes / 4;
        for (var y = 0; y < result.Height; y++)
        {
            for (var x = 0; x < result.Width; x++)
            {
                var (sx, sy) = origin switch
                {
                    SKEncodedOrigin.TopRight => (w - 1 - x, y),
                    SKEncodedOrigin.BottomRight => (w - 1 - x, h - 1 - y),
                    SKEncodedOrigin.BottomLeft => (x, h - 1 - y),
                    SKEncodedOrigin.LeftTop => (y, x),
                    SKEncodedOrigin.RightTop => (y, h - 1 - x),
                    SKEncodedOrigin.RightBottom => (w - 1 - y, h - 1 - x),
                    _ => (w - 1 - y, x), // LeftBottom
                };
                to[(y * toStride) + x] = from[(sy * fromStride) + sx];
            }
        }

        return result;
    }

    private static EncodedImage Encode(SKBitmap source, int side, int quality)
    {
        var (width, height) = TitleMedia.FitWithin(source.Width, source.Height, side);
        using var scaled = width == source.Width && height == source.Height
            ? source.Copy()
            : source.Resize(new SKImageInfo(width, height, source.ColorType, source.AlphaType, source.ColorSpace), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
              ?? throw new ImageRejectedException("The image couldn't be resized.");
        using var pixels = scaled.PeekPixels();
        using var encoded = pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality))
            ?? throw new ImageRejectedException("The image couldn't be re-encoded.");
        return new EncodedImage(encoded.ToArray(), width, height);
    }
}
