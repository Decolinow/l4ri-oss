using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>GET /api/admin/system/status: shape, the platform-permission split of the host section, attention rules, no secrets.</summary>
public sealed class SystemStatusControllerTests
{
    private const string SecretKey = "sk-super-secret-key-123";
    private const string Password = "p4ssw0rd-do-not-leak";

    private static readonly ModuleParameterDefinition[] KeyParameter =
        [new("ApiKey", "API key", null, IsRequired: true, IsSecret: true)];

    private static InMemoryModuleRegistry Registry(params ModuleDescriptor[] extra)
        => new([
            new ModuleDescriptor("anthropic", ModuleCategory.ModelProvider, "Anthropic") { Parameters = KeyParameter },
            new ModuleDescriptor("openai", ModuleCategory.ModelProvider, "OpenAI") { Parameters = KeyParameter },
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant"),
            new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j"),
            .. extra,
        ]);

    private static async Task<InMemoryModuleEnablementStore> EnabledAsync(params string[] names)
    {
        var store = new InMemoryModuleEnablementStore();
        foreach (var name in names)
        {
            await store.UpsertAsync(new ModuleEnablementRecord("default", name, true, DateTimeOffset.UtcNow, "t"), TestContext.Current.CancellationToken);
        }

        return store;
    }

    [Fact]
    public async Task Status_WithThePlatformPermission_ReturnsTheHostSectionAndTheCards()
    {
        var configuration = Config(new()
        {
            ["Modules:anthropic:ApiKey"] = SecretKey,
            ["Rag:EntityExtraction:Enabled"] = "true",
            ["Lari:Observability:Enabled"] = "true",
            ["Lari:Observability:Otlp:Endpoint"] = "http://user:" + Password + "@alloy.internal:4317/path?token=" + SecretKey,
            ["Logging:Loki:Url"] = "http://loki.internal:3100",
            ["Modules:storage:DefaultProvider"] = "storage-s3",
            ["Lari:Runtime:Mcp:AllowedHosts:0"] = "mcp.example.com",
        });

        var json = await GetAsync(Registry(), await EnabledAsync("anthropic", "openai"), configuration, platform: true,
            storeType: typeof(InMemoryUserAccessStore));

        Assert.False(json.GetProperty("hostWithheld").GetBoolean());
        var providers = json.GetProperty("providers");
        Assert.Equal(2, providers.GetProperty("registered").GetInt32());
        Assert.Equal(2, providers.GetProperty("enabled").GetInt32());
        Assert.Equal(1, providers.GetProperty("configured").GetInt32());
        Assert.Equal(1, providers.GetProperty("enabledWithoutConfiguration").GetInt32());
        Assert.Equal("qdrant", json.GetProperty("vectorStore").GetProperty("available")[0].GetString());

        var host = json.GetProperty("host");
        Assert.Equal("memory", host.GetProperty("persistence").GetProperty("backend").GetString());
        Assert.False(host.GetProperty("persistence").GetProperty("isDurable").GetBoolean());
        Assert.True(host.GetProperty("entityExtractionEnabled").GetBoolean());
        Assert.Equal("alloy.internal", host.GetProperty("telemetry").GetProperty("otlpHost").GetString());
        Assert.Equal("loki.internal", host.GetProperty("telemetry").GetProperty("lokiHost").GetString());
        Assert.Equal("storage-s3", host.GetProperty("storageProvider").GetString());
        Assert.Equal(1, host.GetProperty("mcp").GetProperty("allowedHostCount").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(host.GetProperty("build").GetProperty("version").GetString()));
        Assert.NotEqual(JsonValueKind.Null, host.GetProperty("build").GetProperty("startedAt").ValueKind);
    }

    [Fact]
    public async Task Status_WithoutThePlatformPermission_WithholdsTheHostSectionAndItsAttentionItems()
    {
        var json = await GetAsync(Registry(), await EnabledAsync("anthropic"), Config(new()), platform: false,
            storeType: typeof(InMemoryUserAccessStore));

        Assert.True(json.GetProperty("hostWithheld").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("host").ValueKind);
        Assert.DoesNotContain(
            json.GetProperty("attention").EnumerateArray(),
            item => item.GetProperty("code").GetString() == "persistence-in-memory");
        // Tenant-level data is still there.
        Assert.Equal(2, json.GetProperty("providers").GetProperty("registered").GetInt32());
    }

