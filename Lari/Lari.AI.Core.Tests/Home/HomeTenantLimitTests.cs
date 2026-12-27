using Lari.AI.Core.Home.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Home;

public sealed class HomeTenantLimitTests
{
    [Fact]
    public void RetentionAndNameLengthAreOptionalAndBounded()
    {
        Assert.Empty(new HomeLimits().Validate());
        Assert.Empty(new HomeLimits { AuditRetentionDays = 7, NameMaxLength = HomeLimits.LongestName }.Validate());
        Assert.Equal(
            [nameof(HomeLimits.AuditRetentionDays), nameof(HomeLimits.NameMaxLength)],
            new HomeLimits { AuditRetentionDays = 6, NameMaxLength = HomeLimits.LongestName + 1 }.Validate());
    }
}
