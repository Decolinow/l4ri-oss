using Lari.AI.Core.Billing.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Domain;

public class LariBudgetLimitTests
{
    [Fact]
    public void ZeroLimitBudget_IsNotUnlimited_AndBlocksAnySpend()
    {
        var budget = new LariBudget(Guid.NewGuid(), Limit: 0m);

        Assert.False(budget.IsUnlimited);
        Assert.True(budget.IsLimitExceeded(0m));
        Assert.True(budget.IsLimitExceeded(0.01m));
    }

    [Fact]
    public void UnlimitedBudget_DoesNotBlockSpend()
    {
        var budget = new LariBudget(Guid.NewGuid(), Limit: 0m, IsUnlimited: true);

        Assert.False(budget.IsLimitExceeded(0m));
        Assert.False(budget.IsLimitExceeded(1_000_000m));
    }

    [Fact]
    public void LimitedBudget_IsExceededAtTheLimit()
    {
        var budget = new LariBudget(Guid.NewGuid(), Limit: 100m);

        Assert.False(budget.IsLimitExceeded(99.99m));
        Assert.True(budget.IsLimitExceeded(100m));
    }
}
