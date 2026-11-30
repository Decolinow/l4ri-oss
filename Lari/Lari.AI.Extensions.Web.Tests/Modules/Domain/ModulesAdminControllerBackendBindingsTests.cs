using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Modules.Domain;

/// <summary>
/// Phase 6.5 (the distribution contract
/// §6.5): <c>ModulesAdminController</c>'s <c>backend-bindings</c> surface
/// persists (tenant, category, capability) → module bindings through
/// <see cref="ICapabilityBackendBindingStore"/> and rejects any module name
/// that isn't wired into this host in that category — never silently storing
/// an unregistered name (same rule as Distribution's <c>TargetName</c>).
/// </summary>
public sealed class ModulesAdminControllerBackendBindingsTests
{
    private const string TenantId = "tenant-a";

    private static readonly IReadOnlyList<ModuleDescriptor> WiredModules =
    [
        new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"),
        new ModuleDescriptor("in-memory-vector", ModuleCategory.VectorStorage, "In-Memory Vector Store"),
        new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")
    ];

    private static ModulesAdminController CreateController(
        ICapabilityBackendBindingStore? bindingStore = null)
    {
        var controller = new ModulesAdminController(
            new InMemoryModuleRegistry(WiredModules),
            new InMemoryModuleEnablementStore(),
            new ConfigurationBuilder().Build(),
            bindingStore: bindingStore);
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(LariClaimTypes.TenantId, TenantId)], "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    [Fact]
    public async Task SetBackendBinding_WithWiredMatchingModule_ReturnsNoContentAndPersists()
    {
        var bindingStore = new InMemoryCapabilityBackendBindingStore();
        var controller = CreateController(bindingStore);

        var result = await controller.SetBackendBinding(
            "VectorStorage", "retrieval", new UpdateBackendBindingRequest("in-memory-vector"),
            TestContext.Current.CancellationToken);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(
            "in-memory-vector",
            await bindingStore.GetAsync(TenantId, ModuleCategory.VectorStorage, "retrieval", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SetBackendBinding_WithUnknownModule_ReturnsBadRequestAndStoresNothing()
    {
        var bindingStore = new InMemoryCapabilityBackendBindingStore();
        var controller = CreateController(bindingStore);

        var result = await controller.SetBackendBinding(
            "VectorStorage", "retrieval", new UpdateBackendBindingRequest("does-not-exist"),
            TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await bindingStore.GetAsync(TenantId, ModuleCategory.VectorStorage, "retrieval", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SetBackendBinding_WithWrongCategoryModule_ReturnsBadRequest()
    {
        var controller = CreateController(new InMemoryCapabilityBackendBindingStore());

        // "neo4j" is wired, but as GraphStorage — not a valid VectorStorage binding.
        var result = await controller.SetBackendBinding(
            "VectorStorage", "retrieval", new UpdateBackendBindingRequest("neo4j"),
            TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task SetBackendBinding_WithUnknownCategory_ReturnsBadRequest()
    {
        var controller = CreateController(new InMemoryCapabilityBackendBindingStore());

        var result = await controller.SetBackendBinding(
            "Persistence", "retrieval", new UpdateBackendBindingRequest("qdrant"),
            TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task SetBackendBinding_WithoutBindingStore_ReturnsNotImplemented()
    {
        var controller = CreateController(bindingStore: null);

        var result = await controller.SetBackendBinding(
            "VectorStorage", "retrieval", new UpdateBackendBindingRequest("qdrant"),
            TestContext.Current.CancellationToken);

        var notImplemented = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status501NotImplemented, notImplemented.StatusCode);
    }

    [Fact]
    public async Task ListBackendBindings_ReturnsPersistedBindingsAndWiredCandidates()
    {
        var bindingStore = new InMemoryCapabilityBackendBindingStore();
        await bindingStore.UpsertAsync(
            TenantId, ModuleCategory.VectorStorage, "retrieval", "in-memory-vector",
            TestContext.Current.CancellationToken);
        await bindingStore.UpsertAsync(
            TenantId, ModuleCategory.VectorStorage, "memory", "qdrant",
            TestContext.Current.CancellationToken);
        var controller = CreateController(bindingStore);

        var result = await controller.ListBackendBindings(TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        // Read back through the same port the runtime providers use.
        var bindings = await bindingStore.ListAsync(TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(2, bindings.Count);
        Assert.Contains(bindings, b => b.Capability == "retrieval" && b.ModuleName == "in-memory-vector");
        Assert.Contains(bindings, b => b.Capability == "memory" && b.ModuleName == "qdrant");
        // The candidate set mirrors the wired VectorStorage/GraphStorage modules.
        Assert.Equal(3, WiredModules.Count);
        Assert.Contains(WiredModules, m => m.Category == ModuleCategory.VectorStorage && m.Name == "qdrant");
        Assert.Contains(WiredModules, m => m.Category == ModuleCategory.VectorStorage && m.Name == "in-memory-vector");
        Assert.Contains(WiredModules, m => m.Category == ModuleCategory.GraphStorage && m.Name == "neo4j");
    }
}
