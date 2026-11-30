using Lari.AI.Api.Controllers;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Modules.Domain;

/// <summary>
/// M3: a module declaring
/// <see cref="ModuleDescriptor.RequiredCategory"/> (e.g. Kafka requires
/// EventBus, R2 above) can't be enabled while its required category has no
/// enabled module — <see cref="ModulesAdminController.Update"/> is the
/// enforcement point, refusing with a clear 409, not a silent no-op.
/// </summary>
public sealed class ModulesAdminControllerRequiredCategoryTests
{
    private static ModulesAdminController CreateController(
        IModuleRegistry moduleRegistry, IModuleEnablementStore enablement)
    {
        var controller = new ModulesAdminController(
            moduleRegistry,
            enablement,
            new ConfigurationBuilder().Build());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        return controller;
    }

    [Fact]
    public async Task Update_EnablingModuleWithUnmetRequiredCategory_ReturnsConflict()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("kafka", ModuleCategory.Streaming, "Kafka")
            {
                RequiredCategory = ModuleCategory.EventBus
            }
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        var controller = CreateController(moduleRegistry, enablement);

        var result = await controller.Update(
            "kafka", new UpdateModuleEnablementRequest(true), TestContext.Current.CancellationToken);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("EventBus", conflict.Value!.ToString());
        Assert.False((await enablement.GetAsync("default", "kafka", TestContext.Current.CancellationToken)).IsEnabled);
    }

    [Fact]
    public async Task Update_EnablingModuleWithRequiredCategorySatisfied_Succeeds()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("kafka", ModuleCategory.Streaming, "Kafka")
            {
                RequiredCategory = ModuleCategory.EventBus
            },
            new ModuleDescriptor("redis-eventbus", ModuleCategory.EventBus, "Redis Event Bus")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            "default", "redis-eventbus", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        var controller = CreateController(moduleRegistry, enablement);

        var result = await controller.Update(
            "kafka", new UpdateModuleEnablementRequest(true), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        Assert.True((await enablement.GetAsync("default", "kafka", TestContext.Current.CancellationToken)).IsEnabled);
    }

    [Fact]
    public async Task Update_DisablingModuleWithRequiredCategory_NeverBlocked()
    {
        // Disabling never needs the RequiredCategory check — only enabling does.
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("kafka", ModuleCategory.Streaming, "Kafka")
            {
                RequiredCategory = ModuleCategory.EventBus
            }
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            "default", "kafka", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        var controller = CreateController(moduleRegistry, enablement);

        var result = await controller.Update(
            "kafka", new UpdateModuleEnablementRequest(false), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        Assert.False((await enablement.GetAsync("default", "kafka", TestContext.Current.CancellationToken)).IsEnabled);
    }
}
