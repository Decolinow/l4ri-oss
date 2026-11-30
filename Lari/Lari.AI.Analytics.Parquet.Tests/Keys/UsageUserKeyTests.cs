using Lari.AI.Analytics.Parquet.Keys;
using Xunit;

namespace Lari.AI.Analytics.Parquet.Tests.Keys;

public sealed class UsageUserKeyTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void AFixedVector_MatchesHmacSha256OfTenantSeparatorAndUser()
    {
        // python: hmac.new(secret, b"t1\x1fu1", sha256).hexdigest()
        Assert.Equal("0622fe13c0bb86f644b0615c54ed7ed51ff5653c56102161ae9af37f118d32e8", new UsageUserKey(Secret).Compute("t1", "u1"));
    }

    [Fact]
    public void ANonAsciiVector_IsComputedOverUtf8()
        => Assert.Equal("7f8763c0c614b95b90fc908825b87b68948a327ad3638f8c729b98bf99ef2227", new UsageUserKey(Secret).Compute("tenant-ã", "usér"));

    [Fact]
    public void TheSameUserHasADifferentKeyInAnotherTenant()
    {
        var key = new UsageUserKey(Secret);

        Assert.Equal("d7d1df8a0a7f0743e912ae584a913b258581365402fe3fe0edffa0cd82995198", key.Compute("t2", "u1"));
        Assert.NotEqual(key.Compute("t1", "u1"), key.Compute("t2", "u1"));
    }

    [Fact]
    public void TheKeyIsStableInsideATenant_AndDependsOnTheSecret()
    {
        Assert.Equal(new UsageUserKey(Secret).Compute("t1", "u1"), new UsageUserKey(Secret).Compute("t1", "u1"));
        Assert.NotEqual(new UsageUserKey(Secret).Compute("t1", "u1"), new UsageUserKey(Secret + "x").Compute("t1", "u1"));
    }

    [Fact]
    public void TheSeparatorKeepsTenantAndUserApart()
        => Assert.NotEqual(new UsageUserKey(Secret).Compute("ab", "c"), new UsageUserKey(Secret).Compute("a", "bc"));

    [Fact]
    public void TheKeyIsSixtyFourLowerCaseHexCharacters()
        => Assert.Matches("^[0-9a-f]{64}$", new UsageUserKey(Secret).Compute("t", "ALICE@EXAMPLE.COM"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankUserIdHasNoKey(string? userId)
        => Assert.Null(new UsageUserKey(Secret).Compute("t1", userId));

    [Fact]
    public void ASecretIsRequired()
        => Assert.Throws<ArgumentException>(() => new UsageUserKey(string.Empty));
}
