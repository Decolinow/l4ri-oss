using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class ImageSignatureTests
{
    [Fact]
    public void TheTypeComesFromTheSignature()
    {
        Assert.Equal("image/png", ImageSignature.DetectContentType([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13]));
        Assert.Equal("image/jpeg", ImageSignature.DetectContentType([0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 0, 0, 0, 0, 0, 0]));
        Assert.Equal("image/webp", ImageSignature.DetectContentType("RIFF\0\0\0\0WEBPVP8 "u8.ToArray()));
        Assert.Equal("image/gif", ImageSignature.DetectContentType("GIF89a\0\0\0\0\0\0"u8.ToArray()));
    }

    [Fact]
    public void ATextOrAShortBodyIsNoImage()
    {
        Assert.Null(ImageSignature.DetectContentType("<html>not an image</html>"u8.ToArray()));
        Assert.Null(ImageSignature.DetectContentType([0x89, 0x50]));
    }
}
