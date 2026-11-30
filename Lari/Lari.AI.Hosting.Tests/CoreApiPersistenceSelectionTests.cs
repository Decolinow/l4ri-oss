using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>The public persistence selection and the replicated-mode switch, as a host outside this repository calls them.</summary>
public sealed class CoreApiPersistenceSelectionTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => s.Value)).Build();

    [Fact]
    public void NothingConfigured_IsInMemory()
        => Assert.Equal(CoreApiPersistence.InMemory, CoreApiPersistenceSelection.ResolveProvider(Config()));

    [Fact]
    public void RedisAlone_IsNeverAProvider()
        => Assert.Equal(CoreApiPersistence.InMemory, CoreApiPersistenceSelection.ResolveProvider(Config(("ConnectionStrings:Redis", "redis:6379"))));

    [Fact]
    public void AMongoConnectionString_IsInferredBeforeAPostgresOne()
        => Assert.Equal(
            CoreApiPersistence.Mongo,
            CoreApiPersistenceSelection.ResolveProvider(Config(("ConnectionStrings:Mongo", "mongodb://m"), ("ConnectionStrings:Postgres", "Host=p"))));

    [Fact]
    public void APostgresConnectionString_IsInferredWhenMongoIsAbsent()
        => Assert.Equal(CoreApiPersistence.PostgreSql, CoreApiPersistenceSelection.ResolveProvider(Config(("ConnectionStrings:Postgres", "Host=p"))));

    [Theory]
    [InlineData("MongoDB")]
    [InlineData("  mongodb ")]
    public void TheExplicitProvider_IsCaseAndSpaceInsensitive(string value)
        => Assert.Equal(
            CoreApiPersistence.Mongo,
            CoreApiPersistenceSelection.ResolveProvider(Config(("Lari:Persistence:Provider", value), ("ConnectionStrings:Mongo", "mongodb://m"))));

    [Fact]
    public void MemoryWinsOverAConfiguredConnectionString()
        => Assert.Equal(
            CoreApiPersistence.InMemory,
            CoreApiPersistenceSelection.ResolveProvider(Config(("Lari:Persistence:Provider", "memory"), ("ConnectionStrings:Mongo", "mongodb://m"))));

    [Theory]
    [InlineData("mongodb", "ConnectionStrings:Mongo")]
    [InlineData("postgresql", "ConnectionStrings:Postgres")]
    public void AnExplicitProviderWithoutItsConnectionString_FailsNamingTheKey(string provider, string key)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => CoreApiPersistenceSelection.ResolveProvider(Config(("Lari:Persistence:Provider", provider))));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownProvider_ListsTheAllowedValues()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => CoreApiPersistenceSelection.ResolveProvider(Config(("Lari:Persistence:Provider", "sqlite"))));

        foreach (var allowed in CoreApiPersistenceSelection.Providers)
        {
            Assert.Contains(allowed, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReplicatedMode_IsOffWhenUnset()
        => Assert.False(ReplicatedModeOptions.FromConfiguration(Config()).MultiReplica);

    [Theory]
    [InlineData("true", true)]
    [InlineData(" False ", false)]
    public void ReplicatedMode_ReadsTheSwitch(string value, bool expected)
        => Assert.Equal(expected, ReplicatedModeOptions.FromConfiguration(Config((ReplicatedModeOptions.MultiReplicaKey, value))).MultiReplica);

    [Fact]
    public void ReplicatedMode_RejectsANonBooleanAndNamesTheKey()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => ReplicatedModeOptions.FromConfiguration(Config((ReplicatedModeOptions.MultiReplicaKey, "yes"))));

        Assert.Contains("Lari:Deployment:MultiReplica", error.Message, StringComparison.Ordinal);
    }
}
