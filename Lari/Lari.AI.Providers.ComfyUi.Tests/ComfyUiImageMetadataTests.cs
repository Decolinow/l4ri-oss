using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiImageMetadataTests
{
    private static byte[] WithTextChunks()
    {
        var png = FixtureFile.ReadBytes("output.png");
        // Insert tEXt and iTXt chunks right after the 8-byte signature and the 25-byte IHDR chunk.
        var insertAt = 8 + 25;
        using var stream = new MemoryStream();
        stream.Write(png, 0, insertAt);
        WriteChunk(stream, "tEXt", Encoding.ASCII.GetBytes("prompt\0{\"secret-workflow\":1}"));
        WriteChunk(stream, "iTXt", Encoding.ASCII.GetBytes("workflow\0\0\0\0\0{\"secret-graph\":2}"));
        stream.Write(png, insertAt, png.Length - insertAt);
        return stream.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = data.Length;
        stream.Write([(byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length]);
        stream.Write(Encoding.ASCII.GetBytes(type));
        stream.Write(data);
        stream.Write([0, 0, 0, 0]);
    }

    [Fact]
    public void StripTextChunks_RemovesTextChunksAndKeepsEverythingElse()
    {
        var original = FixtureFile.ReadBytes("output.png");
        var withText = WithTextChunks();
        Assert.Contains("secret-workflow", Encoding.Latin1.GetString(withText));

        var stripped = ComfyUiPngMetadata.StripTextChunks(withText);

        Assert.DoesNotContain("secret", Encoding.Latin1.GetString(stripped));
        Assert.Equal(original, stripped);
    }

    [Fact]
    public void StripTextChunks_ReturnsATruncatedOrNonPngUnchanged()
    {
        var withText = WithTextChunks();
        var truncated = withText[..(withText.Length - 20)];
        Assert.Same(truncated, ComfyUiPngMetadata.StripTextChunks(truncated));

        var notPng = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 };
        Assert.Same(notPng, ComfyUiPngMetadata.StripTextChunks(notPng));
    }

    [Fact]
    public async Task Generate_ReturnsTheImageWithoutTextChunks_UnlessTurnedOff()
    {
        var server = new FakeComfyServer { Image = WithTextChunks() };
        var stripped = await server.Client().GenerateAsync(new ImageGenerationRequest("a door", []), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("secret", Encoding.Latin1.GetString(stripped.Images[0].Content));

        var kept = await new FakeComfyServer { Image = WithTextChunks() }.Client(Options(o => o.StripImageMetadata = false))
            .GenerateAsync(new ImageGenerationRequest("a door", []), TestContext.Current.CancellationToken);
        Assert.Contains("secret-workflow", Encoding.Latin1.GetString(kept.Images[0].Content));
    }
}
