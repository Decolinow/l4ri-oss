using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using System.Collections;
using System.Reflection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Modules.Domain;

/// <summary>
/// Raised directly: MongoDB/Redis declared zero <see cref="ModuleParameterDefinition"/>s,
/// so their "Configure" panel in the admin UI showed "no configurable
/// parameters" even though they obviously have some (connection string,
/// database name) — and <see cref="ModulesAdminController.ListParameters"/>
/// only ever surfaced the tenant-stored value, so a host-pinned/read-only
/// parameter (which never has anything in <see cref="IModuleConfigStore"/>)
/// always showed <c>null</c> regardless of what was actually in effect.
/// This covers both fixes: <see cref="ModuleParameterDefinition.IsReadOnly"/>
/// (a parameter that's always host-managed, distinct from the
/// config-key-presence-based <see cref="ModuleParameterResolver.IsHostPinned"/>)
/// and resolving the displayed <c>value</c> through the same host config >
/// tenant config > default precedence used at runtime, instead of only the
/// raw tenant-stored value.
/// </summary>
public sealed class ModulesAdminControllerParameterTests
{
    private static ModulesAdminController CreateController(
        IModuleRegistry moduleRegistry,
        IModuleEnablementStore enablement,
        IModuleConfigStore? configStore = null,
        string tenantId = "default",
        ISecretEncryptionService? encryptionService = null,
        IConfiguration? configuration = null,
        IModuleActivationService? activation = null)
    {
        var controller = new ModulesAdminController(
            moduleRegistry,
            enablement,
            configuration ?? new ConfigurationBuilder().Build(),
            configStore,
            encryptionService,
            activationService: activation);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(LariClaimTypes.TenantId, tenantId)],
                    "TestAuth"))
            }
        };
        return controller;
    }

    [Fact]
    public async Task ListParameters_ForReadOnlyParameter_ReportsHostPinnedAndResolvedDefaultValue()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB")
            {
                Parameters =
                [
                    new ModuleParameterDefinition(
                        "Database", "Database Name", null,
                        IsRequired: true, IsSecret: false, DefaultValue: "lari")
                    { IsReadOnly = true }
                ]
            }
        ]);
        var controller = CreateController(moduleRegistry, new InMemoryModuleEnablementStore());

        var result = await controller.ListParameters("mongodb", TestContext.Current.CancellationToken);

        var param = SingleParameter(result);
        Assert.True((bool)GetProperty(param, "isHostPinned")!);
        Assert.Equal("lari", (string?)GetProperty(param, "value"));
    }

    [Fact]
    public async Task ListParameters_ForSecretReadOnlyParameter_MasksTheResolvedValue()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB")
            {
                Parameters =
                [
                    new ModuleParameterDefinition(
                        "ConnectionString", "Connection String", null,
                        IsRequired: true, IsSecret: true, DefaultValue: "mongodb://user:pass@mongo.invalid:27017")
                    { IsReadOnly = true }
                ]
            }
        ]);
        var controller = CreateController(moduleRegistry, new InMemoryModuleEnablementStore());

        var result = await controller.ListParameters("mongodb", TestContext.Current.CancellationToken);

        var param = SingleParameter(result);
        Assert.Equal("****", (string?)GetProperty(param, "value"));
        Assert.Equal("****", (string?)GetProperty(param, "DefaultValue"));
        Assert.DoesNotContain("pass", System.Text.Json.JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(result).Value), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListParameters_ForSecretWithNoDefault_ReturnsNullDefault_AndNonSecretDefaultIsUnmasked()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB")
            {
                Parameters =
                [
                    new ModuleParameterDefinition("ConnectionString", "Connection String", null,
                        IsRequired: true, IsSecret: true, DefaultValue: null),
                    new ModuleParameterDefinition("Database", "Database", null,
                        IsRequired: true, IsSecret: false, DefaultValue: "lari")
                ]
            }
        ]);
        var controller = CreateController(moduleRegistry, new InMemoryModuleEnablementStore());

        var result = await controller.ListParameters("mongodb", TestContext.Current.CancellationToken);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        var parameters = ((IEnumerable)GetProperty(body, "parameters")!).Cast<object>().ToList();
        Assert.Null(GetProperty(parameters[0], "DefaultValue"));
        Assert.Equal("lari", (string?)GetProperty(parameters[1], "DefaultValue"));
    }

    [Fact]
    public async Task UpdateParameter_ForReadOnlyParameter_ReturnsConflictAndNeverWrites()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB")
            {
                Parameters =
                [
                    new ModuleParameterDefinition(
                        "Database", "Database Name", null,
                        IsRequired: true, IsSecret: false, DefaultValue: "lari")
                    { IsReadOnly = true }
                ]
            }
        ]);
        var configStore = new InMemoryModuleConfigStore();
        var controller = CreateController(moduleRegistry, new InMemoryModuleEnablementStore(), configStore);

        var result = await controller.UpdateParameter(
            "mongodb", "Database", new UpdateModuleParameterRequest { Value = "attacker-db" }, TestContext.Current.CancellationToken);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("Database", conflict.Value!.ToString());
        Assert.Null(await configStore.GetAsync("default", "mongodb", "Database", TestContext.Current.CancellationToken));
    }

    private sealed class RecordingHandler : IModuleActivationHandler
    {
        public string ModuleName => "sample";
        public List<string> Changes { get; } = [];
        public Task OnEnabledAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task OnConfigurationChangedAsync(string tenantId, CancellationToken cancellationToken)
        {
            Changes.Add(tenantId);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task UpdateParameter_TellsTheHandlersOfAnEnabledModuleOnly(bool enabled, int expected)
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("sample", ModuleCategory.Persistence, "Sample")
            {
                Parameters = [new ModuleParameterDefinition("Database", "Database", null, IsRequired: true, IsSecret: false)]
            }
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("default", "sample", enabled, DateTimeOffset.UtcNow, "admin"), TestContext.Current.CancellationToken);
        var handler = new RecordingHandler();
        var activation = new ModuleActivationService(enablement, [handler], NullLogger<ModuleActivationService>.Instance);
        var controller = CreateController(moduleRegistry, enablement, new InMemoryModuleConfigStore(), activation: activation);

        var result = await controller.UpdateParameter(
            "sample", "Database", new UpdateModuleParameterRequest { Value = "db" }, TestContext.Current.CancellationToken);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(expected, handler.Changes.Count);
    }

    private static readonly string[] StorageProviderIds = ["aws-s3", "gcp-gcs", "azure-blob", "storage-local"];

    private static InMemoryModuleRegistry StorageRegistry()
        => new(StorageProviderIds.Select(id => new ModuleDescriptor(id, ModuleCategory.Storage, id)
        {
            Parameters =
            [
                new ModuleParameterDefinition("Bucket", "Bucket", null, IsRequired: true, IsSecret: false) { IsReadOnly = true },
                new ModuleParameterDefinition("ConnectionString", "Connection String", null, IsRequired: false, IsSecret: true) { IsReadOnly = true }
            ]
        }).ToArray());

    [Theory]
    [InlineData("aws-s3")]
    [InlineData("gcp-gcs")]
    [InlineData("azure-blob")]
    [InlineData("storage-local")]
    public async Task UpdateParameter_ForAReadOnlyStorageParameter_ReturnsConflictAndNeverWrites(string module)
    {
        var configStore = new InMemoryModuleConfigStore();
        var controller = CreateController(StorageRegistry(), new InMemoryModuleEnablementStore(), configStore);

        var result = await controller.UpdateParameter(
            module, "Bucket", new UpdateModuleParameterRequest { Value = "tenant-bucket" }, TestContext.Current.CancellationToken);

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Null(await configStore.GetAsync("default", module, "Bucket", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListParameters_ForAwsS3WithTheAdapterHostKey_ShowsThePinnedValueToEveryTenant()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:storage:aws-s3:Bucket"] = "b",
                ["STORAGE_AWS_S3_CONNECTION_STRING"] = "never-shown",
            })
            .Build();
        var registry = StorageRegistry();
        var tenantA = CreateController(registry, new InMemoryModuleEnablementStore(), tenantId: "tenant-a", configuration: configuration);
        var tenantB = CreateController(registry, new InMemoryModuleEnablementStore(), tenantId: "tenant-b", configuration: configuration);

        foreach (var controller in new[] { tenantA, tenantB })
        {
            var result = await controller.ListParameters("aws-s3", TestContext.Current.CancellationToken);
            var body = Assert.IsType<OkObjectResult>(result).Value!;
            var parameters = ((IEnumerable)GetProperty(body, "parameters")!).Cast<object>().ToList();

            Assert.Equal("b", (string?)GetProperty(parameters[0], "value"));
            Assert.True((bool)GetProperty(parameters[0], "isHostPinned")!);
            Assert.Equal("****", (string?)GetProperty(parameters[1], "value"));
            Assert.DoesNotContain("never-shown", System.Text.Json.JsonSerializer.Serialize(body), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ListParameters_ForAStorageSecretThatIsNotSet_ReturnsNullAndStaysPinned()
    {
        var controller = CreateController(StorageRegistry(), new InMemoryModuleEnablementStore());

        var result = await controller.ListParameters("azure-blob", TestContext.Current.CancellationToken);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        var parameters = ((IEnumerable)GetProperty(body, "parameters")!).Cast<object>().ToList();
        Assert.Null(GetProperty(parameters[1], "value"));
        Assert.True((bool)GetProperty(parameters[1], "isHostPinned")!);
    }

    [Fact]
    public async Task ListParameters_ForOrdinaryParameter_StillShowsTenantStoredValue()
    {
        // Non-read-only, non-host-pinned parameters keep working as before —
        // this guards against the ListParameters rewrite regressing the
        // existing tenant-configured-value path (e.g. OpenRouter's ApiKey).
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")
            {
                Parameters =
                [
                    new ModuleParameterDefinition(
                        "Model", "Model", null, IsRequired: true, IsSecret: false)
                ]
            }
        ]);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "default", "openrouter", "Model", "openai/gpt-4o-mini",
            IsSecret: false, DateTimeOffset.UtcNow, "admin"), TestContext.Current.CancellationToken);
        var controller = CreateController(moduleRegistry, new InMemoryModuleEnablementStore(), configStore);

        var result = await controller.ListParameters("openrouter", TestContext.Current.CancellationToken);

        var param = SingleParameter(result);
        Assert.False((bool)GetProperty(param, "isHostPinned")!);
        Assert.Equal("openai/gpt-4o-mini", (string?)GetProperty(param, "value"));
    }

    [Fact]
    public async Task UpdateParameter_StoresIndependentValuesPerTenant()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")
            {
                Parameters =
                [
                    new ModuleParameterDefinition(
                        "Model", "Model", null, IsRequired: true, IsSecret: false)
                ]
            }
        ]);
        var configStore = new InMemoryModuleConfigStore();
        var tenantA = CreateController(
            moduleRegistry, new InMemoryModuleEnablementStore(), configStore, "tenant-a");
        var tenantB = CreateController(
            moduleRegistry, new InMemoryModuleEnablementStore(), configStore, "tenant-b");

        Assert.IsType<NoContentResult>(await tenantA.UpdateParameter(
            "openrouter", "Model", new UpdateModuleParameterRequest { Value = "model-a" },
            TestContext.Current.CancellationToken));
        Assert.Null(await configStore.GetAsync(
            "tenant-b", "openrouter", "Model", TestContext.Current.CancellationToken));
        Assert.IsType<NoContentResult>(await tenantB.UpdateParameter(
            "openrouter", "Model", new UpdateModuleParameterRequest { Value = "model-b" },
            TestContext.Current.CancellationToken));

        var valueA = await configStore.GetAsync(
            "tenant-a", "openrouter", "Model", TestContext.Current.CancellationToken);
        var valueB = await configStore.GetAsync(
            "tenant-b", "openrouter", "Model", TestContext.Current.CancellationToken);
        Assert.Equal("model-a", valueA?.Value);
        Assert.Equal("model-b", valueB?.Value);
    }

    [Fact]
    public async Task ModuleEnablementIsStoredPerTenant()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")
        ]);
        var enablementStore = new InMemoryModuleEnablementStore();
        var tenantA = CreateController(
            moduleRegistry, enablementStore, tenantId: "tenant-a");
        var tenantB = CreateController(
            moduleRegistry, enablementStore, tenantId: "tenant-b");

        Assert.IsType<OkObjectResult>(await tenantA.Update(
            "openrouter", new UpdateModuleEnablementRequest(true),
            TestContext.Current.CancellationToken));
        Assert.NotNull(await enablementStore.GetAsync(
            "tenant-a", "openrouter", TestContext.Current.CancellationToken));
        var tenantBRecord = await enablementStore.GetAsync(
            "tenant-b", "openrouter", TestContext.Current.CancellationToken);
        Assert.False(tenantBRecord.IsEnabled);

        var responseB = Assert.IsType<OkObjectResult>(await tenantB.List(
            TestContext.Current.CancellationToken));
        var moduleB = Assert.Single(Assert.IsAssignableFrom<IEnumerable<object>>(responseB.Value));
        Assert.False((bool)GetProperty(moduleB, "IsEnabled")!);
    }

    [Fact]
    public async Task UpdateParameter_EncryptsSecretAndListsOnlyAMaskedValue()
    {
        const string secretValue = "provider-token-test-value";
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")
            {
                Parameters =
                [
                    new ModuleParameterDefinition(
                        "ApiKey", "API Key", null, IsRequired: false, IsSecret: true)
                ]
            }
        ]);
        var configStore = new InMemoryModuleConfigStore();
        var encryption = new AesEncryptionService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LARI_ENCRYPTION_KEY"] = "module-parameter-test-key-with-more-than-32-characters"
            })
            .Build());
        var controller = CreateController(
            moduleRegistry,
            new InMemoryModuleEnablementStore(),
            configStore,
            "tenant-a",
            encryption);

        Assert.IsType<NoContentResult>(await controller.UpdateParameter(
            "openrouter", "ApiKey", new UpdateModuleParameterRequest { Value = secretValue },
            TestContext.Current.CancellationToken));
        var persisted = await configStore.GetAsync(
            "tenant-a", "openrouter", "ApiKey", TestContext.Current.CancellationToken);
        Assert.NotNull(persisted);
        Assert.True(persisted!.IsSecret);
        Assert.DoesNotContain(secretValue, persisted.Value, StringComparison.Ordinal);

        var listed = await controller.ListParameters("openrouter", TestContext.Current.CancellationToken);
        var parameter = SingleParameter(listed);
        Assert.Equal("****", (string?)GetProperty(parameter, "value"));
    }

    /// <summary>
    /// Extracts the single item of the anonymous "parameters" collection
    /// from ListParameters' anonymous response object via reflection —
    /// needed because the response's anonymous type is compiled internal to
    /// Lari.AI.Api, so `dynamic` binding from this assembly can't see its
    /// members even though they're public at the IL level.
    /// </summary>
    private static object SingleParameter(IActionResult result)
    {
        var body = Assert.IsType<OkObjectResult>(result).Value!;
        var parameters = (IEnumerable)GetProperty(body, "parameters")!;
        return parameters.Cast<object>().Single();
    }

    private static object? GetProperty(object obj, string name)
        => obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);
}
