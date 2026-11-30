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
/// C2: an <see cref="ModuleDescriptor.IsCore"/> module (core
/// storage — the framework cannot run without one) previously accepted a
/// disable request through <see cref="ModulesAdminController.Update"/> with
/// zero actual effect, since nothing consumes tenant enablement for core
/// storage use. This is now refused with a clear 409, mirroring the
/// existing <c>RequiredCategory</c> enforcement pattern
/// (<see cref="ModulesAdminControllerRequiredCategoryTests"/>).
/// </summary>
public sealed class ModulesAdminControllerIsCoreTests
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
    public async Task List_WritesTheCategoryNameSoSocialAndChannelsModulesAreDistinguishable()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("meta", ModuleCategory.Social, "Facebook Page"),
            new ModuleDescriptor("whatsapp", ModuleCategory.Channels, "WhatsApp")
        ]);
        var controller = CreateController(moduleRegistry, new InMemoryModuleEnablementStore());

        var result = await controller.List(TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(ok.Value, options));
        var categories = json.RootElement.EnumerateArray()
            .ToDictionary(item => item.GetProperty("name").GetString()!, item => item.GetProperty("category").GetString());
        Assert.Equal("Social", categories["meta"]);
        Assert.Equal("Channels", categories["whatsapp"]);
    }

    [Fact]
    public async Task Update_DisablingAnIsCoreModule_ReturnsConflictAndLeavesItEnabled()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB") { IsCore = true }
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            "default", "mongodb", true, DateTimeOffset.UtcNow, "system"), cancellationToken: TestContext.Current.CancellationToken);
        var controller = CreateController(moduleRegistry, enablement);

        var result = await controller.Update(
            "mongodb", new UpdateModuleEnablementRequest(false), TestContext.Current.CancellationToken);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("mongodb", conflict.Value!.ToString());
        Assert.True((await enablement.GetAsync("default", "mongodb", TestContext.Current.CancellationToken)).IsEnabled);
    }

    [Fact]
    public async Task Update_EnablingAnIsCoreModule_NeverBlocked()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB") { IsCore = true }
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        var controller = CreateController(moduleRegistry, enablement);

        var result = await controller.Update(
            "mongodb", new UpdateModuleEnablementRequest(true), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        Assert.True((await enablement.GetAsync("default", "mongodb", TestContext.Current.CancellationToken)).IsEnabled);
    }

    [Fact]
    public async Task Update_DisablingANonCoreModule_StillWorks()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("mongodb-rag", ModuleCategory.Persistence, "MongoDB RAG Catalog")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            "default", "mongodb-rag", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        var controller = CreateController(moduleRegistry, enablement);

        var result = await controller.Update(
            "mongodb-rag", new UpdateModuleEnablementRequest(false), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        Assert.False((await enablement.GetAsync("default", "mongodb-rag", TestContext.Current.CancellationToken)).IsEnabled);
    }
}
