using Lari.AI.Core.Paging;
using Xunit;

namespace Lari.AI.Core.Tests.Paging;

public sealed class KeysetCursorTokenTests
{
    [Fact]
    public void ARoundTrip_KeepsTheInstantAndTheId_AndIsUrlSafe()
    {
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(-3)).AddTicks(1234);
        var id = Guid.NewGuid();

        var token = KeysetCursorToken.Encode(at, id);

        Assert.Matches("^[A-Za-z0-9_-]+$", token);
        Assert.True(KeysetCursorToken.TryDecode(token, out var cursor));
        Assert.Equal(at, cursor!.Timestamp);
        Assert.Equal(id, cursor.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a token")]
    [InlineData("bm90LWE")]
    [InlineData("azEuMTIzLm5vdC1hLWd1aWQ")]
    public void ABlankOrForeignToken_IsRefused(string? token)
    {
        Assert.False(KeysetCursorToken.TryDecode(token, out var cursor));
        Assert.Null(cursor);
    }

    [Fact]
    public void ATokenLongerThanTheLimit_IsRefused()
        => Assert.False(KeysetCursorToken.TryDecode(new string('A', KeysetCursorToken.MaxLength + 1), out _));
}
