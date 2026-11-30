using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Hosting.Tests;

/// <summary>The Redis-first failed-login counter keeps the provider's counter as its keyed fallback.</summary>
public sealed class LoginAttemptStoreSelectionTests
{
    private const string Redis = "redis.invalid:6379,abortConnect=false";

    [Fact]
    public void WithoutAProviderCounter_TheSelectionFailsNamingTheNeed()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().UseRedisFirstLoginAttemptStore(Redis));

        Assert.Contains("ILoginAttemptStore", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheProvidersCounterMovesToTheKeyedSlot_AndRedisFirstIsTheOnlyUnkeyedRegistration()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<ILoginAttemptStore>());

        services.UseRedisFirstLoginAttemptStore(Redis);

        Assert.Single(services, d => d.ServiceType == typeof(ILoginAttemptStore) && !d.IsKeyedService);
        Assert.Single(services, d => d.ServiceType == typeof(ILoginAttemptStore)
            && d.IsKeyedService && Equals(d.ServiceKey, LoginAttemptStoreSelection.DurableKey));
    }

    [Fact]
    public void ASecondCall_ChangesNothing()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<ILoginAttemptStore>());
        services.UseRedisFirstLoginAttemptStore(Redis);
        var count = services.Count;

        services.UseRedisFirstLoginAttemptStore(Redis);

        Assert.Equal(count, services.Count);
    }
}
