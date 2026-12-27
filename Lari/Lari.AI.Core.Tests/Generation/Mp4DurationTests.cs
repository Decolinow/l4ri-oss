using System.Buffers.Binary;
using Lari.AI.Core.Generation.Download;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class Mp4DurationTests
{
    private static byte[] Box(string type, params byte[][] children)
    {
        var body = children.SelectMany(c => c).ToArray();
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] Mvhd(uint timescale, uint duration)
    {
        var body = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(12), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), duration);
        return Box("mvhd", body);
    }

    [Fact]
    public void ReadsTheLengthFromTheMovieHeader()
    {
        var file = Box("ftyp", new byte[8]).Concat(Box("moov", Mvhd(1000, 10_040))).ToArray();

        Assert.Equal(10, Mp4Duration.TryReadSeconds(file));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ReturnsNullWhenThereIsNoUsableHeader(int kind)
    {
        var file = kind == 0 ? new byte[] { 1, 2, 3 } : Box("moov", Mvhd(0, 0));

        Assert.Null(Mp4Duration.TryReadSeconds(file));
    }

    [Fact]
    public void ABoxThatClaimsMoreBytesThanTheFileHasIsIgnored()
    {
        var file = Box("moov", Mvhd(1000, 5000));
        BinaryPrimitives.WriteUInt32BigEndian(file, 5_000_000);

        Assert.Null(Mp4Duration.TryReadSeconds(file));
    }
}
