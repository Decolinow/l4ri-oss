using System.Text;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliTextDecoderTests
{
    [Fact]
    public void ValidUtf8IsDecoded()
    {
        Assert.True(CliTextDecoder.TryDecode(Encoding.UTF8.GetBytes("héllo"), out var text));
        Assert.Equal("héllo", text);
    }

    [Fact]
    public void AByteOrderMarkIsStripped()
    {
        Assert.True(CliTextDecoder.TryDecode([0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i'], out var text));
        Assert.Equal("hi", text);
    }

    [Fact]
    public void Utf16BytesAreRefused() =>
        Assert.False(CliTextDecoder.TryDecode(Encoding.Unicode.GetBytes("hi"), out _));

    [Fact]
    public void ATruncatedSequenceIsRefused() =>
        Assert.False(CliTextDecoder.TryDecode([0xE2, 0x82], out _));

    [Fact]
    public void ANulCharacterIsRefused() =>
        Assert.False(CliTextDecoder.TryDecode([(byte)'a', 0, (byte)'b'], out _));
}
