using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Secrets;

public sealed class CoreSecretServiceExtensionsTests
{
    [Fact]
    public void RegistersAesEncryptionFromHostConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LARI_ENCRYPTION_KEY"] = "test-key-with-enough-entropy-1234567890"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddLariCoreSecretServices();

        using var provider = services.BuildServiceProvider();
        Assert.IsType<AesEncryptionService>(provider.GetRequiredService<ISecretEncryptionService>());
    }

    [Fact]
    public void PreservesHostOverrideAndIsIdempotent()
    {
        var encryption = Mock.Of<ISecretEncryptionService>();
        var services = new ServiceCollection();
        services.AddSingleton<ISecretEncryptionService>(encryption);

        services.AddLariCoreSecretServices();
        services.AddLariCoreSecretServices();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ISecretEncryptionService));
        using var provider = services.BuildServiceProvider();
        Assert.Same(encryption, provider.GetRequiredService<ISecretEncryptionService>());
    }
}
