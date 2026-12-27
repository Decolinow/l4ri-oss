using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Api.DependencyInjection;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiHostTests : IClassFixture<CoreApiFactory>
{
    private readonly CoreApiFactory _factory;
    private readonly HttpClient _client;

    public CoreApiHostTests(CoreApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task HealthAndStatusEndpoints_StartWithoutExternalInfrastructure()
    {
        var readiness = await _client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        var status = await _client.GetAsync("/api/lari/status", TestContext.Current.CancellationToken);
        var authStatus = await _client.GetAsync("/api/auth/status", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, readiness.StatusCode);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal(HttpStatusCode.OK, authStatus.StatusCode);

        using var authPayload = JsonDocument.Parse(
            await authStatus.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(authPayload.RootElement.GetProperty("requiresBootstrap").GetBoolean());
    }

    [Fact]
    public async Task AnonymousStatus_SaysOnlyThatTheHostIsUp()
    {
        using var response = await _client.GetAsync("/api/lari/status", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var property = Assert.Single(payload.RootElement.EnumerateObject());
        Assert.Equal("status", property.Name);
        Assert.Equal("up", property.Value.GetString());
    }

    [Fact]
    public async Task SignedInStatus_ReturnsTheReport()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        using var response = await tenant.Client.GetAsync("/api/lari/status", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(payload.RootElement.TryGetProperty("version", out _));
        Assert.True(payload.RootElement.TryGetProperty("modules", out _));
    }

    [Fact]
    public async Task StatusWithAnInvalidToken_IsAnsweredAsAnonymous()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/lari/status");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token");

        using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("modules", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CorsExposesCorrelationHeadersToTheConfiguredFrontend()
    {
        const string origin = "https://frontend.example.test";
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Frontend:BaseUrl"] = origin
            }
        };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/status");
        request.Headers.Add("Origin", origin);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(origin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var exposedHeaders = response.Headers.GetValues("Access-Control-Expose-Headers").Single();
        Assert.Contains("X-Correlation-Id", exposedHeaders, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Trace-Id", exposedHeaders, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NoContentSecurityPolicyIsSentUnlessItIsConfigured()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/auth/status", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task TheConfiguredContentSecurityPolicyIsSentOnResponses()
    {
        const string policy = "default-src 'self'; img-src 'self' data:; form-action 'self'; frame-ancestors 'none'; connect-src 'self'";
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["SecurityHeaders:ContentSecurityPolicy"] = policy
            }
        };
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/auth/status", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(policy, response.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task CorsExposesThePagingHeadersToTheConfiguredFrontend()
    {
        const string origin = "https://frontend.example.test";
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Frontend:BaseUrl"] = origin
            }
        };
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/status");
        request.Headers.Add("Origin", origin);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        var exposedHeaders = response.Headers.GetValues("Access-Control-Expose-Headers").Single();
        foreach (var header in new[] { "X-Lari-Has-More", "X-Lari-Next-Offset", "X-Lari-Next-Cursor", "X-Lari-Next-Before", "X-Lari-Truncated" })
        {
            Assert.Contains(header, exposedHeaders, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short-key")]
    [InlineData("LARI_DEVELOPMENT_KEY_DO_NOT_USE_IN_PROD_123456")]
    public void ApiHostFailsFastAndNamesEncryptionSettingWhenKeyIsMissingOrInvalid(string? encryptionKey)
    {
        using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["LARI_ENCRYPTION_KEY"] = encryptionKey
            }
        };

        var startupFailure = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(startupFailure);
        Assert.Contains("LARI_ENCRYPTION_KEY", startupFailure.ToString(), StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(encryptionKey))
        {
            Assert.DoesNotContain(encryptionKey, startupFailure.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HealthProbes_AreAnonymousAndApplyTheConfiguredTagFilters()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services => services.AddHealthChecks().AddCheck(
                "dependency-not-ready",
                () => HealthCheckResult.Unhealthy("The dependency is intentionally unavailable."),
                tags: ["dependency"])
        };
        using var client = factory.CreateClient();

        var overall = await client.GetAsync("/health", TestContext.Current.CancellationToken);
        var readiness = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        var liveness = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, overall.StatusCode);
        Assert.Equal(HttpStatusCode.OK, readiness.StatusCode);
        Assert.Equal(HttpStatusCode.OK, liveness.StatusCode);
    }

    [Fact]
    public async Task ProtectedCoreRoute_RejectsAnonymousRequest()
    {
        var response = await _client.GetAsync(
            "/api/modules/enabled",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task BootstrapAndLogin_UnlockTheAuthenticatedCoreSurface()
    {
        using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();
        const string password = "Valid-password-42!";

        var bootstrap = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new
            {
                tenantId = "default",
                userName = "core-admin",
                email = "core-admin@example.test",
                displayName = "Core Admin",
                password
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);

        var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new
            {
                tenantId = "default",
                userName = "core-admin",
                email = "core-admin@example.test",
                identifier = (string?)null,
                password
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var loginPayload = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var accessToken = loginPayload.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(accessToken));
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        var modules = await client.GetAsync(
            "/api/modules/enabled",
            TestContext.Current.CancellationToken);
        var adminSettings = await client.GetAsync(
            "/api/admin/settings",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, modules.StatusCode);
        Assert.Equal(HttpStatusCode.OK, adminSettings.StatusCode);
    }

    [Fact]
    public void EveryGenericControllerCanBeConstructedByTheCoreHost()
    {
        var manager = _factory.Services.GetRequiredService<ApplicationPartManager>();
        var feature = new ControllerFeature();
        manager.PopulateFeature(feature);

        Assert.Equal(75, feature.Controllers.Count);
        foreach (var controller in feature.Controllers)
        {
            _factory.Services.GetRequiredService(controller.AsType());
        }
    }

    [Fact]
    public void CoreRegistries_UseSharedModuleGatingComposition()
    {
        var mutableRegistry = _factory.Services.GetRequiredService<IMutableAgentRegistry>();

        Assert.IsType<AgentOverlayRegistry>(mutableRegistry);
        Assert.Same(mutableRegistry, _factory.Services.GetRequiredService<IAgentRegistry>());
        Assert.IsType<ModuleGatedRagCatalogStore>(
            _factory.Services.GetRequiredService<IRagCatalogStore>());
    }

    [Fact]
    public void Neo4jGraphStorage_IsNotRegisteredWithoutAnExplicitUri()
    {
        Assert.DoesNotContain(
            _factory.Services.GetServices<ModuleDescriptor>(),
            descriptor => descriptor.Name == "neo4j");
        Assert.Empty(_factory.Services.GetServices<IGraphStoreFactory>());
    }

    [Fact]
    public async Task Neo4jGraphStorage_IsOptInAndDoesNotConnectDuringStartup()
    {
        using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Modules:neo4j:Uri"] = "bolt://127.0.0.1:1",
                ["Modules:neo4j:User"] = "neo4j-test",
                ["Modules:neo4j:Password"] = "synthetic-neo4j-test-password",
                ["Memory:Audit:RequireDurable"] = "false"
            }
        };
        using var client = factory.CreateClient();

        var readiness = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, readiness.StatusCode);
        Assert.Contains(
            factory.Services.GetServices<ModuleDescriptor>(),
            descriptor => descriptor.Name == "neo4j");
        Assert.Contains(
            factory.Services.GetServices<IGraphStoreFactory>(),
            graphStoreFactory => graphStoreFactory.ModuleName == "neo4j");
    }

    [Fact]
    public void OpenTelemetry_IsRegisteredWithoutRequiringACollectorByDefault()
    {
        using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["OpenTelemetry:Exporter:Otlp:Endpoint"] = "http://127.0.0.1:1"
            }
        };
        using var client = factory.CreateClient();

        Assert.NotNull(factory.Services.GetService<TracerProvider>());
        Assert.NotNull(factory.Services.GetService<MeterProvider>());
    }

    [Fact]
    public void CorePersistenceComposition_UsesInMemoryStoresWhenRedisIsNotConfigured()
    {
        var services = new ServiceCollection();

        var persistence = services.AddLariApiCorePersistenceStores(new ConfigurationBuilder().Build());

        Assert.Equal(CoreApiPersistence.InMemory, persistence);
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IUserAccessStore)
            && descriptor.IsKeyedService && descriptor.KeyedImplementationType == typeof(InMemoryUserAccessStore));
        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType == typeof(IConnectionMultiplexer));
        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType == typeof(ModuleDescriptor)
            && descriptor.ImplementationInstance is ModuleDescriptor module
            && module.Name == "redis");
    }

    [Fact]
    public void CorePersistenceComposition_FailsFastWhenRedisIsRequiredButMissing()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lari:Persistence:Redis:Required"] = "true"
            })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(configuration));

        Assert.Contains("ConnectionStrings:Redis", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ModuleGatedRegistryComposition_SelectsTheConfiguredRagCatalogStore()
    {
        var inMemoryStore = new InMemoryRagCatalogStore();
        using var provider = new ServiceCollection()
            .AddSingleton(inMemoryStore)
            .BuildServiceProvider();

        var inMemorySelection = CoreApiRegistryExtensions
            .CreateRagCatalogStoreFactory(CoreApiPersistence.InMemory)(provider);

        Assert.Same(inMemoryStore, inMemorySelection);
    }
}

public sealed class CoreApiFactory : WebApplicationFactory<Program>
{
    public IReadOnlyDictionary<string, string?> Settings { get; init; }
        = new Dictionary<string, string?>();

    public Action<IServiceCollection>? TestServiceConfiguration { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
        builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-core-api-tests"));
        builder.UseSetting("Frontend:BaseUrl", string.Empty);
        // The journeys sign people up; a host that wants that says so (a new install is closed).
        builder.UseSetting("Authentication:SelfRegistrationByDefault", "true");

        foreach (var setting in Settings)
        {
            builder.UseSetting(setting.Key, setting.Value);
        }

        if (TestServiceConfiguration is not null)
        {
            builder.ConfigureTestServices(TestServiceConfiguration);
        }
    }
}
