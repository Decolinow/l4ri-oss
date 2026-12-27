using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Modules.Domain;

/// <summary>The active vector store endpoint says whether the store the runtime resolves for the tenant can be used.</summary>
public sealed class ModulesAdminControllerVectorStoreStateTests
{
    private static readonly IReadOnlyList<ModuleDescriptor> Wired =
    [
        new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
        {
            Parameters = [new ModuleParameterDefinition("Endpoint", "Endpoint", null, IsRequired: true, IsSecret: false)]
        },
        new ModuleDescriptor("in-memory-vector", ModuleCategory.VectorStorage, "In-Memory Vector Store")
    ];

    private static async Task<JsonElement> GetAsync(string? resolvedModule, bool withFactory = true, string? endpoint = null)
    {
        var token = TestContext.Current.CancellationToken;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:qdrant:Endpoint"] = endpoint })
            .Build();
        var registry = new InMemoryModuleRegistry(Wired);
        var active = new Mock<IActiveVectorStoreProvider>();
        active.Setup(p => p.GetActiveVectorStoreAsync("tenant-a", "retrieval", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(resolvedModule));
        var factory = new Mock<IVectorStoreFactory>();
        factory.SetupGet(f => f.ModuleName).Returns("qdrant");
        factory.Setup(f => f.CreateStore(It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>()))
            .Returns(Mock.Of<IVectorStore>());
        var resolver = new TenantAwareVectorStoreResolver(
            Mock.Of<IVectorStore>(), active.Object, withFactory ? [factory.Object, Mock.Of<IVectorStoreFactory>(f => f.ModuleName == "in-memory-vector")] : [],
            moduleRegistry: registry, configuration: configuration);
        var controller = new ModulesAdminController(registry, new InMemoryModuleEnablementStore(), configuration)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test")),
                    RequestServices = new ServiceCollection()
                        .AddSingleton(active.Object)
                        .AddSingleton<IVectorStoreResolver>(resolver)
                        .BuildServiceProvider()
                }
            }
        };

        var result = Assert.IsType<OkObjectResult>(await controller.GetActiveVectorStore(token));
        return JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web).GetProperty("resolved");
    }

    [Theory]
    [InlineData(null, true, null, "host_default")]
    [InlineData("in-memory-vector", true, null, "ready")]
    [InlineData("qdrant", true, "http://qdrant.invalid", "ready")]
    [InlineData("qdrant", true, null, "not_configured")]
    [InlineData("qdrant", false, "http://qdrant.invalid", "not_configured")]
    public async Task TheStateIsTheOneRetrievalWouldMeet(string? module, bool withFactory, string? endpoint, string state)
    {
        var resolved = await GetAsync(module, withFactory, endpoint);

        Assert.Equal(state, resolved.GetProperty("state").GetString());
        Assert.Equal(module, resolved.GetProperty("name").GetString());
    }

    [Fact]
    public async Task AStoreWithoutItsSettingsNamesThem()
    {
        var resolved = await GetAsync("qdrant");

        Assert.Equal("Endpoint", Assert.Single(resolved.GetProperty("missingParameters").EnumerateArray()).GetString());
    }
}
