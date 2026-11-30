using System.Collections.Concurrent;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.DependencyInjection;

public sealed class ModuleCollectionProvisioningServiceTests
{
    [Fact]
    public async Task ProvisionsAllCollectionsAndSkipsModulesWithoutCollections()
    {
        var registry = CreateRegistry(
            new ModuleDescriptor("empty", ModuleCategory.Plugins, "Empty"),
            ModuleWithCollections("first", "collection-a", "collection-b"),
            ModuleWithCollections("second", "collection-c"));
        var provisioned = new List<string>();
        var provisioner = new Mock<IModuleCollectionProvisioner>();
        provisioner
            .Setup(service => service.ProvisionAsync(
                It.IsAny<ModuleCollectionRequirement>(), It.IsAny<CancellationToken>()))
            .Callback<ModuleCollectionRequirement, CancellationToken>(
                (requirement, _) => provisioned.Add(requirement.CollectionName))
            .Returns(Task.CompletedTask);

        using var service = CreateService(registry, provisioner.Object);
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;

        Assert.Equal(new[] { "collection-a", "collection-b", "collection-c" }, provisioned);
    }

    [Fact]
    public async Task ContinuesProvisioningAfterOneCollectionFails()
    {
        var registry = CreateRegistry(ModuleWithCollections(
            "sample-module", "collection-fails", "collection-after-failure"));
        var attempted = new List<string>();
        var provisioner = new Mock<IModuleCollectionProvisioner>();
        provisioner
            .Setup(service => service.ProvisionAsync(
                It.IsAny<ModuleCollectionRequirement>(), It.IsAny<CancellationToken>()))
            .Returns<ModuleCollectionRequirement, CancellationToken>((requirement, _) =>
            {
                attempted.Add(requirement.CollectionName);
                return requirement.CollectionName == "collection-fails"
                    ? Task.FromException(new InvalidOperationException("synthetic collection failure"))
                    : Task.CompletedTask;
            });

        using var service = CreateService(registry, provisioner.Object);
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;

        Assert.Equal(new[] { "collection-fails", "collection-after-failure" }, attempted);
    }

    [Fact]
    public async Task StopsBeforeTheNextCollectionWhenHostCancelsProvisioning()
    {
        var registry = CreateRegistry(ModuleWithCollections(
            "sample-module", "collection-blocked", "collection-must-not-start"));
        var attempted = new ConcurrentQueue<string>();
        var firstProvisionStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var provisioner = new Mock<IModuleCollectionProvisioner>();
        provisioner
            .Setup(service => service.ProvisionAsync(
                It.IsAny<ModuleCollectionRequirement>(), It.IsAny<CancellationToken>()))
            .Callback<ModuleCollectionRequirement, CancellationToken>((requirement, _) =>
            {
                attempted.Enqueue(requirement.CollectionName);
                firstProvisionStarted.TrySetResult();
            })
            .Returns<ModuleCollectionRequirement, CancellationToken>((_, cancellationToken) =>
                Task.Delay(Timeout.Infinite, cancellationToken));

        using var service = CreateService(registry, provisioner.Object);
        await service.StartAsync(CancellationToken.None);
        await firstProvisionStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await service.ExecuteTask!);
        Assert.Equal(new[] { "collection-blocked" }, attempted);
    }

    private static IModuleRegistry CreateRegistry(params ModuleDescriptor[] modules)
    {
        var registry = new Mock<IModuleRegistry>();
        registry.Setup(service => service.ListRegistered()).Returns(modules);
        return registry.Object;
    }

    private static ModuleDescriptor ModuleWithCollections(string name, params string[] collectionNames) =>
        new(name, ModuleCategory.Plugins, name)
        {
            Collections = collectionNames
                .Select(collectionName => new ModuleCollectionRequirement(
                    collectionName, Array.Empty<ModuleIndexRequirement>()))
                .ToArray()
        };

    private static ModuleCollectionProvisioningService CreateService(
        IModuleRegistry registry,
        IModuleCollectionProvisioner provisioner) =>
        new(registry, provisioner, NullLogger<ModuleCollectionProvisioningService>.Instance);
}
