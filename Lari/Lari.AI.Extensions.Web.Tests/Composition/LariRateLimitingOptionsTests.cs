using Lari.AI.Extensions.Web;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Composition;

public sealed class LariRateLimitingOptionsTests
{
    [Fact]
    public void WithoutSettings_TheDefaultsAreTheLimitsTheHostAlwaysHad()
    {
        var options = LariRateLimitingOptions.FromConfiguration(Build([]));

        Assert.True(options.Enabled);
        Assert.Equal(30, options.RunsPermitPerMinute);
        Assert.Equal(10, options.AuthPermitPerMinute);
        Assert.Equal(10, options.AuthPermitPerIdentifier);
        Assert.Equal(120, options.MemoryGraphPermitPerMinute);
        Assert.Equal(6, options.MemoryGraphWritePermitPerMinute);
    }

    [Fact]
    public void TheMemoryGraphLimitsAreRead()
    {
        var options = LariRateLimitingOptions.FromConfiguration(Build(new()
        {
            ["Lari:RateLimiting:MemoryGraph:PermitPerMinute"] = "60",
            ["Lari:RateLimiting:MemoryGraphWrite:PermitPerMinute"] = "3",
        }));

        Assert.Equal(60, options.MemoryGraphPermitPerMinute);
        Assert.Equal(3, options.MemoryGraphWritePermitPerMinute);
    }

    [Fact]
    public void TheSettingsOverrideTheDefaults()
    {
        var options = LariRateLimitingOptions.FromConfiguration(Build(new()
        {
            ["Lari:RateLimiting:Enabled"] = "false",
            ["Lari:RateLimiting:Runs:PermitPerMinute"] = "600",
            ["Lari:RateLimiting:Auth:PermitPerMinute"] = "50",
        }));

        Assert.False(options.Enabled);
        Assert.Equal(600, options.RunsPermitPerMinute);
        Assert.Equal(50, options.AuthPermitPerMinute);
    }

    [Fact]
    public void StoreProcess_IsTheDefault()
    {
        Assert.Equal("process", LariRateLimitingOptions.FromConfiguration(Build([])).Store);
        Assert.Equal("process", new LariRateLimitingOptions().Store);
    }

    [Theory]
    [InlineData("redis", "redis")]
    [InlineData(" Redis ", "redis")]
    [InlineData("PROCESS", "process")]
    public void TheStoreIsReadCaseInsensitively(string value, string expected)
        => Assert.Equal(expected, LariRateLimitingOptions.FromConfiguration(Build(new() { ["Lari:RateLimiting:Store"] = value })).Store);

    [Fact]
    public void AnUnknownStore_IsRefusedNamingTheKeyAndTheAllowedValues()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            LariRateLimitingOptions.FromConfiguration(Build(new() { ["Lari:RateLimiting:Store"] = "memcached" })));

        Assert.Contains("Lari:RateLimiting:Store", exception.Message);
        Assert.Contains("process, redis", exception.Message);
    }

    [Theory]
    [InlineData("Lari:RateLimiting:Runs:PermitPerMinute", "0")]
    [InlineData("Lari:RateLimiting:Runs:PermitPerMinute", "1000001")]
    [InlineData("Lari:RateLimiting:Runs:PermitPerMinute", "1.5")]
    [InlineData("Lari:RateLimiting:Auth:PermitPerMinute", "-1")]
    [InlineData("Lari:RateLimiting:Auth:PermitPerMinute", "ten")]
    [InlineData("Lari:RateLimiting:Enabled", "yes please")]
    public void AnInvalidValue_IsRefusedWithTheNameOfTheKey(string key, string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => LariRateLimitingOptions.FromConfiguration(Build(new() { [key] = value })));

        Assert.Contains(key.Replace("Lari:RateLimiting:", string.Empty), exception.Message);
    }

    private static IConfiguration Build(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
