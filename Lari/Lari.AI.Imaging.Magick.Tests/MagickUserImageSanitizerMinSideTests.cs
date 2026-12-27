using ImageMagick;
using Lari.AI.Imaging.Magick;
using Lari.AI.Storage.Images;
using Xunit;

namespace Lari.AI.Imaging.Magick.Tests;

public sealed class MagickUserImageSanitizerMinSideTests
{
    [Fact]
    public async Task A_picture_smaller_than_the_limit_is_refused_even_when_the_caller_skipped_the_header_check()
    {
        var sanitizer = new MagickUserImageSanitizer();
        using var image = new MagickImage(new MagickColor("#336699"), 64, 64);
        image.Format = MagickFormat.Png;
        var source = image.ToByteArray();

        var refusal = await Assert.ThrowsAsync<UserImageRejectedException>(
            () => sanitizer.SanitizeAsync(source, UserImageFormat.Png, TestContext.Current.CancellationToken));

        Assert.Equal(UserImageRejectedException.Dimensions, refusal.Code);
    }
}
