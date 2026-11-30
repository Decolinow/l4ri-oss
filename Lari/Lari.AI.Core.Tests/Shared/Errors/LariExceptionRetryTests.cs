using Lari.AI.Core.Shared.Errors;
using Xunit;

namespace Lari.AI.Core.Tests.Shared.Errors;

public class LariExceptionRetryTests
{
    [Fact]
    public void IsRetryable_IsTrueOnlyForRateLimitedAndModelUnavailable()
    {
        var retryable = new HashSet<LariErrorCategory>
        {
            LariErrorCategory.RateLimited,
            LariErrorCategory.ModelUnavailable
        };

        foreach (var category in Enum.GetValues<LariErrorCategory>())
        {
            var exception = new LariException(category, "message");

            Assert.True(retryable.Contains(category) == exception.IsRetryable, $"Unexpected IsRetryable for {category}.");
        }
    }

    [Fact]
    public void RetryAfter_DefaultsToNull_AndCarriesTheProvidedDelay()
    {
        var defaultException = new LariException(LariErrorCategory.RateLimited, "slow down");
        var withDelay = new LariException(LariErrorCategory.RateLimited, "slow down")
        {
            RetryAfter = TimeSpan.FromSeconds(30)
        };

        Assert.Null(defaultException.RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), withDelay.RetryAfter);
    }
}
