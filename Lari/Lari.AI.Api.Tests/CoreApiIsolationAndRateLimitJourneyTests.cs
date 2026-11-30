using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiIsolationJourneyTests
{
    [Fact]
    public async Task ModuleEnablementIsIsolatedBetweenTenantsInTheSameHost()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);

        var enable = await tenantA.Client.PutAsJsonAsync(
            "/api/admin/modules/in-memory-vector",
            new { isEnabled = true },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

        var modulesA = await GetModulesAsync(tenantA.Client);
        var modulesB = await GetModulesAsync(tenantB.Client);

        Assert.True(IsEnabled(modulesA, "in-memory-vector"));
        Assert.False(IsEnabled(modulesB, "in-memory-vector"));
    }

    [Fact]
    public async Task RagCollectionCreatedForOneTenant_IsInvisibleToAnotherTenantInTheSameHost()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        await EnableModuleAsync(tenantA.Client, "in-memory-vector");
        await EnableModuleAsync(tenantB.Client, "in-memory-vector");
        var collectionName = $"tenant-a-only-{Guid.NewGuid():N}";

        var create = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new
            {
                name = collectionName,
                description = "OSS tenant isolation journey",
                embeddingDimensions = (int?)null,
                isEnabled = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var list = await tenantB.Client.GetAsync(
            "/api/admin/rag/collections",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var body = await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.False(body.Contains(collectionName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AgentCreatedForOneTenant_IsInvisibleToAnotherTenantInTheSameHost()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        await EnableModuleAsync(tenantA.Client, "openrouter");
        var agentName = $"tenant-a-only-agent-{Guid.NewGuid():N}";

        var create = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/agents",
            new
            {
                name = agentName,
                description = "OSS tenant isolation journey",
                systemPrompt = "You are a test agent.",
                chatClientName = "openrouter",
                modelId = "openai/gpt-4o-mini",
                temperature = 0.5,
                topP = 1.0,
                topK = 40,
                maxOutputTokens = 512,
                isEnabled = true,
                toolNames = Array.Empty<string>(),
                knowledgeBases = Array.Empty<string>(),
                tags = Array.Empty<string>()
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var list = await tenantB.Client.GetAsync(
            "/api/lari/agents",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var body = await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.False(body.Contains(agentName, StringComparison.Ordinal));
    }

    private static async Task<JsonElement> GetModulesAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/admin/modules", TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken))!;
    }

    private static async Task EnableModuleAsync(HttpClient client, string moduleName)
    {
        var response = await client.PutAsJsonAsync(
            $"/api/admin/modules/{moduleName}",
            new { isEnabled = true },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static bool IsEnabled(JsonElement modules, string moduleName)
        => modules.EnumerateArray()
            .First(module => module.GetProperty("name").GetString() == moduleName)
            .GetProperty("isEnabled")
            .GetBoolean();
}

public sealed class CoreApiRateLimitJourneyTests
{
    [Fact]
    public async Task AnonymousRunRequests_AreRejectedBeforeTenantUserRateLimiting()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();

        for (var attempt = 0; attempt < 35; attempt++)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/lari/runs",
                new { input = "anonymous request must not consume an authenticated quota" },
                TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task LoginRepeatedFromSameCaller_Returns429AndRetryAfter()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var received429 = false;

        for (var attempt = 0; attempt < 20 && !received429; attempt++)
        {
            var response = await tenant.Client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId = tenant.TenantId, identifier = "unknown-user", password = "wrong" },
                TestContext.Current.CancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                received429 = true;
                Assert.NotNull(response.Headers.RetryAfter);
            }
            else
            {
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
        }

        Assert.True(received429, "The OSS auth endpoint did not enforce its rate limit.");
    }

    [Fact]
    public async Task MfaVerificationRepeatedFromSameCaller_Returns429AndRetryAfter()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();
        var received429 = false;

        for (var attempt = 0; attempt < 20 && !received429; attempt++)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/auth/mfa/verify",
                new { mfaChallengeCode = "unknown-challenge", code = "000000" },
                TestContext.Current.CancellationToken);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                received429 = true;
                Assert.NotNull(response.Headers.RetryAfter);
            }
            else
            {
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
        }

        Assert.True(received429, "The OSS MFA verification endpoint did not enforce lari-auth.");
    }

    [Fact]
    public async Task RunRequestsRepeatedFromSameTenantAndUser_Return429AndRetryAfter()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var received429 = false;

        for (var attempt = 0; attempt < 40 && !received429; attempt++)
        {
            var response = await tenant.Client.PostAsJsonAsync(
                "/api/lari/runs",
                new { input = "invalid request avoids scheduling a model run" },
                TestContext.Current.CancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                received429 = true;
                Assert.NotNull(response.Headers.RetryAfter);
            }
            else
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
        }

        Assert.True(received429, "The OSS runs endpoint did not enforce its rate limit.");
    }

    [Fact]
    public async Task ConfiguredRunsLimit_IsTheLimitTheEndpointEnforces_AndTheResponseCarriesRetryAfter()
    {
        await using var factory = new CoreApiFactory { Settings = new Dictionary<string, string?> { ["Lari:RateLimiting:Runs:PermitPerMinute"] = "3" } };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? rejected = null;

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var response = await tenant.Client.PostAsJsonAsync(
                "/api/lari/runs",
                new { input = "invalid request avoids scheduling a model run" },
                TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                rejected ??= response;
            }
        }

        // Three requests were admitted (and refused as bad requests), every later one was limited.
        Assert.Equal(3, statuses.Count(status => status == HttpStatusCode.BadRequest));
        Assert.Equal(3, statuses.Count(status => status == HttpStatusCode.TooManyRequests));
        Assert.NotNull(rejected?.Headers.RetryAfter);
    }

    [Fact]
    public async Task RateLimitingDisabled_NeverLimitsRunsOrLogins()
    {
        await using var factory = new CoreApiFactory { Settings = new Dictionary<string, string?> { ["Lari:RateLimiting:Enabled"] = "false" } };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        for (var attempt = 0; attempt < 45; attempt++)
        {
            var run = await tenant.Client.PostAsJsonAsync(
                "/api/lari/runs",
                new { input = "invalid request avoids scheduling a model run" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, run.StatusCode);
        }

        for (var attempt = 0; attempt < 15; attempt++)
        {
            var login = await tenant.Client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId = tenant.TenantId, identifier = "unknown-user", password = "wrong" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }
    }

    [Theory]
    [InlineData("Lari:RateLimiting:Runs:PermitPerMinute", "0")]
    [InlineData("Lari:RateLimiting:Runs:PermitPerMinute", "many")]
    [InlineData("Lari:RateLimiting:Auth:PermitPerMinute", "-5")]
    [InlineData("Lari:RateLimiting:Enabled", "maybe")]
    public void AnInvalidRateLimitSetting_StopsTheHostAtStartup(string key, string value)
    {
        using var factory = new CoreApiFactory { Settings = new Dictionary<string, string?> { [key] = value } };

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(key, exception.ToString());
    }
}
