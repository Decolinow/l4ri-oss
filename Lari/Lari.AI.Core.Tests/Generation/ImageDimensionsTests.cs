using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

/// <summary>The pixel size read from an image header, and the megapixels a result reports for a price per megapixel.</summary>
public sealed class ImageDimensionsTests
{
    private static byte[] Png(int width, int height)
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        bytes.AddRange(BigEndian(width));
        bytes.AddRange(BigEndian(height));
        bytes.AddRange(new byte[] { 8, 6, 0, 0, 0 });
        return [.. bytes];
    }

    private static byte[] BigEndian(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Jpeg(int width, int height)
        => [
            0xFF, 0xD8,
            0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0,
            0xFF, 0xDB, 0x00, 0x04, 0x00, 0x00,
            0xFF, 0xC2, 0x00, 0x11, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1];

    private static byte[] WebP(string chunk, byte[] payload)
    {
        var bytes = new List<byte>("RIFF"u8.ToArray());
        bytes.AddRange(new byte[] { 0, 0, 0, 0 });
        bytes.AddRange("WEBP"u8.ToArray());
        bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(chunk));
        bytes.AddRange(new byte[] { (byte)payload.Length, 0, 0, 0 });
        bytes.AddRange(payload);
        return [.. bytes];
    }

    [Fact]
    public void ReadsAPng() => Assert.Equal((1024, 768), ImageDimensions.TryRead(Png(1024, 768)));

    [Fact]
    public void ReadsAJpegPastItsEarlierSegments() => Assert.Equal((1920, 1080), ImageDimensions.TryRead(Jpeg(1920, 1080)));

    [Fact]
    public void ReadsAGif() => Assert.Equal((320, 200), ImageDimensions.TryRead([.. "GIF89a"u8.ToArray(), 0x40, 0x01, 0xC8, 0x00, 0, 0]));

    [Fact]
    public void ReadsALossyWebP()
    {
        // frame tag (3 bytes), start code, 14-bit width and height.
        var payload = new byte[] { 0x10, 0x02, 0x00, 0x9D, 0x01, 0x2A, 0x00, 0x04, 0x00, 0x03 };
        Assert.Equal((1024, 768), ImageDimensions.TryRead(WebP("VP8 ", payload)));
    }

    [Fact]
    public void ReadsALosslessWebP()
    {
        // signature 0x2F, then (width - 1) in 14 bits and (height - 1) in the next 14.
        uint bits = 1023u | 767u << 14;
        var payload = new byte[] { 0x2F, (byte)bits, (byte)(bits >> 8), (byte)(bits >> 16), (byte)(bits >> 24) };
        Assert.Equal((1024, 768), ImageDimensions.TryRead(WebP("VP8L", payload)));
    }

    [Fact]
    public void ReadsAnExtendedWebPCanvas()
    {
        var payload = new byte[] { 0, 0, 0, 0, 0xFF, 0x07, 0x00, 0xFF, 0x05, 0x00 }; // canvas 2048 x 1536
        Assert.Equal((2048, 1536), ImageDimensions.TryRead(WebP("VP8X", payload)));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4, 5 })]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47 })] // a truncated PNG
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF })] // a truncated JPEG
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x01 })] // a segment with an invalid length
    public void AnUnreadableImageHasNoSizeAndNeverThrows(byte[] data) => Assert.Null(ImageDimensions.TryRead(data));

    [Fact]
    public void AZeroSizeIsUnknown() => Assert.Null(ImageDimensions.TryRead(Png(0, 100)));

    [Fact]
    public void ARandomPrefixOfEveryFormatNeverThrows()
    {
        foreach (var image in new[] { Png(10, 10), Jpeg(10, 10), WebP("VP8X", new byte[10]) })
        {
            for (var length = 0; length < image.Length; length++) _ = ImageDimensions.TryRead(image.AsSpan(0, length));
        }
    }

    [Fact]
    public void AGeneratedImageTakesItsSizeFromItsHeaderButKeepsAReportedOne()
    {
        var read = new GeneratedImage(Png(1000, 500), "image/png").WithDimensionsFromContent();
        Assert.Equal((1000, 500), (read.Width, read.Height));

        var reported = new GeneratedImage(Png(1000, 500), "image/png", Width: 640, Height: 480).WithDimensionsFromContent();
        Assert.Equal((640, 480), (reported.Width, reported.Height));

        var unknown = new GeneratedImage([1, 2, 3], "image/png").WithDimensionsFromContent();
        Assert.Null(unknown.Width);
    }

    [Fact]
    public void TheMeasureOfAResultSumsTheMegapixelsOfItsImages()
    {
        var result = new ImageGenerationResult([new GeneratedImage(Png(1024, 1024), "image/png"), new GeneratedImage([], "image/png", Width: 2048, Height: 1024)], "acme");

        var measure = GenerationUsageMeasures.ForImages(result);

        Assert.Equal(2, measure.Images);
        Assert.Equal(1.048576m + 2.097152m, measure.Megapixels);
    }

    [Fact]
    public void AnImageWithoutAKnownSizeMakesTheMegapixelsUnknownNeverAPartialSum()
    {
        var result = new ImageGenerationResult([new GeneratedImage(Png(1024, 1024), "image/png"), new GeneratedImage([9, 9], "image/png")], "acme");

        Assert.Null(GenerationUsageMeasures.ForImages(result).Megapixels);
        Assert.Null(GenerationUsageMeasures.ForImages(new ImageGenerationResult([], "acme")).Megapixels);
    }
}
