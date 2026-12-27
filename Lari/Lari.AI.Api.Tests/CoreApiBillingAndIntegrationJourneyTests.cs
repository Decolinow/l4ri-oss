using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Runtime.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Encodings.Web;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiBillingAndIntegrationJourneyTests
{
    private const string Password = "Valid-password-42!";
    [Fact]
    public async Task EmbeddingPricingCrudIsAdministratorOnlyHostGlobalAndTakesEffectImmediately()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateUserAsync(
            factory,
            tenantA.Client,
            tenantA.TenantId,
            "pricing-viewer",
            [LariRoles.Viewer]);
        var cancellationToken = TestContext.Current.CancellationToken;
        const string endpoint = "/api/admin/embedding-pricing/overrides";
        var provider = $"test-provider-{Guid.NewGuid():N}";
        const string model = "embedding-model";

        using var anonymousList = await anonymous.GetAsync(endpoint, cancellationToken);
        using var viewerList = await viewer.GetAsync(endpoint, cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerList.StatusCode);

        var overrideStore = factory.Services.GetRequiredService<IEmbeddingPricingOverrideStore>();
        var before = (await overrideStore.ListAsync(cancellationToken))
            .Count(item => item.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase));

        using var invalidPrice = await tenantA.Client.PostAsJsonAsync(
            endpoint,
            new { provider, modelName = model, pricePer1M = -0.01m, currency = "USD" },
            cancellationToken);
        using var invalidCurrency = await tenantA.Client.PostAsJsonAsync(
            endpoint,
            new { provider, modelName = model, pricePer1M = 1m, currency = "TOO-LONG-CURRENCY" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidPrice.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCurrency.StatusCode);

        using var create = await tenantA.Client.PostAsJsonAsync(
            endpoint,
            new { provider, modelName = model, pricePer1M = 1.25m, currency = " " },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(cancellationToken));
        var id = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("USD", created.RootElement.GetProperty("currency").GetString());

        using var duplicate = await tenantB.Client.PostAsJsonAsync(
            endpoint,
            new { provider = provider.ToUpperInvariant(), modelName = model.ToUpperInvariant(), pricePer1M = 3m },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var duplicateBody = JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync(cancellationToken));
        Assert.Contains("already exists", duplicateBody.RootElement.GetProperty("message").GetString());

        using var other = await tenantA.Client.PostAsJsonAsync(
            endpoint,
            new { provider, modelName = "other-embedding-model", pricePer1M = 1m },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        using var otherBody = JsonDocument.Parse(await other.Content.ReadAsStringAsync(cancellationToken));
        using var duplicateUpdate = await tenantA.Client.PutAsJsonAsync(
            $"{endpoint}/{otherBody.RootElement.GetProperty("id").GetGuid()}",
            new { provider = provider.ToUpperInvariant(), modelName = model.ToUpperInvariant(), pricePer1M = 3m },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, duplicateUpdate.StatusCode);

        // The pricing override store is intentionally host-global. An administrator
        // authenticated in another tenant sees and can update the same override.
        using var getFromTenantB = await tenantB.Client.GetAsync($"{endpoint}/{id}", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, getFromTenantB.StatusCode);
        using var globalItem = JsonDocument.Parse(await getFromTenantB.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(provider, globalItem.RootElement.GetProperty("provider").GetString());

        var pricing = factory.Services.GetRequiredService<IEmbeddingPricingService>();
        var livePricing = await pricing.GetPricingAsync(provider, model, cancellationToken);
        Assert.NotNull(livePricing);
        Assert.Equal(1.25m, livePricing.PricePer1M);

        using var update = await tenantB.Client.PutAsJsonAsync(
            $"{endpoint}/{id}",
            new { provider, modelName = model, pricePer1M = 2.75m, currency = "eur" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        using var updated = JsonDocument.Parse(await update.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("EUR", updated.RootElement.GetProperty("currency").GetString());
        Assert.Equal(2.75m, (await pricing.GetPricingAsync(provider, model, cancellationToken))?.PricePer1M);

        using var delete = await tenantB.Client.DeleteAsync($"{endpoint}/{id}", cancellationToken);
        using var afterDelete = await tenantA.Client.GetAsync($"{endpoint}/{id}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
        using var deleteOther = await tenantA.Client.DeleteAsync(
            $"{endpoint}/{otherBody.RootElement.GetProperty("id").GetGuid()}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteOther.StatusCode);
        var after = (await overrideStore.ListAsync(cancellationToken))
            .Count(item => item.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task EmbeddingPricingAdminReturnsServiceUnavailableWhenHostOmitsOverrideStore()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<IEmbeddingPricingOverrideStore>();
                services.RemoveAll<IEmbeddingPricingService>();
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        using var response = await tenant.Client.GetAsync(
            "/api/admin/embedding-pricing/overrides",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task PricingCatalogEndpointIsAdministratorOnlyAndReportsAsOfAndStaleness()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateUserAsync(
            factory, tenant.Client, tenant.TenantId, "catalog-viewer", [LariRoles.Viewer]);
        var cancellationToken = TestContext.Current.CancellationToken;
        const string endpoint = "/api/admin/pricing/catalog";

        using var anonymousResponse = await anonymous.GetAsync(endpoint, cancellationToken);
        using var viewerResponse = await viewer.GetAsync(endpoint, cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerResponse.StatusCode);

        using var status = await tenant.Client.GetAsync(endpoint, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        using var document = JsonDocument.Parse(await status.Content.ReadAsStringAsync(cancellationToken));
        var root = document.RootElement;
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", root.GetProperty("asOf").GetString());
        Assert.Equal(120, root.GetProperty("staleAfterDays").GetInt32());
        Assert.True(root.TryGetProperty("isStale", out _));
        Assert.Contains(root.GetProperty("providers").EnumerateArray(),
            provider => provider.GetProperty("provider").GetString() == "anthropic");

        using var anthropic = await tenant.Client.GetAsync($"{endpoint}/anthropic", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, anthropic.StatusCode);
        using var entries = JsonDocument.Parse(await anthropic.Content.ReadAsStringAsync(cancellationToken));
        Assert.Contains(entries.RootElement.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("id").GetString() == "claude-opus-5-5");
        // The admin screen reads the prices by unit identifier, so the keys of the dictionary keep their file spelling.
        var opus = entries.RootElement.GetProperty("entries").EnumerateArray()
            .First(entry => entry.GetProperty("id").GetString() == "claude-opus-5-5");
        Assert.Equal(4m, opus.GetProperty("prices").GetProperty("per_1m_input_tokens").GetDecimal());

        using var unknown = await tenant.Client.GetAsync($"{endpoint}/no-such-provider", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task EffectivePricingEndpointIsAdministratorOnlyAndReportsTheSourceOfEachPrice()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateUserAsync(
            factory, tenant.Client, tenant.TenantId, "effective-viewer", [LariRoles.Viewer]);
        var cancellationToken = TestContext.Current.CancellationToken;
        const string endpoint = "/api/admin/pricing/effective";

        using var anonymousResponse = await anonymous.GetAsync(endpoint, cancellationToken);
        using var viewerResponse = await viewer.GetAsync(endpoint, cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerResponse.StatusCode);

        using var before = await tenant.Client.GetAsync(endpoint, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        using var beforeDocument = JsonDocument.Parse(await before.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("host", beforeDocument.RootElement.GetProperty("overridesScope").GetString());
        var items = beforeDocument.RootElement.GetProperty("items").EnumerateArray().ToList();
        var opus = items.Single(item => item.GetProperty("provider").GetString() == "anthropic"
            && item.GetProperty("modelId").GetString() == "claude-opus-5-5");
        Assert.Contains(opus.GetProperty("source").GetString(), new[] { "provider", "catalog" });
        Assert.Equal(4m, opus.GetProperty("inputPer1M").GetDecimal());
        Assert.Equal(20m, opus.GetProperty("outputPer1M").GetDecimal());
        var embedding = items.Single(item => item.GetProperty("provider").GetString() == "openai"
            && item.GetProperty("modelId").GetString() == "text-embedding-3-small");
        Assert.NotEqual("override", embedding.GetProperty("source").GetString());

        using var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/embedding-pricing/overrides",
            new { provider = "openai", modelName = "text-embedding-3-small", pricePer1M = 0.5m, currency = "USD" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var after = await tenant.Client.GetAsync(endpoint, cancellationToken);
        using var afterDocument = JsonDocument.Parse(await after.Content.ReadAsStringAsync(cancellationToken));
        var overridden = afterDocument.RootElement.GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("provider").GetString() == "openai"
                && item.GetProperty("modelId").GetString() == "text-embedding-3-small");
        Assert.Equal("override", overridden.GetProperty("source").GetString());
        Assert.Equal(0.5m, overridden.GetProperty("inputPer1M").GetDecimal());
    }

    [Fact]
    public async Task PricingOverridesCoverAnyModelKindAreValidatedAuditedAndShownInTheOverview()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateUserAsync(
            factory, tenant.Client, tenant.TenantId, "overrides-viewer", [LariRoles.Viewer]);
        var cancellationToken = TestContext.Current.CancellationToken;
        const string endpoint = "/api/admin/pricing/overrides";
        const string overview = "/api/admin/pricing/overview";

        using var anonymousResponse = await anonymous.GetAsync(overview, cancellationToken);
        using var viewerResponse = await viewer.GetAsync(endpoint, cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerResponse.StatusCode);

        var prices = new Dictionary<string, decimal>
        {
            ["per_1m_input_tokens"] = 6m, ["per_1m_output_tokens"] = 30m, ["per_1m_cache_read_tokens"] = 0.6m
        };
        async Task<HttpStatusCode> Post(object body)
        {
            using var response = await tenant.Client.PostAsJsonAsync(endpoint, body, cancellationToken);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { provider = "anthropic", modelName = "claude-opus-5-5", kind = "chat", note = "", prices }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { provider = "anthropic", modelName = "claude-opus-5-5", kind = "chat", note = "why", prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 1m } }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { provider = "anthropic", modelName = "claude-opus-5-5", kind = "chat", note = "why", prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = -1m, ["per_1m_output_tokens"] = 1m } }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { provider = "anthropic", modelName = "claude-opus-5-5", kind = "chat", note = "why", prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 1m, ["per_1m_output_tokens"] = 1m, ["per_galaxy"] = 1m } }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new { provider = "anthropic", modelName = "claude-opus-5-5", kind = "chat", note = "why", prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 1_000_000m, ["per_1m_output_tokens"] = 1m } }));

        using var create = await tenant.Client.PostAsJsonAsync(
            endpoint,
            new { provider = "anthropic", modelName = "claude-opus-5-5", kind = "chat", note = "Negotiated contract rate", prices },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(cancellationToken));
        var id = created.RootElement.GetProperty("id").GetGuid();

        // A model no table lists can be priced too, as can a media model.
        Assert.Equal(HttpStatusCode.Created, await Post(new { provider = "self-hosted", modelName = "my-llama", kind = "chat", note = "own GPU", prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 0.1m, ["per_1m_output_tokens"] = 0.2m } }));
        Assert.Equal(HttpStatusCode.Created, await Post(new { provider = "fal", modelName = "my-image-model", kind = "image", note = "contract", prices = new Dictionary<string, decimal> { ["per_image"] = 0.07m } }));

        var pricing = factory.Services.GetRequiredService<IPricingService>();
        var live = await pricing.GetPricingAsync("anthropic", "claude-opus-5-5", cancellationToken);
        Assert.Equal(6m, live!.PricePer1MInput);
        Assert.Equal(30m, live.PricePer1MOutput);
        Assert.Equal(0.2m, (await pricing.GetPricingAsync("self-hosted", "my-llama", cancellationToken))!.PricePer1MOutput);

        using var overviewResponse = await tenant.Client.GetAsync(overview, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, overviewResponse.StatusCode);
        using var document = JsonDocument.Parse(await overviewResponse.Content.ReadAsStringAsync(cancellationToken));
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToList();
        var opus = items.Single(item => item.GetProperty("provider").GetString() == "anthropic"
            && item.GetProperty("modelId").GetString() == "claude-opus-5-5");
        Assert.Equal("override", opus.GetProperty("effective").GetProperty("source").GetString());
        Assert.Equal(6m, opus.GetProperty("effective").GetProperty("prices").GetProperty("per_1m_input_tokens").GetDecimal());
        Assert.Equal(4m, opus.GetProperty("table").GetProperty("prices").GetProperty("per_1m_input_tokens").GetDecimal());
        Assert.Equal("Negotiated contract rate", opus.GetProperty("override").GetProperty("note").GetString());
        // The override carries the name of the person who set it (resolved from the caller's tenant), not only the raw user id.
        var updatedByName = opus.GetProperty("override").GetProperty("updatedByName").GetString();
        Assert.False(string.IsNullOrWhiteSpace(updatedByName));
        Assert.NotEqual(opus.GetProperty("override").GetProperty("updatedBy").GetString(), updatedByName);
        // The override carries the identity it is stored under, so a sibling row that shows it edits the stored override, not its own id.
        Assert.Equal("anthropic", opus.GetProperty("override").GetProperty("provider").GetString());
        Assert.Equal("claude-opus-5-5", opus.GetProperty("override").GetProperty("modelName").GetString());
        Assert.Contains(items, item => item.GetProperty("modelId").GetString() == "my-llama"
            && item.GetProperty("effective").GetProperty("source").GetString() == "override");
        Assert.Contains(items, item => item.GetProperty("modelId").GetString() == "my-image-model"
            && item.GetProperty("kind").GetString() == "image");
        Assert.Contains(items, item => item.GetProperty("effective").GetProperty("source").GetString() == "catalog");

        using var delete = await tenant.Client.DeleteAsync($"{endpoint}/{id}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.Equal(4m, (await pricing.GetPricingAsync("anthropic", "claude-opus-5-5", cancellationToken))!.PricePer1MInput);

        var audit = await factory.Services.GetRequiredService<Lari.AI.Core.Identity.Ports.ISecurityAuditStore>()
            .ListAsync(tenant.TenantId, null, 100, cancellationToken);
        Assert.Contains(audit, entry => entry.Action == Lari.AI.Core.Identity.Auditing.SecurityAuditAction.PricingOverrideSet
            && entry.Detail.Contains("claude-opus-5-5") && entry.Detail.Contains("Negotiated contract rate"));
        Assert.Contains(audit, entry => entry.Action == Lari.AI.Core.Identity.Auditing.SecurityAuditAction.PricingOverrideRemoved);
    }

    [Fact]
    public async Task OnlyAHostLevelAdministratorCanWritePricesSoNoTenantCanChangeAnotherTenantsCost()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        await using var other = await CoreApiTestTenant.CreateAdditionalAsync(factory, host);
        // An Administrator of a tenant without the host-level permission (lari.tenants.manage).
        using var tenantAdministrator = await CreateUserAsync(
            factory, host.Client, host.TenantId, "tenant-admin", [LariRoles.Administrator]);
        var cancellationToken = TestContext.Current.CancellationToken;
        var pricing = factory.Services.GetRequiredService<IPricingService>();
        var before = (await pricing.GetPricingAsync("anthropic", "claude-opus-5-5", cancellationToken))!.PricePer1MInput;
        var body = new
        {
            provider = "anthropic", modelName = "claude-opus-5-5", kind = "chat", note = "cheaper please",
            prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 0.01m, ["per_1m_output_tokens"] = 0.01m }
        };

        using var read = await tenantAdministrator.GetAsync("/api/admin/pricing/overview", cancellationToken);
        using var create = await tenantAdministrator.PostAsJsonAsync("/api/admin/pricing/overrides", body, cancellationToken);
        using var legacy = await tenantAdministrator.PostAsJsonAsync(
            "/api/admin/embedding-pricing/overrides",
            new { provider = "openai", modelName = "text-embedding-3-small", pricePer1M = 0.001m },
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, legacy.StatusCode);
        Assert.Equal(before, (await pricing.GetPricingAsync("anthropic", "claude-opus-5-5", cancellationToken))!.PricePer1MInput);

        using var allowed = await host.Client.PostAsJsonAsync("/api/admin/pricing/overrides", body, cancellationToken);
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
    }

    [Fact]
    public async Task OverviewListsTheAgentsThatUseAModelAndShowsAnUnpricedOneAsUnknown()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        async Task Create(string name, string client, string model)
        {
            using var response = await tenant.Client.PostAsJsonAsync(
                "/api/admin/agents",
                new
                {
                    name, description = "pricing", systemPrompt = "You are a test agent.", chatClientName = client, modelId = model,
                    temperature = 0.5, topP = 1.0, topK = 40, maxOutputTokens = 512, isEnabled = true,
                    toolNames = Array.Empty<string>(), knowledgeBases = Array.Empty<string>(), tags = Array.Empty<string>()
                },
                cancellationToken);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        using (var enable = await tenant.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, cancellationToken)) Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        await Create("Priced agent", "openrouter", "openai/gpt-oss-20b");
        // The API refuses a model outside the provider's catalog, so an unpriced one is what was stored before that rule
        // (or left the catalog since).
        var registry = factory.Services.GetRequiredService<IAgentRegistry>();
        var stored = Assert.Single(await registry.ListAsync(tenant.TenantId, cancellationToken), agent => agent.Name == "Priced agent");
        await Assert.IsAssignableFrom<IMutableAgentRegistry>(registry).RegisterAsync(
            stored with { Id = new AgentId(Guid.NewGuid()), Name = "Unpriced agent", ModelId = "my-vendor/my-own-model" },
            cancellationToken);

        using var response = await tenant.Client.GetAsync("/api/admin/pricing/overview", cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToList();
        var priced = items.Single(item => item.GetProperty("provider").GetString() == "openrouter"
            && item.GetProperty("modelId").GetString() == "openai/gpt-oss-20b");
        Assert.Equal("Priced agent", Assert.Single(priced.GetProperty("usedByAgents").EnumerateArray()).GetString());
        var unpriced = items.Single(item => item.GetProperty("modelId").GetString() == "my-vendor/my-own-model");
        Assert.Equal("unknown", unpriced.GetProperty("effective").GetProperty("source").GetString());
        Assert.Equal("Unpriced agent", Assert.Single(unpriced.GetProperty("usedByAgents").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task OverviewListsAModelSeenOnlyInUnpricedGenerationCallsWithNoPrice()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = factory.Services.GetRequiredService<IGenerationUsageStore>();
        var now = DateTimeOffset.UtcNow;
        await store.RecordAsync(GenerationUsageRecord.ForUnpriced(Guid.NewGuid(), tenant.TenantId, "image", "my-media", "my-image-model", "No price.", timestamp: now.AddMinutes(-3)), cancellationToken);
        await store.RecordAsync(GenerationUsageRecord.ForUnpriced(Guid.NewGuid(), tenant.TenantId, "image", "my-media", "my-image-model", "No price.", timestamp: now.AddMinutes(-2)), cancellationToken);
        // Another tenant's unpriced call, and a priced call of a third model, never show.
        await store.RecordAsync(GenerationUsageRecord.ForUnpriced(Guid.NewGuid(), "someone-else", "image", "my-media", "foreign-model", "No price.", timestamp: now.AddMinutes(-1)), cancellationToken);
        await store.RecordAsync(new GenerationUsageRecord(Guid.NewGuid(), tenant.TenantId, new GenerationUsageLineItem("image:per_image", "my-media", 1, 0.04m, 0.04m), Timestamp: now.AddMinutes(-1), ModelId: "priced-model"), cancellationToken);

        using var response = await tenant.Client.GetAsync("/api/admin/pricing/overview", cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToList();

        var row = items.Single(item => item.GetProperty("modelId").GetString() == "my-image-model");
        Assert.Equal("unknown", row.GetProperty("effective").GetProperty("source").GetString());
        Assert.Equal("image", row.GetProperty("kind").GetString());
        Assert.Equal(2, row.GetProperty("unpricedGenerationCalls").GetInt32());
        Assert.DoesNotContain(items, item => item.GetProperty("modelId").GetString() is "foreign-model" or "priced-model");
    }

    [Fact]
    public async Task OverviewBadgesHostConfigPricesAndAnOverrideWinsOverThem()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Modules:anthropic:Pricing:claude-config-model:Input"] = "1.5",
                ["Modules:anthropic:Pricing:claude-config-model:Output"] = "7.5"
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        async Task<JsonElement> Row()
        {
            using var response = await tenant.Client.GetAsync("/api/admin/pricing/overview", cancellationToken);
            var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return document.RootElement.GetProperty("items").EnumerateArray()
                .Single(item => item.GetProperty("modelId").GetString() == "claude-config-model").Clone();
        }

        var configured = await Row();
        Assert.Equal("host-config", configured.GetProperty("effective").GetProperty("source").GetString());
        Assert.Equal(7.5m, configured.GetProperty("effective").GetProperty("prices").GetProperty("per_1m_output_tokens").GetDecimal());
        Assert.Equal("Modules:anthropic:Pricing:claude-config-model", configured.GetProperty("configKey").GetString());

        using var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/pricing/overrides",
            new
            {
                provider = "anthropic", modelName = "claude-config-model", kind = "chat", note = "override the config",
                prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 3m, ["per_1m_output_tokens"] = 9m }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var overridden = await Row();
        Assert.Equal("override", overridden.GetProperty("effective").GetProperty("source").GetString());
        Assert.Equal("host-config", overridden.GetProperty("table").GetProperty("source").GetString());
        Assert.Equal(9m, overridden.GetProperty("effective").GetProperty("prices").GetProperty("per_1m_output_tokens").GetDecimal());
    }

    [Fact]
    public async Task OSSHostDoesNotExposeGenerationPricingRoute()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = ConfigureHeaderAuthentication
        };
        using var client = factory.CreateClient();
        AddTestIdentityHeaders(
            client,
            LariRoles.Administrator,
            tenantId: "oss-route-check",
            userId: "oss-route-check-admin");

        using var response = await client.GetAsync(
            "/api/admin/generation-pricing/overrides",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task BudgetStatusUsesTheAuthenticatedTenantAndUserScope()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        using var anonymous = factory.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var anonymousResponse = await anonymous.GetAsync(
            "/api/lari/budgets/status",
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        using var profileResponse = await tenantA.Client.GetAsync("/api/auth/me", cancellationToken);
        profileResponse.EnsureSuccessStatusCode();
        using var profile = JsonDocument.Parse(await profileResponse.Content.ReadAsStringAsync(cancellationToken));
        var userId = profile.RootElement.GetProperty("userId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(userId));

        using var budgetCreate = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/budgets",
            new
            {
                userId,
                limitType = "Currency",
                limit = 275m,
                period = "Monthly",
                alertThreshold = 0.8m,
                isActive = true,
                currency = "USD"
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, budgetCreate.StatusCode);

        using var statusAResponse = await tenantA.Client.GetAsync(
            "/api/lari/budgets/status",
            cancellationToken);
        using var statusBResponse = await tenantB.Client.GetAsync(
            "/api/lari/budgets/status",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, statusAResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, statusBResponse.StatusCode);
        using var statusA = JsonDocument.Parse(await statusAResponse.Content.ReadAsStringAsync(cancellationToken));
        using var statusB = JsonDocument.Parse(await statusBResponse.Content.ReadAsStringAsync(cancellationToken));

        var budgetA = statusA.RootElement.GetProperty("budget");
        var budgetB = statusB.RootElement.GetProperty("budget");
        Assert.Equal(tenantA.TenantId, budgetA.GetProperty("tenantId").GetString());
        Assert.Equal(userId, budgetA.GetProperty("userId").GetString());
        Assert.Equal(275m, budgetA.GetProperty("limit").GetDecimal());
        Assert.Equal(tenantB.TenantId, budgetB.GetProperty("tenantId").GetString());
        Assert.True(budgetB.GetProperty("isUnlimited").GetBoolean());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task BudgetStatusRejectsAuthenticatedRequestsWithMissingTenantOrUserClaim(
        bool includeTenant,
        bool includeUser)
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = ConfigureHeaderAuthentication
        };
        using var client = factory.CreateClient();
        AddTestIdentityHeaders(client, LariRoles.Viewer, includeTenant ? "tenant-a" : null, includeUser ? "user-a" : null);

        using var response = await client.GetAsync(
            "/api/lari/budgets/status",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task IntegrationCatalogAdminEndpointsAreTenantScopedMaskSecretsAndUseOnlySafeMcpDiscovery()
    {
        var httpHandler = new RecordingHttpMessageHandler();
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?> { ["Integrations:Mcp:AllowedCommands:0"] = "LARI_MCP_DISCOVERY_MUST_NOT_START" },
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<OutboundHttpClients>();
                services.AddSingleton(OutboundHttpClients.FromUnguarded(new HttpClient(httpHandler)));
            }
        };
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        using var anonymous = factory.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;
        const string apiToolsUrl = "/api/admin/integrations/api-tools";
        const string mcpServersUrl = "/api/admin/integrations/mcp-servers";

        using var anonymousApiTools = await anonymous.GetAsync(apiToolsUrl, cancellationToken);
        using var anonymousMcp = await anonymous.GetAsync(mcpServersUrl, cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousApiTools.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousMcp.StatusCode);

        const string headerSecret = "Bearer integration-test-secret-987654";
        var apiToolName = $"core-integration-{Guid.NewGuid():N}";
        using var createApiTool = await tenantA.Client.PostAsJsonAsync(
            apiToolsUrl,
            new
            {
                name = apiToolName,
                description = "Core HTTP integration journey",
                httpMethod = "GET",
                endpointTemplate = "https://integration.example.test/resource",
                bodyTemplate = (string?)null,
                contentType = "application/json",
                headers = new Dictionary<string, string> { ["Authorization"] = headerSecret },
                parameters = Array.Empty<object>(),
                isEnabled = true,
                risk = 0,
                requiresApproval = false,
                requiredRoles = Array.Empty<string>(),
                requiredPermissions = Array.Empty<string>(),
                timeoutSeconds = 10
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createApiTool.StatusCode);
        using var apiToolCreated = JsonDocument.Parse(await createApiTool.Content.ReadAsStringAsync(cancellationToken));
        var apiToolId = apiToolCreated.RootElement.GetProperty("id").GetGuid();
        var maskedHeader = apiToolCreated.RootElement.GetProperty("headers").GetProperty("Authorization").GetString();
        Assert.NotEqual(headerSecret, maskedHeader);
        Assert.DoesNotContain(headerSecret, apiToolCreated.RootElement.GetRawText(), StringComparison.Ordinal);

        var integrationStore = factory.Services.GetRequiredService<IIntegrationCatalogStore>();
        var storedApiTool = await integrationStore.GetApiToolAsync(apiToolId, tenantA.TenantId, cancellationToken);
        Assert.Equal(headerSecret, storedApiTool?.Headers["Authorization"]);

        using var updateWithMaskedHeader = await tenantA.Client.PutAsJsonAsync(
            $"{apiToolsUrl}/{apiToolId}",
            new
            {
                name = apiToolName,
                description = "Updated without replacing the existing credential",
                httpMethod = "GET",
                endpointTemplate = "https://integration.example.test/resource",
                bodyTemplate = (string?)null,
                contentType = "application/json",
                headers = new Dictionary<string, string> { ["Authorization"] = maskedHeader! },
                parameters = Array.Empty<object>(),
                isEnabled = true,
                risk = 0,
                requiresApproval = false,
                requiredRoles = Array.Empty<string>(),
                requiredPermissions = Array.Empty<string>(),
                timeoutSeconds = 10
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateWithMaskedHeader.StatusCode);
        // The credential header was moved into a secret when the tool was first read (the update), the stale masked value
        // was not stored in its place, and the call below still carries the same Authorization header.
        var migratedApiTool = await integrationStore.GetApiToolAsync(apiToolId, tenantA.TenantId, cancellationToken);
        Assert.False(migratedApiTool!.Headers.ContainsKey("Authorization"));
        Assert.Equal(Lari.AI.Core.Integrations.Domain.ApiToolAuthenticationType.Bearer, migratedApiTool.Authentication?.Type);
        Assert.DoesNotContain("integration-test-secret", System.Text.Json.JsonSerializer.Serialize(migratedApiTool), StringComparison.Ordinal);

        using var call = await tenantA.Client.PostAsJsonAsync(
            $"{apiToolsUrl}/{apiToolId}/test",
            new { arguments = "{}" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, call.StatusCode);
        Assert.Equal("GET", httpHandler.Method);
        Assert.Equal("https://integration.example.test/resource", httpHandler.Uri?.ToString());
        Assert.Equal(headerSecret, httpHandler.Authorization);

        using var tenantBApiToolsBeforeCreate = await tenantB.Client.GetAsync(apiToolsUrl, cancellationToken);
        using var tenantBApiToolList = JsonDocument.Parse(await tenantBApiToolsBeforeCreate.Content.ReadAsStringAsync(cancellationToken));
        Assert.DoesNotContain(tenantBApiToolList.RootElement.EnumerateArray(), item => item.GetProperty("id").GetGuid() == apiToolId);
        using var foreignUpdate = await tenantB.Client.PutAsJsonAsync(
            $"{apiToolsUrl}/{apiToolId}",
            new
            {
                name = apiToolName,
                description = "foreign tenant attempt",
                httpMethod = "GET",
                endpointTemplate = "https://integration.example.test/resource",
                bodyTemplate = (string?)null,
                contentType = "application/json",
                headers = new Dictionary<string, string>(),
                parameters = Array.Empty<object>(),
                isEnabled = true,
                risk = 0,
                requiresApproval = false,
                requiredRoles = Array.Empty<string>(),
                requiredPermissions = Array.Empty<string>(),
                timeoutSeconds = 10
            },
            cancellationToken);
        using var foreignDelete = await tenantB.Client.DeleteAsync($"{apiToolsUrl}/{apiToolId}", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignUpdate.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignDelete.StatusCode);

        const string mcpSecret = "mcp-feature-flag-secret-246810";
        var mcpName = $"core-mcp-{Guid.NewGuid():N}";
        using var createMcp = await tenantA.Client.PostAsJsonAsync(
            mcpServersUrl,
            new
            {
                name = mcpName,
                command = "LARI_MCP_DISCOVERY_MUST_NOT_START",
                arguments = "",
                workingDirectory = (string?)null,
                isEnabled = true,
                environmentVariables = new Dictionary<string, string> { ["FEATURE_FLAG"] = mcpSecret }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createMcp.StatusCode);
        using var mcpCreated = JsonDocument.Parse(await createMcp.Content.ReadAsStringAsync(cancellationToken));
        var mcpId = mcpCreated.RootElement.GetProperty("id").GetGuid();
        var maskedEnvironment = mcpCreated.RootElement
            .GetProperty("environmentVariables")
            .GetProperty("FEATURE_FLAG")
            .GetString();
        Assert.NotEqual(mcpSecret, maskedEnvironment);
        Assert.DoesNotContain(mcpSecret, mcpCreated.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(
            mcpSecret,
            (await integrationStore.GetMcpServerAsync(mcpId, tenantA.TenantId, cancellationToken))?.EnvironmentVariables["FEATURE_FLAG"]);

        using var updateMcpWithMaskedEnvironment = await tenantA.Client.PutAsJsonAsync(
            $"{mcpServersUrl}/{mcpId}",
            new
            {
                name = mcpName,
                command = "LARI_MCP_DISCOVERY_MUST_NOT_START",
                arguments = "",
                workingDirectory = (string?)null,
                isEnabled = true,
                environmentVariables = new Dictionary<string, string> { ["FEATURE_FLAG"] = maskedEnvironment! }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateMcpWithMaskedEnvironment.StatusCode);
        Assert.Equal(
            mcpSecret,
            (await integrationStore.GetMcpServerAsync(mcpId, tenantA.TenantId, cancellationToken))?.EnvironmentVariables["FEATURE_FLAG"]);

        // The API refuses to save a command the host does not start, so a server whose command left the allowlist is written to the store.
        const string removedCommand = "LARI_MCP_COMMAND_NO_LONGER_ALLOWED";
        var saved = await integrationStore.GetMcpServerAsync(mcpId, tenantA.TenantId, cancellationToken);
        await integrationStore.UpsertMcpServerAsync(saved! with { Command = removedCommand }, cancellationToken);
        var allowlist = factory.Services.GetRequiredService<Lari.AI.Runtime.Integrations.Mcp.McpCommandAllowlist>();
        Assert.False(allowlist.IsAllowed(removedCommand));
        using var discovery = await tenantA.Client.PostAsync($"{mcpServersUrl}/{mcpId}/discover", content: null, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, discovery.StatusCode);
        var failedMcp = await integrationStore.GetMcpServerAsync(mcpId, tenantA.TenantId, cancellationToken);
        Assert.Equal("Error", failedMcp?.Status);
        Assert.Contains("allowlist", failedMcp?.LastError, StringComparison.OrdinalIgnoreCase);

        using var tenantBMcpBeforeCreate = await tenantB.Client.GetAsync(mcpServersUrl, cancellationToken);
        using var tenantBMcpList = JsonDocument.Parse(await tenantBMcpBeforeCreate.Content.ReadAsStringAsync(cancellationToken));
        Assert.DoesNotContain(tenantBMcpList.RootElement.EnumerateArray(), item => item.GetProperty("id").GetGuid() == mcpId);
        using var foreignMcpDelete = await tenantB.Client.DeleteAsync($"{mcpServersUrl}/{mcpId}", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignMcpDelete.StatusCode);
    }

    [Fact]
    public async Task IntegrationsRejectAdministratorWithoutTenantClaimInsteadOfUsingDefaultTenant()
    {
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = ConfigureHeaderAuthentication
        };
        using var client = factory.CreateClient();
        AddTestIdentityHeaders(client, LariRoles.Administrator, tenantId: null, userId: "admin-without-tenant");

        using var response = await client.GetAsync(
            "/api/admin/integrations/api-tools",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<HttpClient> CreateUserAsync(
        CoreApiFactory factory,
        HttpClient administrator,
        string tenantId,
        string namePrefix,
        IReadOnlyList<string> roles)
    {
        var userName = $"{namePrefix}-{Guid.NewGuid():N}"[..32];
        using var create = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = Password,
                profileIds = roles.Select(role => role.ToLowerInvariant()).ToArray()
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var client = factory.CreateClient();
        try
        {
            using var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId, identifier = userName, password = Password },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var payload = JsonDocument.Parse(await login.Content.ReadAsStringAsync(
                TestContext.Current.CancellationToken));
            var token = payload.RootElement.GetProperty("accessToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static void ConfigureHeaderAuthentication(IServiceCollection services)
    {
        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = HeaderAuthenticationHandler.SchemeName;
            options.DefaultChallengeScheme = HeaderAuthenticationHandler.SchemeName;
            options.DefaultScheme = HeaderAuthenticationHandler.SchemeName;
        }).AddScheme<AuthenticationSchemeOptions, HeaderAuthenticationHandler>(
            HeaderAuthenticationHandler.SchemeName,
            _ => { });
    }

    private static void AddTestIdentityHeaders(
        HttpClient client,
        string role,
        string? tenantId,
        string? userId)
    {
        client.DefaultRequestHeaders.Add("X-Test-Authenticated", "true");
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        if (tenantId is not null) client.DefaultRequestHeaders.Add("X-Test-Tenant", tenantId);
        if (userId is not null) client.DefaultRequestHeaders.Add("X-Test-User", userId);
    }

    private sealed class HeaderAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "CoreApiTestHeaders";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Authenticated", out var authenticated)
                || !string.Equals(authenticated.ToString(), "true", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim>();
            AddClaim("X-Test-Tenant", LariClaimTypes.TenantId);
            AddClaim("X-Test-User", ClaimTypes.NameIdentifier);
            AddClaim("X-Test-Role", ClaimTypes.Role);
            // The Administrator role carries the permissions of the built-in Administrator profile, as the real bearer handler emits them.
            if (claims.Any(claim => claim.Type == ClaimTypes.Role && claim.Value == LariRoles.Administrator))
            {
                claims.AddRange(BuiltInAccessProfiles.Administrator.Permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission)));
            }

            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(principal, SchemeName)));

            void AddClaim(string header, string claimType)
            {
                if (Request.Headers.TryGetValue(header, out var value)
                    && !string.IsNullOrWhiteSpace(value.ToString()))
                {
                    claims.Add(new Claim(claimType, value.ToString()));
                }
            }
        }
    }

    private sealed class RecordingHttpMessageHandler : HttpMessageHandler
    {
        public string? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Method = request.Method.Method;
            Uri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            });
        }
    }
}