    [Fact]
    public async Task Status_AttentionRules_MemoryNoProviderAndABreachedBudget()
    {
        var budgets = new Mock<IBudgetProgressService>();
        budgets.Setup(service => service.GetReportAsync("default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BudgetProgressReport(DateTimeOffset.UtcNow,
            [
                Progress(breached: true),
                Progress(breached: false),
            ]));

        var json = await GetAsync(Registry(), new InMemoryModuleEnablementStore(), Config(new()), platform: true,
            storeType: typeof(InMemoryUserAccessStore), budgets: budgets.Object);

        var codes = json.GetProperty("attention").EnumerateArray().Select(item => item.GetProperty("code").GetString()).ToArray();
        Assert.Equal(new[] { "budget-breached", "no-model-provider", "persistence-in-memory" }, codes.Order().ToArray());
        Assert.Equal(2, json.GetProperty("budgets").GetProperty("active").GetInt32());
        Assert.Equal(1, json.GetProperty("budgets").GetProperty("breached").GetInt32());
        // Critical items come first.
        Assert.Equal("critical", json.GetProperty("attention")[0].GetProperty("severity").GetString());
    }

    [Fact]
    public async Task Status_AProviderEnabledWithoutAKeyAndAModuleThatNeedsConfiguration_AreListedWithALink()
    {
        var needy = new ModuleDescriptor("needy", ModuleCategory.Plugins, "Needy plugin")
        {
            Parameters = [new("Url", "URL", null, IsRequired: true, IsSecret: false)]
        };

        var json = await GetAsync(Registry(needy), await EnabledAsync("anthropic", "needy"), Config(new()), platform: false);

        var items = json.GetProperty("attention").EnumerateArray().ToDictionary(item => item.GetProperty("code").GetString()!);
        Assert.Contains("ApiKey", items["provider-needs-configuration"].GetProperty("title").GetString());
        Assert.StartsWith("modules", items["provider-needs-configuration"].GetProperty("link").GetString());
        Assert.Contains("Needy plugin", items["module-needs-configuration"].GetProperty("title").GetString());
        Assert.False(items.ContainsKey("no-model-provider"));
    }

