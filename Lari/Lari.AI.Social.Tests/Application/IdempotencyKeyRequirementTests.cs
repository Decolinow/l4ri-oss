using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Xunit;

namespace Lari.AI.Social.Tests.Application;

public sealed class IdempotencyKeyRequirementTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Check_RejectsAMissingOrBlankKey(string? key)
    {
        var failure = IdempotencyKeyRequirement.Check(new PublishableContent("x", "hi", [], IdempotencyKey: key));

        Assert.NotNull(failure);
        Assert.False(failure.IsSuccess);
        Assert.Equal("missing_idempotency_key", failure.ErrorCode);
        Assert.Equal("An idempotency key is required and must be unique per intended post.", failure.ErrorDescription);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public void Check_AcceptsANonblankKey()
        => Assert.Null(IdempotencyKeyRequirement.Check(new PublishableContent("x", "hi", [], IdempotencyKey: "post-1")));
}
