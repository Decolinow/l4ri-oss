using System.Text;
using Lari.AI.Storage.Images;
using Xunit;

namespace Lari.AI.Storage.Tests.Images;

public sealed class UserImageInspectorTests
{
    private static UserImageRejectedException Refused(byte[] bytes)
        => Assert.Throws<UserImageRejectedException>(() => UserImageInspector.Inspect(bytes));

    [Fact]
    public void A_png_a_jpeg_and_a_webp_are_recognised_by_their_bytes_with_their_size()
    {
        var png = UserImageInspector.Inspect(ImageBytes.Png(640, 480));
        var jpeg = UserImageInspector.Inspect(ImageBytes.Jpeg(1024, 768));
        var lossy = UserImageInspector.Inspect(ImageBytes.WebP(800, 600));
        var lossless = UserImageInspector.Inspect(ImageBytes.WebP(800, 600, lossless: true));
        var extended = UserImageInspector.Inspect(ImageBytes.WebP(1200, 900, extended: true));

        Assert.Equal((UserImageFormat.Png, 640, 480, "image/png"), (png.Format, png.Width, png.Height, png.ContentType));
        Assert.Equal((UserImageFormat.Jpeg, 1024, 768, "image/jpeg"), (jpeg.Format, jpeg.Width, jpeg.Height, jpeg.ContentType));
        Assert.Equal((UserImageFormat.WebP, 800, 600, "image/webp"), (lossy.Format, lossy.Width, lossy.Height, lossy.ContentType));
        Assert.Equal((800, 600), (lossless.Width, lossless.Height));
        Assert.Equal((1200, 900), (extended.Width, extended.Height));
    }