    [Fact]
    public async Task Status_ReportsTheProviderThatAnswersForTheDefaultAgent()
    {
        var resolver = new Mock<IDefaultAgentProviderResolver>();
        resolver.Setup(r => r.ResolveAsync("default", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<DefaultAgentProviderResolution?>(
                new DefaultAgentProviderResolution("anthropic", "Anthropic", "claude-x", [])));

        var json = await GetAsync(Registry(), await EnabledAsync("anthropic"), Config(new() { ["Modules:anthropic:ApiKey"] = "k" }),
            platform: false, resolver: resolver.Object);

        Assert.Equal("anthropic", json.GetProperty("providers").GetProperty("defaultAgentProvider").GetString());
        Assert.Equal("claude-x", json.GetProperty("providers").GetProperty("defaultAgentModel").GetString());
    }

    [Fact]
    public async Task Status_NeverReturnsASecretOrACredentialInAnEndpoint()
    {
        var configuration = Config(new()
        {
            ["Modules:anthropic:ApiKey"] = SecretKey,
            ["ConnectionStrings:Mongo"] = "mongodb://root:" + Password + "@db:27017",
            ["Lari:Observability:Otlp:Endpoint"] = "https://user:" + Password + "@alloy.example.com:4317/v1?token=" + SecretKey,
            ["Logging:Loki:Url"] = "https://loki-user:" + Password + "@loki.example.com/loki",
        });

        var backupDirectory = Path.Combine(Path.GetTempPath(), "lari-status-secret-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backupDirectory);
        try
        {
            File.WriteAllText(Path.Combine(backupDirectory, "lari-20261126T031702Z.archive.gz"), "x");
            configuration = Config(new Dictionary<string, string?>
            {
                ["Modules:anthropic:ApiKey"] = SecretKey,
                ["ConnectionStrings:Mongo"] = "mongodb://root:" + Password + "@db:27017",
                ["Lari:Observability:Otlp:Endpoint"] = "https://user:" + Password + "@alloy.example.com:4317/v1?token=" + SecretKey,
                ["Logging:Loki:Url"] = "https://loki-user:" + Password + "@loki.example.com/loki",
                ["System:Status:Backup:Directory"] = backupDirectory,
                ["System:Status:Probes:PrometheusUrl"] = "https://prom-user:" + Password + "@prometheus.example.com/",
            });

            // A recorded probe whose exception message names a host and a password, and the new sections of the host part.
            var json = await GetAsync(Registry(), await EnabledAsync("anthropic"), configuration, platform: true,
                configure: services =>
                {
                    services.AddHealthChecks().AddCheck("qdrant", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy(), tags: ["status"]);
                    services.AddSingleton(new Lari.AI.Runtime.Agents.Application.RuntimeToolRetentionOptions(TimeSpan.FromHours(24), TimeSpan.FromHours(24)));
                },
                seed: provider => provider.GetRequiredService<Lari.AI.Extensions.Web.Status.StatusProbeTracker>().Record(
                    new Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport(
                        new Dictionary<string, Microsoft.Extensions.Diagnostics.HealthChecks.HealthReportEntry>
                        {
                            ["qdrant"] = new(
                                Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy,
                                "connect db-user:" + Password + "@qdrant.internal failed",
                                TimeSpan.FromMilliseconds(3000),
                                new InvalidOperationException("db-user:" + Password + "@qdrant.internal refused " + SecretKey),
                                null)
                        }, TimeSpan.FromSeconds(3))));
            var text = json.GetRawText();

            Assert.DoesNotContain(SecretKey, text);
            Assert.DoesNotContain(Password, text);
            Assert.DoesNotContain("mongodb://", text);
            Assert.DoesNotContain("token=", text);
            Assert.DoesNotContain("qdrant.internal", text);
            Assert.DoesNotContain(backupDirectory, text);
            Assert.Contains("alloy.example.com", text);
            // The new sections are there, and the unhealthy probe is a row with a fixed detail.
            var host = json.GetProperty("host");
            Assert.Equal("qdrant", host.GetProperty("health").GetProperty("items")[0].GetProperty("name").GetString());
            Assert.Equal("The check failed", host.GetProperty("health").GetProperty("items")[0].GetProperty("detail").GetString());
            Assert.True(host.GetProperty("backup").GetProperty("monitored").GetBoolean());
            Assert.True(host.GetProperty("retention").GetArrayLength() > 0);
            Assert.NotEqual(JsonValueKind.Null, host.GetProperty("limits").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, json.GetProperty("approvals").ValueKind);
            Assert.Contains(json.GetProperty("attention").EnumerateArray(), item => item.GetProperty("code").GetString() == "dependency-down");
        }
        finally
        {
            Directory.Delete(backupDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Status_ASingleEnabledVectorModuleWithNoStoredChoice_IsTheActiveVectorStore()
    {
        var json = await GetAsync(Registry(), await EnabledAsync("qdrant", "neo4j"), Config(new()), platform: false);

        Assert.Equal("qdrant", json.GetProperty("vectorStore").GetProperty("active").GetString());
        Assert.Equal("neo4j", json.GetProperty("graphStore").GetProperty("active").GetString());
    }

    [Fact]
    public async Task Status_NoEnabledVectorModule_HasNoActiveVectorStore()
    {
        var json = await GetAsync(Registry(), new InMemoryModuleEnablementStore(), Config(new()), platform: false);

        Assert.Equal(JsonValueKind.Null, json.GetProperty("vectorStore").GetProperty("active").ValueKind);
    }

    [Fact]
    public async Task Status_ATenantsManageHolderWithoutThePlatformPermissionDoesNotSeeTheHostSection()
    {
        var json = await GetAsync(Registry(), new InMemoryModuleEnablementStore(), Config(new()), platform: false,
            extraPermission: LariPermissions.TenantsManage);

        Assert.True(json.GetProperty("hostWithheld").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("host").ValueKind);
    }

    [Fact]
    public async Task Status_AttentionRules_AMoneyBudgetInAnotherCurrencyIsReportedBecauseItCountsNoUsage()
    {
        var budgets = new Mock<IBudgetProgressService>();
        budgets.Setup(service => service.GetReportAsync("default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BudgetProgressReport(DateTimeOffset.UtcNow,
            [
                Progress(breached: false) with { Currency = "EUR" },
                Progress(breached: false) with { Currency = "BRL" },
                Progress(breached: false)
            ]));

        var json = await GetAsync(Registry(), new InMemoryModuleEnablementStore(), Config(new()), platform: true,
            storeType: typeof(InMemoryUserAccessStore), budgets: budgets.Object);

        var item = Assert.Single(
            json.GetProperty("attention").EnumerateArray(),
            entry => entry.GetProperty("code").GetString() == "budget-currency-unsupported");
        Assert.Equal("warning", item.GetProperty("severity").GetString());
        Assert.Contains("2 budget(s)", item.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Status_AttentionRules_AnOldPriceCatalogIsReported()
    {
        var catalog = new Mock<Lari.AI.Core.Billing.Catalog.IPricingCatalog>();
        catalog.Setup(item => item.GetStatus(It.IsAny<DateOnly>(), It.IsAny<int>()))
            .Returns(new Lari.AI.Core.Billing.Catalog.PricingCatalogStatus(
                new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 1), 200, 120, true, []));

        var json = await GetAsync(Registry(), new InMemoryModuleEnablementStore(), Config(new()), platform: false,
            configure: services => services.AddSingleton(catalog.Object));

        var item = Assert.Single(
            json.GetProperty("attention").EnumerateArray(),
            entry => entry.GetProperty("code").GetString() == "pricing-catalog-stale");
        Assert.Contains("200 days", item.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Status_AttentionRules_CallsWithoutACostAreReported()
    {
        var analytics = new Mock<IUsageAnalyticsService>();
        var report = new Lari.AI.Core.Billing.Domain.UsageAnalyticsReport(
            DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow, 0, 0, 0m, "USD", [], [],
            [], [], [])
        {
            ByExecution = [new Lari.AI.Core.Billing.Domain.ExecutionUsageSummary("lari", "new-model", null, 3, 10, 0m, 3) { Provider = "acme" }]
        };
        analytics.Setup(service => service.GetReportAsync(
                "default", It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>(),
                It.IsAny<UsageReportSource>()))
            .ReturnsAsync(report);

        var json = await GetAsync(Registry(), new InMemoryModuleEnablementStore(), Config(new()), platform: false,
            configure: services => services.AddSingleton(analytics.Object));

        var item = Assert.Single(
            json.GetProperty("attention").EnumerateArray(),
            entry => entry.GetProperty("code").GetString() == "unpriced-model-calls");
        Assert.Equal("3 calls have no known cost, so the real total is a little higher.", item.GetProperty("title").GetString());
        Assert.Equal("pricing", item.GetProperty("link").GetString());
        Assert.Contains("acme/new-model", item.GetProperty("detail").GetString());
    }

    [Fact]
    public void PlatformView_IsAHostLevelPermission()
        => Assert.Contains(LariPermissions.PlatformView, LariPermissions.HostLevel);

    private static BudgetProgress Progress(bool breached)
        => new(Guid.NewGuid(), BudgetScope.Tenant, null, null, BudgetLimitType.Currency, 10m, breached ? 11m : 1m,
            breached ? 0m : 9m, breached ? 110m : 10m, BudgetPeriod.Monthly, "2026-11", breached, false, "USD");

    private static IConfiguration Config(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static async Task<JsonElement> GetAsync(
        InMemoryModuleRegistry registry,
        InMemoryModuleEnablementStore enablement,
        IConfiguration configuration,
        bool platform,
        Type? storeType = null,
        IBudgetProgressService? budgets = null,
        IDefaultAgentProviderResolver? resolver = null,
        string? extraPermission = null,
        Action<IServiceCollection>? configure = null,
        Action<IServiceProvider>? seed = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHealthChecks();
        services.AddSingleton<Lari.AI.Core.Modules.Ports.IModuleRegistry>(registry);
        services.AddSingleton<Lari.AI.Core.Modules.Ports.IModuleEnablementStore>(enablement);
        services.AddSingleton(configuration);
        services.AddSingleton<Lari.AI.Core.Runs.Ports.IRunStore, Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunStore>();
        services.AddSingleton<Lari.AI.Core.BackgroundActions.Ports.IBackgroundActionStore, Lari.AI.Runtime.BackgroundActions.InMemoryBackgroundActionStore>();
        if (resolver is not null)
        {
            services.AddSingleton(resolver);
        }

        if (budgets is not null)
        {
            services.AddSingleton(budgets);
        }

        services.AddLariSystemStatus(configuration);
        configure?.Invoke(services);
        if (storeType is not null)
        {
            services.AddSingleton(typeof(IUserAccessStore), _ => Activator.CreateInstance(storeType)!);
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.Role, LariRoles.Administrator),
            new(LariClaimTypes.TenantId, "default"),
        };
        if (platform)
        {
            claims.Add(new Claim(LariClaimTypes.Permission, LariPermissions.PlatformView));
        }

        if (extraPermission is not null)
        {
            claims.Add(new Claim(LariClaimTypes.Permission, extraPermission));
        }

        var provider = services.BuildServiceProvider();
        seed?.Invoke(provider);
        var controller = new SystemStatusController(provider.GetRequiredService<Lari.AI.Extensions.Web.Status.SystemStatusService>(), provider.GetRequiredService<Lari.AI.Extensions.Web.Status.StorageStatusService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = provider,
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")),
                }
            }
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.GetStatus(TestContext.Current.CancellationToken));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, options)).RootElement.Clone();
    }
}
