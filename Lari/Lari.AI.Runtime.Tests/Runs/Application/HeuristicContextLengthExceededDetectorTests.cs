using System.Net;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Runs.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class HeuristicContextLengthExceededDetectorTests
{
    private readonly HeuristicContextLengthExceededDetector _detector = new();

    [Theory]
    [InlineData("This model's maximum context length is 8192 tokens.")]
    [InlineData("Request too large: reduce the length of the messages.")]
    [InlineData("prompt exceeds the context window for this model")]
    [InlineData("Error code: 400 - context_length_exceeded")]
    [InlineData("prompt is too long: 1081476 tokens > 1000000 maximum")]
    [InlineData("The input token count (1200000) exceeds the maximum number of tokens allowed (1048575).")]
    public void IsContextLengthExceeded_MatchesKnownProviderMessages(string message)
    {
        Assert.True(_detector.IsContextLengthExceeded(new InvalidOperationException(message)));
    }

    [Fact]
    public void IsContextLengthExceeded_ChecksInnerExceptionsToo()
    {
        var inner = new InvalidOperationException("maximum context length exceeded");
        var outer = new HttpRequestException("Request failed", inner);

        Assert.True(_detector.IsContextLengthExceeded(outer));
    }

    [Fact]
    public void IsContextLengthExceeded_TrustsTheCategoryOfAProviderAdapter()
    {
        var failure = new LariException(LariErrorCategory.ContextLimitExceeded, "Anthropic API returned HTTP 413 (request_too_large).");

        Assert.True(_detector.IsContextLengthExceeded(failure));
    }

    [Theory]
    [InlineData(LariErrorCategory.RateLimited)]
    [InlineData(LariErrorCategory.ProviderQuotaExceeded)]
    [InlineData(LariErrorCategory.BudgetExceeded)]
    [InlineData(LariErrorCategory.Unauthorized)]
    public void IsContextLengthExceeded_KeepsAnotherKnownRefusalWhateverItsTextSays(LariErrorCategory category)
    {
        var failure = new LariException(category, "maximum context length");

        Assert.False(_detector.IsContextLengthExceeded(failure));
    }

    [Fact]
    public void IsContextLengthExceeded_MatchesARequestEntityTooLargeStatus()
    {
        var failure = new HttpRequestException("Response status code does not indicate success.", null, HttpStatusCode.RequestEntityTooLarge);

        Assert.True(_detector.IsContextLengthExceeded(failure));
    }

    [Theory]
    [InlineData("Unauthorized: invalid API key")]
    [InlineData("Rate limit exceeded, please retry later")]
    public void IsContextLengthExceeded_ReturnsFalseForUnrelatedErrors(string message)
    {
        Assert.False(_detector.IsContextLengthExceeded(new InvalidOperationException(message)));
    }
}
