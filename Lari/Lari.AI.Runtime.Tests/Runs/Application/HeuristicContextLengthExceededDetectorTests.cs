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

    [Theory]
    [InlineData("Unauthorized: invalid API key")]
    [InlineData("Rate limit exceeded, please retry later")]
    public void IsContextLengthExceeded_ReturnsFalseForUnrelatedErrors(string message)
    {
        Assert.False(_detector.IsContextLengthExceeded(new InvalidOperationException(message)));
    }
}
