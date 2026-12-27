using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Modules.Storage;

public sealed class StoragePreferencesAdminControllerTests
{
    private sealed class FakeObjectStorage(string providerName) : IObjectStorage
    {
        public string ProviderName { get; } = providerName;
        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static IStorageProviderRegistry Registry(params string[] providerNames)
        => new StorageProviderRegistry(
            providerNames.Select(name => (IObjectStorage)new FakeObjectStorage(name)),
            Lari.AI.Storage.Configuration.StorageLayoutOptions.FromConfiguration(new ConfigurationBuilder().Build()));

    private static StoragePreferencesAdminController CreateController(
        IStoragePreferenceStore preferenceStore,
        IModuleRegistry moduleRegistry,
        IStorageProviderRegistry providerRegistry,
        string tenantId = "default",
        IReadOnlyDictionary<string, string?>? settings = null,
        StorageLayoutVerifier? layoutVerifier = null)
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>())
            .Build();
        // Providers whose reads throw: their layout is reported as unavailable.
        layoutVerifier ??= new StorageLayoutVerifier(
            providerRegistry.All.Select(provider => (IObjectStorage)new FakeObjectStorage(provider.ProviderName)),
            Lari.AI.Storage.Configuration.StorageLayoutOptions.FromConfiguration(configuration));
        var controller = new StoragePreferencesAdminController(preferenceStore, providerRegistry, moduleRegistry, configuration, layoutVerifier);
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
    public async Task Put_WiredProvider_UpsertsAndReturnsOk()
    {
        var preferenceStore = new InMemoryStoragePreferenceStore();
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("storage-other", ModuleCategory.Storage, "Other Storage")
        ]);
        var controller = CreateController(
            preferenceStore, moduleRegistry, Registry("storage-other"));

        var result = await controller.Put(
            "channel-media",
            new UpdateStoragePreferenceRequest("storage-other"),
            TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        var stored = await preferenceStore.GetAsync("default", "channel-media", TestContext.Current.CancellationToken);
        Assert.NotNull(stored);
        Assert.Equal("storage-other", stored!.ProviderName);
    }

    [Theory]
    [InlineData("Not Kebab")]
    [InlineData("trailing-")]
    [InlineData("a_b")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Put_UsageThatIsNotAShortKebabCaseName_ReturnsBadRequest(string usage)
    {
        var store = new InMemoryStoragePreferenceStore();
        var controller = CreateController(
            store,
            new InMemoryModuleRegistry([new ModuleDescriptor("storage-other", ModuleCategory.Storage, "Other Storage")]),
            Registry("storage-other"));

        var result = await controller.Put(usage, new UpdateStoragePreferenceRequest("storage-other"), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await store.ListAsync("default", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Put_BeyondThePreferenceLimit_RefusesNewUsagesButStillUpdatesExistingOnes()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryStoragePreferenceStore();
        var controller = CreateController(
            store,
            new InMemoryModuleRegistry([new ModuleDescriptor("storage-other", ModuleCategory.Storage, "Other Storage")]),
            Registry("storage-other"));
        var request = new UpdateStoragePreferenceRequest("storage-other");
        for (var index = 0; index < 100; index++)
        {
            Assert.IsType<OkObjectResult>(await controller.Put($"usage-{index}", request, ct));
        }

        Assert.IsType<BadRequestObjectResult>(await controller.Put("one-more", request, ct));
        Assert.IsType<OkObjectResult>(await controller.Put("usage-0", request, ct));
    }

    [Fact]
    public async Task Put_UnknownProvider_ReturnsBadRequest()
    {
        var controller = CreateController(
            new InMemoryStoragePreferenceStore(),
            new InMemoryModuleRegistry([]),
            Registry());

        var result = await controller.Put(
            "channel-media",
            new UpdateStoragePreferenceRequest("storage-missing"),
            TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Put_NonStorageModule_ReturnsBadRequest()
    {
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("whatsapp", ModuleCategory.Channels, "WhatsApp")
        ]);
        var controller = CreateController(
            new InMemoryStoragePreferenceStore(),
            moduleRegistry,
            Registry("whatsapp"));

        var result = await controller.Put(
            "channel-media",
            new UpdateStoragePreferenceRequest("whatsapp"),
            TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Get_WhenUnset_ReturnsNotFound()
    {
        var controller = CreateController(
            new InMemoryStoragePreferenceStore(),
            new InMemoryModuleRegistry([]),
            Registry());

        var result = await controller.Get("channel-media", TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task Get_WhenSet_ReturnsOk()
    {
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(
            new StoragePreferenceRecord("default", "channel-media", "storage-other", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        var controller = CreateController(
            preferenceStore, new InMemoryModuleRegistry([]), Registry());

        var result = await controller.Get("channel-media", TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task List_ReturnsAllTenantPreferences()
    {
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(
            new StoragePreferenceRecord("default", "channel-media", "storage-other", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        var controller = CreateController(
            preferenceStore, new InMemoryModuleRegistry([]), Registry());

        var result = await controller.List(TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result);
        var items = Assert.IsAssignableFrom<IEnumerable<object>>(ok.Value);
        Assert.Single(items);
    }

    [Fact]
    public async Task Delete_WhenSet_RemovesAndReturnsNoContent()
    {
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(
            new StoragePreferenceRecord("default", "channel-media", "storage-other", DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        var controller = CreateController(
            preferenceStore, new InMemoryModuleRegistry([]), Registry());

        var result = await controller.Delete("channel-media", TestContext.Current.CancellationToken);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await preferenceStore.GetAsync("default", "channel-media", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_WhenUnset_ReturnsNotFound()
    {
        var controller = CreateController(
            new InMemoryStoragePreferenceStore(),
            new InMemoryModuleRegistry([]),
            Registry());

        var result = await controller.Delete("channel-media", TestContext.Current.CancellationToken);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task PreferencesAreScopedToTheTenantClaim()
    {
        var preferenceStore = new InMemoryStoragePreferenceStore();
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("storage-a", ModuleCategory.Storage, "Storage A"),
            new ModuleDescriptor("storage-b", ModuleCategory.Storage, "Storage B")
        ]);
        var providerRegistry = Registry("storage-a", "storage-b");
        var tenantA = CreateController(preferenceStore, moduleRegistry, providerRegistry, "tenant-a");
        var tenantB = CreateController(preferenceStore, moduleRegistry, providerRegistry, "tenant-b");

        Assert.IsType<OkObjectResult>(await tenantA.Put(
            "channel-media", new UpdateStoragePreferenceRequest("storage-a"),
            TestContext.Current.CancellationToken));
        Assert.IsType<NotFoundObjectResult>(await tenantB.Get(
            "channel-media", TestContext.Current.CancellationToken));
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<object>>(
            Assert.IsType<OkObjectResult>(await tenantB.List(TestContext.Current.CancellationToken)).Value));

        Assert.IsType<OkObjectResult>(await tenantB.Put(
            "channel-media", new UpdateStoragePreferenceRequest("storage-b"),
            TestContext.Current.CancellationToken));
        var storedA = await preferenceStore.GetAsync(
            "tenant-a", "channel-media", TestContext.Current.CancellationToken);
        var storedB = await preferenceStore.GetAsync(
            "tenant-b", "channel-media", TestContext.Current.CancellationToken);
        Assert.Equal("storage-a", storedA?.ProviderName);
        Assert.Equal("storage-b", storedB?.ProviderName);

        Assert.IsType<NoContentResult>(await tenantB.Delete(
            "channel-media", TestContext.Current.CancellationToken));
        Assert.NotNull(await preferenceStore.GetAsync(
            "tenant-a", "channel-media", TestContext.Current.CancellationToken));
    }

    private static async Task<List<System.Text.Json.JsonElement>> UsagesAsync(StoragePreferencesAdminController controller)
    {
        var result = await controller.ListUsages(TestContext.Current.CancellationToken);
        var json = System.Text.Json.JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(result).Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        return System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    [Fact]
    public async Task ListUsages_ListsTheKnownUsagesWithTheHostDefaultProvider()
    {
        var controller = CreateController(new InMemoryStoragePreferenceStore(), new InMemoryModuleRegistry([]), Registry());

        var rows = await UsagesAsync(controller);

        Assert.Equal(
            ["agent-files", "channel-media", "channel-store", "cli-sessions", "cli-workspace", "generated-media", "rag-sources", "social-media", "tool-output", "usage-export", "user-media"],
            rows.Select(r => r.GetProperty("usage").GetString()));
        Assert.All(rows, r =>
        {
            Assert.Equal("known", r.GetProperty("source").GetString());
            Assert.False(r.GetProperty("hasPreference").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("displayName").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("description").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("writtenBy").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("defaultBehavior").GetString()));
            if (r.GetProperty("configurable").GetBoolean())
            {
                Assert.Equal("storage-local", r.GetProperty("provider").GetString());
                Assert.Equal(System.Text.Json.JsonValueKind.Null, r.GetProperty("reason").ValueKind);
            }
            else
            {
                Assert.Equal(System.Text.Json.JsonValueKind.Null, r.GetProperty("provider").ValueKind);
                Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("reason").GetString()));
            }
        });
        var byUsage = rows.ToDictionary(r => r.GetProperty("usage").GetString()!);
        Assert.Equal(
            ["channel-media", "channel-store", "generated-media", "rag-sources", "social-media", "usage-export", "user-media"],
            rows.Where(r => r.GetProperty("configurable").GetBoolean()).Select(r => r.GetProperty("usage").GetString()));
        Assert.True(byUsage["channel-media"].GetProperty("deprecatedAlias").GetBoolean());
        Assert.False(byUsage["social-media"].GetProperty("deprecatedAlias").GetBoolean());
    }

    private sealed class MemoryObjectStorage(string providerName) : IObjectStorage
    {
        private readonly Dictionary<string, StoredObject> _objects = new(StringComparer.Ordinal);
        public string ProviderName { get; } = providerName;
        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default) { _objects[obj.Key] = obj; return Task.FromResult(obj.Key); }
        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.GetValueOrDefault(key));
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.Remove(key));
        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.ContainsKey(key));
        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<string>>(_objects.Keys.Where(k => prefix is null || k.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
    }

    private static async Task<List<System.Text.Json.JsonElement>> LayoutAsync(StoragePreferencesAdminController controller)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(await controller.ListLayout(TestContext.Current.CancellationToken)).Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        return System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    [Fact]
    public async Task ListLayout_ShowsTheBasePathAndTheTenantFolderOfAFreshStoreWithoutWritingTheMarker()
    {
        var raw = new MemoryObjectStorage("storage-local");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:storage:local:BasePath"] = "lari/prod",
        }).Build();
        var verifier = new StorageLayoutVerifier([raw], Lari.AI.Storage.Configuration.StorageLayoutOptions.FromConfiguration(configuration));
        var controller = CreateController(
            new InMemoryStoragePreferenceStore(), new InMemoryModuleRegistry([]), Registry("storage-local"),
            settings: new Dictionary<string, string?> { ["Modules:storage:local:BasePath"] = "lari/prod" },
            layoutVerifier: verifier);

        var layout = Assert.Single(await LayoutAsync(controller));

        Assert.Equal("storage-local", layout.GetProperty("provider").GetString());
        Assert.Equal("lari/prod", layout.GetProperty("basePath").GetString());
        Assert.Equal("auto", layout.GetProperty("tenantPrefixSetting").GetString());
        Assert.True(layout.GetProperty("tenantPrefix").GetBoolean());
        Assert.Equal("fresh", layout.GetProperty("state").GetString());
        Assert.Empty(await raw.ListAsync(null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListLayout_ReportsTheMarkerAndAMismatchWithTheConfiguration()
    {
        var raw = new MemoryObjectStorage("storage-local");
        await new StorageLayoutMarker(StorageLayoutMarker.CurrentSchema, string.Empty, false)
            .WriteAsync(raw, StorageLayoutMarker.KeyFor(string.Empty), TestContext.Current.CancellationToken);

        async Task<System.Text.Json.JsonElement> Describe(string tenantPrefix)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:storage:TenantPrefix"] = tenantPrefix,
            }).Build();
            var verifier = new StorageLayoutVerifier([raw], Lari.AI.Storage.Configuration.StorageLayoutOptions.FromConfiguration(configuration));
            var controller = CreateController(
                new InMemoryStoragePreferenceStore(), new InMemoryModuleRegistry([]), Registry("storage-local"),
                layoutVerifier: verifier);
            return Assert.Single(await LayoutAsync(controller));
        }

        var agreeing = await Describe("false");
        Assert.Equal("marker", agreeing.GetProperty("state").GetString());
        Assert.False(agreeing.GetProperty("tenantPrefix").GetBoolean());

        var disagreeing = await Describe("true");
        Assert.Equal("mismatch", disagreeing.GetProperty("state").GetString());
        Assert.Contains("delete the marker", disagreeing.GetProperty("message").GetString());

        var auto = await Describe("auto");
        Assert.Equal("marker", auto.GetProperty("state").GetString());
        Assert.False(auto.GetProperty("tenantPrefix").GetBoolean());
    }

    [Fact]
    public async Task ListLayout_AProviderThatCannotBeReadIsUnavailableWithoutProviderText()
    {
        var controller = CreateController(new InMemoryStoragePreferenceStore(), new InMemoryModuleRegistry([]), Registry("aws-s3"));

        var layout = Assert.Single(await LayoutAsync(controller));

        Assert.Equal("unavailable", layout.GetProperty("state").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, layout.GetProperty("message").ValueKind);
    }

    [Fact]
    public async Task ListUsages_CarriesTheLayoutOfTheProviderTheHostResolves()
    {
        var raw = new MemoryObjectStorage("storage-local");
        var verifier = new StorageLayoutVerifier([raw], TestLayoutOptions());
        var controller = CreateController(
            new InMemoryStoragePreferenceStore(), new InMemoryModuleRegistry([]), Registry("storage-local"),
            layoutVerifier: verifier);

        var rows = await UsagesAsync(controller);

        var social = rows.Single(r => r.GetProperty("usage").GetString() == "social-media");
        Assert.Equal("fresh", social.GetProperty("layout").GetProperty("state").GetString());
        var local = rows.Single(r => r.GetProperty("usage").GetString() == "agent-files");
        Assert.Equal(System.Text.Json.JsonValueKind.Null, local.GetProperty("layout").ValueKind);
    }

    private static Lari.AI.Storage.Configuration.StorageLayoutOptions TestLayoutOptions()
        => Lari.AI.Storage.Configuration.StorageLayoutOptions.FromConfiguration(new ConfigurationBuilder().Build());

    [Theory]
    [InlineData("agent-files")]
    [InlineData("tool-output")]
    [InlineData("cli-workspace")]
    [InlineData("cli-sessions")]
    public async Task Put_ALocalOnlyArea_IsRefused(string usage)
    {
        var store = new InMemoryStoragePreferenceStore();
        var controller = CreateController(
            store,
            new InMemoryModuleRegistry([new ModuleDescriptor("storage-other", ModuleCategory.Storage, "Other Storage")]),
            Registry("storage-other"));

        var result = await controller.Put(usage, new UpdateStoragePreferenceRequest("storage-other"), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await store.GetAsync("default", usage, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListUsages_AddsHostBindingsAndReportsTheBoundProvider()
    {
        var controller = CreateController(
            new InMemoryStoragePreferenceStore(), new InMemoryModuleRegistry([]), Registry(),
            settings: new Dictionary<string, string?>
            {
                ["Modules:storage:DefaultProvider"] = "storage-default",
                ["Modules:storage:Bindings:SocialMedia"] = "storage-s3",
                ["Modules:storage:Bindings:invoice-archive"] = "storage-gcs",
                ["Modules:storage:Bindings:Reports"] = "storage-azure"
            });

        var rows = await UsagesAsync(controller);

        Assert.Equal(["agent-files", "channel-media", "channel-store", "cli-sessions", "cli-workspace", "generated-media", "invoice-archive", "rag-sources", "reports", "social-media", "tool-output", "usage-export", "user-media"], rows.Select(r => r.GetProperty("usage").GetString()));
        var byUsage = rows.ToDictionary(r => r.GetProperty("usage").GetString()!);
        Assert.Equal("binding", byUsage["reports"].GetProperty("source").GetString());
        Assert.Equal("storage-azure", byUsage["reports"].GetProperty("provider").GetString());
        Assert.Equal("storage-s3", byUsage["social-media"].GetProperty("provider").GetString());
        Assert.Equal("storage-default", byUsage["channel-media"].GetProperty("provider").GetString());
    }

    [Fact]
    public async Task ListUsages_AddsTenantPreferencesAndIsolatesTenants()
    {
        var store = new InMemoryStoragePreferenceStore();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(new StoragePreferenceRecord("default", "exports", "storage-local", DateTimeOffset.UtcNow, "admin"), ct);
        await store.UpsertAsync(new StoragePreferenceRecord("default", "social-media", "storage-local", DateTimeOffset.UtcNow, "admin"), ct);
        await store.UpsertAsync(new StoragePreferenceRecord("other", "elsewhere", "storage-local", DateTimeOffset.UtcNow, "admin"), ct);

        var rows = await UsagesAsync(CreateController(store, new InMemoryModuleRegistry([]), Registry()));
        var byUsage = rows.ToDictionary(r => r.GetProperty("usage").GetString()!);

        Assert.Equal(["agent-files", "channel-media", "channel-store", "cli-sessions", "cli-workspace", "exports", "generated-media", "rag-sources", "social-media", "tool-output", "usage-export", "user-media"], rows.Select(r => r.GetProperty("usage").GetString()));
        Assert.Equal("preference", byUsage["exports"].GetProperty("source").GetString());
        Assert.True(byUsage["exports"].GetProperty("hasPreference").GetBoolean());
        Assert.Equal("known", byUsage["social-media"].GetProperty("source").GetString());
        Assert.True(byUsage["social-media"].GetProperty("hasPreference").GetBoolean());
        Assert.False(byUsage["channel-media"].GetProperty("hasPreference").GetBoolean());
        Assert.DoesNotContain("elsewhere", byUsage.Keys);
    }
}
