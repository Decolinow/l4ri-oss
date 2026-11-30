using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Distribution.Redis.Identity
{
    /// <summary>Stand-in in the namespace of the Redis coordination code: Redis is never a persistence backend, so it is custom.</summary>
    internal abstract class FakeRedisStore { }
}

namespace Lari.AI.Persistence.MongoDB.Identity
{
    internal abstract class FakeMongoStore { }
}

namespace Lari.AI.Persistence.PostgreSql.Identity
{
    internal abstract class FakePostgresStore { }
}

namespace Lari.AI.Extensions.Web.Tests.Modules.Domain
{
    /// <summary>
    /// The Modules page reports which backend holds the host's core state, derived from the registered user store,
    /// and tells a host-configured core module apart from one that is not configured at all.
    /// </summary>
    public sealed class ModulesAdminControllerPersistenceTests
    {
        // A host-specific store: any IUserAccessStore outside the known persistence namespaces.
        private sealed class CustomUserAccessStore { }

        [Theory]
        [InlineData(typeof(InMemoryUserAccessStore), "memory", false, null)]
        [InlineData(typeof(Lari.AI.Persistence.MongoDB.Identity.FakeMongoStore), "mongodb", true, "ConnectionStrings:Mongo")]
        [InlineData(typeof(Lari.AI.Persistence.PostgreSql.Identity.FakePostgresStore), "postgresql", true, null)]
        [InlineData(typeof(CustomUserAccessStore), "custom", true, null)]
        [InlineData(typeof(Lari.AI.Distribution.Redis.Identity.FakeRedisStore), "custom", true, null)]
        public void Describe_ClassifiesTheRegisteredStore(Type storeType, string backend, bool durable, string? key)
        {
            var info = HostPersistence.Describe(storeType);

            Assert.Equal(backend, info.Backend);
            Assert.Equal(durable, info.IsDurable);
            Assert.Equal(key, info.ConfigurationKey);
        }

        [Fact]
        public void Describe_WithoutAStore_ReportsCustom()
            => Assert.Equal("custom", HostPersistence.Describe(null).Backend);

        [Fact]
        public void GetPersistence_InMemoryDefaultHost_ReportsMemory()
        {
            var services = new ServiceCollection().AddSingleton<IUserAccessStore, InMemoryUserAccessStore>();

            var json = Persistence(services);

            Assert.Equal("memory", json.GetProperty("backend").GetString());
            Assert.False(json.GetProperty("isDurable").GetBoolean());
        }

        [Fact]
        public void GetPersistence_HostWithACustomStore_ReportsCustomWithoutFailing()
        {
            var services = new ServiceCollection().AddSingleton<IUserAccessStore>(_ => new Moq.Mock<IUserAccessStore>().Object);

            var json = Persistence(services);

            Assert.Equal("custom", json.GetProperty("backend").GetString());
            Assert.True(json.GetProperty("isDurable").GetBoolean());
        }

        [Fact]
        public void GetPersistence_WhenTheStoreCannotBeBuilt_ReportsCustomInsteadOfThrowing()
        {
            var services = new ServiceCollection().AddSingleton<IUserAccessStore>(
                _ => throw new InvalidOperationException("backend down"));

            Assert.Equal("custom", Persistence(services).GetProperty("backend").GetString());
        }

        [Fact]
        public void GetPersistence_WithoutAnyStore_ReportsCustom()
            => Assert.Equal("custom", Persistence(new ServiceCollection()).GetProperty("backend").GetString());

        [Fact]
        public async Task List_CoreModule_NamesTheHostSettingAndANonCoreOneNames_None()
        {
            var registry = new InMemoryModuleRegistry([
                new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB") { IsCore = true },
                new ModuleDescriptor("custom-core", ModuleCategory.Persistence, "Custom") { IsCore = true, HostConfigurationKey = "Custom:Key" },
                new ModuleDescriptor("redis-event-bus", ModuleCategory.EventBus, "Redis Event Bus"),
            ]);

            var items = await ListAsync(registry);

            Assert.Equal("ConnectionStrings:Mongo", items["mongodb"].GetProperty("hostConfigurationKey").GetString());
            Assert.Equal("Custom:Key", items["custom-core"].GetProperty("hostConfigurationKey").GetString());
            Assert.Equal(JsonValueKind.Null, items["redis-event-bus"].GetProperty("hostConfigurationKey").ValueKind);
        }