    [Fact]
    public void Text_named_like_an_image_is_not_an_image()
    {
        // The name and the client content type are never seen by the inspector; a body of plain text is refused by its bytes.
        var refused = Refused(Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>"));

        Assert.Equal(UserImageRejectedException.TypeNotSupported, refused.Code);
        Assert.Equal(415, refused.StatusCode);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0xFF })]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47 })]
    public void A_file_too_short_to_have_a_signature_is_refused(byte[] bytes)
        => Assert.Equal(UserImageRejectedException.TypeNotSupported, Refused(bytes).Code);

    [Fact]
    public void Other_image_formats_are_refused_even_with_a_valid_signature()
    {
        var gif = Encoding.ASCII.GetBytes("GIF89a").Concat(new byte[300]).ToArray();
        var bmp = new byte[] { 0x42, 0x4D }.Concat(new byte[300]).ToArray();
        var riffWave = Encoding.ASCII.GetBytes("RIFF").Concat(new byte[4]).Concat(Encoding.ASCII.GetBytes("WAVE")).ToArray();

        Assert.Equal(UserImageRejectedException.TypeNotSupported, Refused(gif).Code);
        Assert.Equal(UserImageRejectedException.TypeNotSupported, Refused(bmp).Code);
        Assert.Equal(UserImageRejectedException.TypeNotSupported, Refused(riffWave).Code);
    }

    [Theory]
    [InlineData(255, 1000)]
    [InlineData(1000, 255)]
    [InlineData(100, 100)]
    [InlineData(4097, 300)]
    [InlineData(300, 4097)]
    [InlineData(4097, 4097)]
    public void Dimensions_outside_256_to_4096_are_refused_before_any_decoding(int width, int height)
    {
        foreach (var file in new[] { ImageBytes.Png(width, height), ImageBytes.Jpeg(width, height), ImageBytes.WebP(width, height, lossless: true) })
        {
            Assert.Equal(UserImageRejectedException.Dimensions, Refused(file).Code);
        }
    }

    [Theory]
    [InlineData(256, 256)]
    [InlineData(256, 4096)]
    [InlineData(4096, 256)]
    [InlineData(4096, 4096)]
    public void The_limits_themselves_are_accepted(int width, int height)
    {
        UserImageInspector.Inspect(ImageBytes.Png(width, height));
        UserImageInspector.Inspect(ImageBytes.Jpeg(width, height));
        UserImageInspector.Inspect(ImageBytes.WebP(width, height, lossless: true));
    }

    [Fact]
    public void A_png_that_declares_a_huge_size_is_refused_by_its_header()
        => Assert.Equal(UserImageRejectedException.Dimensions, Refused(ImageBytes.Png(int.MaxValue, 300)).Code);

    [Fact]
    public void An_animated_png_or_webp_is_refused()
    {
        Assert.Equal(UserImageRejectedException.Animated, Refused(ImageBytes.Png(400, 400, animated: true)).Code);
        Assert.Equal(UserImageRejectedException.Animated, Refused(ImageBytes.WebP(400, 400, extended: true, animationFlag: true)).Code);
        Assert.Equal(UserImageRejectedException.Animated, Refused(ImageBytes.WebP(400, 400, animChunk: true)).Code);
    }

    [Fact]
    public void Bytes_after_the_end_of_the_image_are_refused()
    {
        var payload = Encoding.ASCII.GetBytes("<?php system($_GET['c']); ?>");

        Assert.Equal(UserImageRejectedException.TrailingData, Refused(ImageBytes.Png(400, 400, trailing: payload)).Code);
        Assert.Equal(UserImageRejectedException.TrailingData, Refused(ImageBytes.Jpeg(400, 400, trailing: payload)).Code);
        Assert.Equal(UserImageRejectedException.TrailingData, Refused(ImageBytes.WebP(400, 400, trailing: payload)).Code);
        // A second JPEG after the first (a multi-picture file) is the same refusal.
        Assert.Equal(UserImageRejectedException.TrailingData, Refused(ImageBytes.Jpeg(400, 400, trailing: ImageBytes.Jpeg(400, 400))).Code);
    }

    [Fact]
    public void A_marker_inside_the_exif_segment_is_not_the_end_of_the_jpeg()
    {
        // The EXIF segment holds FF D9; the walk skips it by length and finds the real end.
        var info = UserImageInspector.Inspect(ImageBytes.Jpeg(500, 500, withExifThumbnailMarker: true));
        Assert.Equal((500, 500), (info.Width, info.Height));
    }

    [Fact]
    public void A_truncated_file_is_malformed_never_an_exception_of_another_kind()
    {
        foreach (var whole in new[] { ImageBytes.Png(400, 400), ImageBytes.Jpeg(400, 400), ImageBytes.WebP(400, 400) })
        {
            for (var length = 0; length < whole.Length; length++)
            {
                var refused = Assert.ThrowsAny<UserImageRejectedException>(() => UserImageInspector.Inspect(whole.AsSpan(0, length)));
                Assert.True(
                    refused.Code is UserImageRejectedException.Malformed or UserImageRejectedException.TypeNotSupported or UserImageRejectedException.TrailingData,
                    $"length {length}: {refused.Code}");
            }
        }
    }

    [Fact]
    public void A_jpeg_without_its_end_marker_is_malformed()
        => Assert.Equal(UserImageRejectedException.Malformed, Refused(ImageBytes.Jpeg(400, 400, missingEoi: true)).Code);

    [Fact]
    public void A_webp_whose_riff_size_is_wrong_is_refused()
    {
        Assert.Equal(UserImageRejectedException.Malformed, Refused(ImageBytes.WebP(400, 400, riffSizeDelta: 40)).Code);
        Assert.Equal(UserImageRejectedException.TrailingData, Refused(ImageBytes.WebP(400, 400, riffSizeDelta: -2)).Code);
    }

    [Fact]
    public void A_png_chunk_that_runs_past_the_file_is_malformed()
    {
        var png = ImageBytes.Png(400, 400, beforeEnd: bytes =>
        {
            bytes.AddRange(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF });
            bytes.AddRange(Encoding.ASCII.GetBytes("zTXt"));
        });
        Assert.Equal(UserImageRejectedException.Malformed, Refused(png).Code);
    }

    [Fact]
    public void Random_bytes_after_a_valid_signature_never_throw_anything_but_a_refusal()
    {
        var random = new Random(7);
        foreach (var prefix in new[] { ImageBytes.Png(400, 400).Take(24).ToArray(), ImageBytes.Jpeg(400, 400).Take(20).ToArray(), ImageBytes.WebP(400, 400).Take(24).ToArray() })
        {
            for (var round = 0; round < 200; round++)
            {
                var noise = new byte[random.Next(0, 80)];
                random.NextBytes(noise);
                var file = prefix.Concat(noise).ToArray();
                try
                {
                    UserImageInspector.Inspect(file);
                }
                catch (UserImageRejectedException)
                {
                }
            }
        }
    }
}
