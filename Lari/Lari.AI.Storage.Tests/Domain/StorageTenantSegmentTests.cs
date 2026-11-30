using Lari.AI.Storage.Domain;
using Xunit;

namespace Lari.AI.Storage.Tests.Domain;

public sealed class StorageTenantSegmentTests
{
    [Theory]
    [InlineData("acme")]
    [InlineData("tenant-1")]
    [InlineData("Tenant_A.b")]
    [InlineData("_x")]
    public void LiteralId_IsUsedAsIs(string id)
        => Assert.Equal(id, StorageTenantSegment.For(id));

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".hidden")]
    [InlineData("ends.")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("tenanté")]
    public void UnsafeId_IsHashed(string id)
    {
        var segment = StorageTenantSegment.For(id);

        Assert.StartsWith("~", segment);
        Assert.Equal(33, segment.Length);
        Assert.Matches("^~[0-9a-f]{32}$", segment);
    }

    [Fact]
    public void SixtyFiveCharacters_AreHashed_SixtyFourAreLiteral()
    {
        Assert.Equal(new string('a', 64), StorageTenantSegment.For(new string('a', 64)));
        Assert.StartsWith("~", StorageTenantSegment.For(new string('a', 65)));
    }

    [Fact]
    public void HashedSegment_IsStable_AndDistinctPerId()
    {
        Assert.Equal(StorageTenantSegment.For("a/b"), StorageTenantSegment.For("a/b"));
        Assert.NotEqual(StorageTenantSegment.For("a/b"), StorageTenantSegment.For("a/c"));
    }

    [Fact]
    public void ALiteralIdThatLooksLikeAHash_CannotCollide()
    {
        // '~' is not allowed in a literal segment, so "~<hash>" is always hashed itself.
        var hashed = StorageTenantSegment.For("a/b");

        Assert.NotEqual(hashed, StorageTenantSegment.For(hashed));
    }
}
