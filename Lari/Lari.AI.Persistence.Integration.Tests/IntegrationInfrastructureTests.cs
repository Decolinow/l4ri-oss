using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

public sealed class IntegrationInfrastructureTests
{
    [Fact]
    public void UniqueDatabaseName_TruncatesLongPrefixesAndStaysWithinMongoLimit()
    {
        const string longPrefix = "lari_provisioner_reconcile_test";
        const string expectedPrefix = "lari_provisioner_reconcile_tes";

        var first = IntegrationInfrastructure.UniqueDatabaseName(longPrefix);
        var second = IntegrationInfrastructure.UniqueDatabaseName(longPrefix);

        Assert.Equal(63, first.Length);
        Assert.Equal(63, second.Length);
        Assert.StartsWith(expectedPrefix + "_", first);
        Assert.StartsWith(expectedPrefix + "_", second);
        Assert.NotEqual(first, second);
    }
}
