using Freeside.Core.Media;

namespace Freeside.Core.Tests.Media;

/// <summary>The title media rules (#205): pixel limits, alt text, scaling and state.</summary>
public sealed class TitleMediaTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly string _sha = new('a', 64);

    [Theory]
    [InlineData(320, 180, true)]
    [InlineData(319, 180, false)]
    [InlineData(320, 179, false)]
    [InlineData(8192, 4882, true)]
    [InlineData(8193, 200, false)]
    [InlineData(8000, 5001, false)]
    public void Pixel_limits_hold_at_their_boundaries(int width, int height, bool ok) =>
        Assert.Equal(ok, TitleMedia.CheckSize(new ImageHeader(ImageTypes.Png, width, height)) is null);

    [Theory]
    [InlineData(3840, 2160, 1920, 1920, 1080)]
    [InlineData(1080, 1920, 640, 360, 640)]
    [InlineData(1000, 500, 1920, 1000, 500)]
    [InlineData(1921, 1, 1920, 1920, 1)]
    public void Images_scale_down_to_fit_and_never_up(int width, int height, int side, int expectedWidth, int expectedHeight) =>
        Assert.Equal((expectedWidth, expectedHeight), TitleMedia.FitWithin(width, height, side));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two\nlines")]
    public void Alt_text_is_required_and_one_line(string alt) =>
        Assert.Throws<ArgumentException>(() => TitleMedia.Alt(alt));

    [Fact]
    public void Alt_text_has_a_length_limit()
    {
        Assert.Equal(new string('x', TitleMedia.MaxAltTextLength), TitleMedia.Alt(new string('x', TitleMedia.MaxAltTextLength)));
        Assert.Throws<ArgumentException>(() => TitleMedia.Alt(new string('x', TitleMedia.MaxAltTextLength + 1)));
    }

    [Fact]
    public void Media_moves_from_scanning_to_published_to_removed_and_never_back()
    {
        var media = New();
        Assert.Equal(MediaState.Scanning, media.State);
        Assert.Equal($"media/{media.Id:N}", media.BlobName);

        media.MarkPublished(_sha, 1920, 1080, new string('b', 64), 640, 360, _now);
        Assert.Equal(MediaState.Published, media.State);
        Assert.Throws<InvalidOperationException>(() => media.Reject("late", _now));

        media.Remove(_now);
        Assert.Equal(MediaState.Removed, media.State);
        Assert.Throws<InvalidOperationException>(() => media.Remove(_now));
        Assert.Throws<InvalidOperationException>(() => media.SetAltText("new", _now));
    }

    [Fact]
    public void A_rejection_is_final()
    {
        var media = New();
        media.Reject("bad bytes", _now, violation: true);
        Assert.True(media.Violation);
        Assert.Throws<InvalidOperationException>(() => media.MarkPublished(_sha, 1, 1, _sha, 1, 1, _now));
    }

    [Fact]
    public void An_original_too_big_or_too_small_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => New(bytes: TitleMedia.MaxSourceBytes + 1));
        Assert.Throws<ArgumentException>(() => New(header: new ImageHeader(ImageTypes.Png, 100, 100)));
    }

    private static TitleMedia New(long bytes = 1000, ImageHeader? header = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MediaKind.Screenshot, "A boss fight", 0, header ?? new ImageHeader(ImageTypes.Png, 1920, 1080), _sha, bytes, _now);
}
