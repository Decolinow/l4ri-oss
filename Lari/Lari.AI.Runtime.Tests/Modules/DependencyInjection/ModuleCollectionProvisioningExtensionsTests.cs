using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.DependencyInjection;

public sealed class ModuleCollectionProvisioningExtensionsTests
{
    [Fact]
    public void RegistersModuleCollectionProvisioningWorkerOnce()
    {
        var services = new ServiceCollection();

        services.AddLariModuleCollectionProvisioningWorker();
        services.AddLariModuleCollectionProvisioningWorker();

        var descriptor = Assert.Single(services,
            item => item.ServiceType == typeof(IHostedService));
        Assert.Equal(typeof(ModuleCollectionProvisioningService), descriptor.ImplementationType);
    }
}