        [Fact]
        public async Task List_CoreModule_IsReportedEnabledWithoutARecordAndANonCoreOneIsNot()
        {
            var registry = new InMemoryModuleRegistry([
                new ModuleDescriptor("mongodb", ModuleCategory.Persistence, "MongoDB") { IsCore = true },
                new ModuleDescriptor("optional", ModuleCategory.Plugins, "Optional"),
            ]);

            var items = await ListAsync(registry);

            Assert.True(items["mongodb"].GetProperty("isEnabled").GetBoolean());
            Assert.Equal(JsonValueKind.Null, items["mongodb"].GetProperty("updatedAt").ValueKind);
            Assert.False(items["optional"].GetProperty("isEnabled").GetBoolean());
        }

        [Fact]
        public async Task List_ModuleNobodyChanged_HasNoUpdateTimeButAStoredOneDoes()
        {
            var registry = new InMemoryModuleRegistry([
                new ModuleDescriptor("untouched", ModuleCategory.Plugins, "Untouched"),
                new ModuleDescriptor("changed", ModuleCategory.Plugins, "Changed"),
            ]);
            var enablement = new InMemoryModuleEnablementStore();
            await enablement.UpsertAsync(
                new ModuleEnablementRecord("default", "changed", true, DateTimeOffset.UtcNow, "admin-1"),
                TestContext.Current.CancellationToken);

            var items = await ListAsync(registry, enablement);

            Assert.Equal(JsonValueKind.Null, items["untouched"].GetProperty("updatedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, items["untouched"].GetProperty("updatedBy").ValueKind);
            Assert.Equal("admin-1", items["changed"].GetProperty("updatedBy").GetString());
        }

        [Fact]
        public async Task List_ReportsRequiredParametersWithoutAValue_ExceptWhenTheHostPinsThem()
        {
            var parameters = new[]
            {
                new ModuleParameterDefinition("ApiKey", "API key", null, IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("Model", "Model", null, IsRequired: true, IsSecret: false, DefaultValue: "m-1"),
            };
            var registry = new InMemoryModuleRegistry([
                new ModuleDescriptor("needs-key", ModuleCategory.ModelProvider, "Needs key") { Parameters = parameters },
                new ModuleDescriptor("pinned", ModuleCategory.ModelProvider, "Pinned") { Parameters = parameters },
            ]);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:pinned:ApiKey"] = "k" })
                .Build();

            var items = await ListAsync(registry, configuration: configuration);

            var missing = items["needs-key"].GetProperty("missingRequiredParameters").EnumerateArray()
                .Select(value => value.GetString()).ToArray();
            Assert.Equal(["ApiKey"], missing);
            Assert.Empty(items["pinned"].GetProperty("missingRequiredParameters").EnumerateArray());
        }

        [Fact]
        public async Task List_NeverReportsAReadOnlyRequiredParameterAsMissing()
        {
            // The Redis locks-and-cache module declares the connection string the host was started with as a required,
            // read-only parameter: a tenant cannot fill it in, so the module must not show as needing configuration.
            var registry = new InMemoryModuleRegistry([
                new ModuleDescriptor("host-connected", ModuleCategory.Cache, "Host connected")
                {
                    Parameters =
                    [
                        new ModuleParameterDefinition("ConnectionString", "Connection string", null, IsRequired: true, IsSecret: true)
                        {
                            IsReadOnly = true
                        },
                    ]
                },
            ]);

            var items = await ListAsync(registry);

            Assert.Empty(items["host-connected"].GetProperty("missingRequiredParameters").EnumerateArray());
        }

        private static JsonElement Persistence(IServiceCollection services)
        {
            var controller = CreateController(new InMemoryModuleRegistry([]), new InMemoryModuleEnablementStore(), null, services);
            var ok = Assert.IsType<OkObjectResult>(controller.GetPersistence());
            return ToJson(ok.Value!);
        }

        private static async Task<Dictionary<string, JsonElement>> ListAsync(
            InMemoryModuleRegistry registry,
            InMemoryModuleEnablementStore? enablement = null,
            IConfiguration? configuration = null)
        {
            var controller = CreateController(registry, enablement ?? new InMemoryModuleEnablementStore(), configuration, new ServiceCollection());
            var ok = Assert.IsType<OkObjectResult>(await controller.List(TestContext.Current.CancellationToken));
            return ToJson(ok.Value!).EnumerateArray()
                .ToDictionary(item => item.GetProperty("name").GetString()!, item => item.Clone());
        }

        private static ModulesAdminController CreateController(
            InMemoryModuleRegistry registry,
            InMemoryModuleEnablementStore enablement,
            IConfiguration? configuration,
            IServiceCollection services)
        {
            var controller = new ModulesAdminController(
                registry, enablement, configuration ?? new ConfigurationBuilder().Build());
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() }
            };
            return controller;
        }

        private static JsonElement ToJson(object value)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            return JsonDocument.Parse(JsonSerializer.Serialize(value, options)).RootElement.Clone();
        }
    }
}
