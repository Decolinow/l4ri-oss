using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiTenantCatalogsJourneyTests
{
    [Fact]
    public async Task PromptPlaceholderAndSkillCatalogsSupportTenantScopedCrud()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N");

        await AssertTenantScopedCrudAsync(
            tenantA.Client,
            tenantB.Client,
            collectionPath: "/api/admin/prompts",
            itemPath: key => $"/api/admin/prompts/{key}",
            key: $"tenant-prompt-{suffix}",
            valueProperty: "content",
            createBody: (key, content) => new
            {
                key,
                displayName = "Tenant Prompt",
                description = "Prompt catalog isolation",
                content,
                ownerModule = "core-tests",
                tags = new[] { "isolation" },
                isEnabled = true
            },
            updateBody: key => new
            {
                key,
                displayName = "Tenant Prompt Updated",
                description = "Updated prompt",
                content = "tenant-a-updated",
                ownerModule = "core-tests",
                tags = new[] { "isolation", "updated" },
                isEnabled = true
            },
            cancellationToken);

        var placeholderName = $"tenant_value_{suffix}";
        await AssertPlaceholderTenantScopedCrudAsync(
            tenantA.Client,
            tenantB.Client,
            key: placeholderName,
            cancellationToken);

        var skillKey = $"tenant-skill-{suffix}";
        await AssertTenantScopedCrudAsync(
            tenantA.Client,
            tenantB.Client,
            collectionPath: "/api/admin/skills",
            itemPath: key => $"/api/admin/skills/{key}",
            key: skillKey,
            valueProperty: "instructions",
            createBody: (key, instructions) => new
            {
                key,
                displayName = "Tenant Skill",
                description = "Skill catalog isolation",
                instructions,
                allowedTools = Array.Empty<string>(),
                ownerModule = "core-tests",
                tags = new[] { "isolation" },
                isEnabled = true
            },
            updateBody: key => new
            {
                key,
                displayName = "Tenant Skill Updated",
                description = "Updated skill",
                instructions = "tenant-a-updated",
                allowedTools = Array.Empty<string>(),
                ownerModule = "core-tests",
                tags = new[] { "isolation", "updated" },
                isEnabled = true
            },
            cancellationToken);
    }

    [Fact]
    public async Task MemoryAndRagPolicyTemplatesAreTenantScopedOverHttp()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N");

        await AssertTenantScopedPolicyAsync(
            tenantA.Client,
            tenantB.Client,
            collectionPath: "/api/admin/memory/policies",
            createBody: new { name = $"Memory template {suffix}", description = "Tenant A" },
            updateBody: new { name = $"Memory template {suffix}", description = "Tenant A updated" },
            cancellationToken);

        await AssertTenantScopedPolicyAsync(
            tenantA.Client,
            tenantB.Client,
            collectionPath: "/api/admin/rag/policies",
            createBody: new { name = $"RAG template {suffix}", description = "Tenant A" },
            updateBody: new { name = $"RAG template {suffix}", description = "Tenant A updated" },
            cancellationToken);
    }

    [Fact]
    public async Task RagPolicyWithEverySearchSourceDisabled_AnswersBadRequestOverHttp()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/policies",
            new
            {
                name = $"All off {Guid.NewGuid():N}",
                hybridSearch = new { vectorEnabled = false, keywordEnabled = false, graphEnabled = false }
            },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Enable at least one search source.", await response.Content.ReadAsStringAsync(cancellationToken));
    }

    [Fact]
    public async Task RagPolicyWithMaxResultsAboveTheCeiling_AnswersBadRequestOverHttp()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/policies",
            new { name = $"Too wide {Guid.NewGuid():N}", hybridSearch = new { maxResults = 21 } },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("between 1 and 20", await response.Content.ReadAsStringAsync(cancellationToken));
    }

    [Fact]
    public async Task RagPolicyChunking_IsValidatedLikeCoreClearedAndSelectableOnUploadOverHttp()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var name = $"Chunking {Guid.NewGuid():N}";

        using var overlapAtBudget = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/policies",
            new { name, chunking = new { maxTokensPerChunk = 100, overlapTokens = 100 } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, overlapAtBudget.StatusCode);

        using var created = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/policies",
            new { name, chunking = new { maxTokensPerChunk = 100, overlapTokens = 10, semanticBreakpointPercentile = 0 } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync(cancellationToken));
        var policyId = createdBody.RootElement.GetProperty("id").GetGuid();

        using var both = await tenant.Client.PutAsJsonAsync(
            $"/api/admin/rag/policies/{policyId}",
            new { name, clearChunking = true, chunking = new { maxTokensPerChunk = 100 } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);

        using var cleared = await tenant.Client.PutAsJsonAsync(
            $"/api/admin/rag/policies/{policyId}",
            new { name, clearChunking = true },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using var clearedBody = JsonDocument.Parse(await cleared.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(JsonValueKind.Null, clearedBody.RootElement.GetProperty("chunking").ValueKind);

        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent("hello"u8.ToArray()), "file", "a.txt" },
            { new StringContent(Guid.NewGuid().ToString()), "policyId" }
        };
        using var unknownPolicy = await tenant.Client.PostAsync(
            $"/api/admin/rag/collections/{Guid.NewGuid()}/documents/preview", form, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownPolicy.StatusCode);
        Assert.Contains("rag_policy_not_found", await unknownPolicy.Content.ReadAsStringAsync(cancellationToken));
    }

    private static async Task AssertTenantScopedCrudAsync(
        HttpClient tenantA,
        HttpClient tenantB,
        string collectionPath,
        Func<string, string> itemPath,
        string key,
        string valueProperty,
        Func<string, string, object> createBody,
        Func<string, object> updateBody,
        CancellationToken cancellationToken)
    {
        using var createA = await tenantA.PostAsJsonAsync(
            collectionPath, createBody(key, "tenant-a-original"), cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createA.StatusCode);

        using var hiddenFromB = await tenantB.GetAsync(itemPath(key), cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, hiddenFromB.StatusCode);
        using var duplicateInB = await tenantB.PostAsJsonAsync(
            collectionPath, createBody(key, "tenant-b-original"), cancellationToken);
        Assert.Equal(HttpStatusCode.Created, duplicateInB.StatusCode);

        using var updateA = await tenantA.PutAsJsonAsync(itemPath(key), updateBody(key), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateA.StatusCode);
        using var getA = await tenantA.GetAsync(itemPath(key), cancellationToken);
        using var getB = await tenantB.GetAsync(itemPath(key), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, getA.StatusCode);
        Assert.Equal(HttpStatusCode.OK, getB.StatusCode);
        using var bodyA = JsonDocument.Parse(await getA.Content.ReadAsStringAsync(cancellationToken));
        using var bodyB = JsonDocument.Parse(await getB.Content.ReadAsStringAsync(cancellationToken));
        Assert.NotEqual(
            bodyA.RootElement.GetProperty("tenantId").GetString(),
            bodyB.RootElement.GetProperty("tenantId").GetString());
        Assert.Equal("tenant-a-updated", bodyA.RootElement.GetProperty(valueProperty).GetString());
        Assert.Equal("tenant-b-original", bodyB.RootElement.GetProperty(valueProperty).GetString());

        using var deleteB = await tenantB.DeleteAsync(itemPath(key), cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteB.StatusCode);
        using var stillExistsA = await tenantA.GetAsync(itemPath(key), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, stillExistsA.StatusCode);
        using var deleteA = await tenantA.DeleteAsync(itemPath(key), cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteA.StatusCode);
    }

    private static async Task AssertPlaceholderTenantScopedCrudAsync(
        HttpClient tenantA,
        HttpClient tenantB,
        string key,
        CancellationToken cancellationToken)
    {
        object CreateBody(string value) => new
        {
            name = key,
            description = "Tenant placeholder isolation",
            source = 0,
            value,
            toolName = (string?)null,
            toolArguments = "{}",
            defaultValue = (string?)null
        };

        using var createA = await tenantA.PostAsJsonAsync(
            "/api/admin/placeholders", CreateBody("tenant-a-original"), cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createA.StatusCode);

        using var listBBeforeCreate = await tenantB.GetAsync("/api/admin/placeholders", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listBBeforeCreate.StatusCode);
        using (var placeholdersB = JsonDocument.Parse(
                   await listBBeforeCreate.Content.ReadAsStringAsync(cancellationToken)))
        {
            Assert.DoesNotContain(
                placeholdersB.RootElement.EnumerateArray(),
                placeholder => placeholder.GetProperty("name").GetString() == key);
        }

        using var createB = await tenantB.PostAsJsonAsync(
            "/api/admin/placeholders", CreateBody("tenant-b-original"), cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createB.StatusCode);
        using var updateA = await tenantA.PutAsJsonAsync(
            $"/api/admin/placeholders/{key}", CreateBody("tenant-a-updated"), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateA.StatusCode);

        using var listA = await tenantA.GetAsync("/api/admin/placeholders", cancellationToken);
        using var listB = await tenantB.GetAsync("/api/admin/placeholders", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listA.StatusCode);
        Assert.Equal(HttpStatusCode.OK, listB.StatusCode);
        using var placeholdersA = JsonDocument.Parse(await listA.Content.ReadAsStringAsync(cancellationToken));
        using var placeholdersBUpdated = JsonDocument.Parse(await listB.Content.ReadAsStringAsync(cancellationToken));
        var placeholderA = Assert.Single(
            placeholdersA.RootElement.EnumerateArray(),
            placeholder => placeholder.GetProperty("name").GetString() == key);
        var placeholderB = Assert.Single(
            placeholdersBUpdated.RootElement.EnumerateArray(),
            placeholder => placeholder.GetProperty("name").GetString() == key);
        Assert.NotEqual(
            placeholderA.GetProperty("tenantId").GetString(),
            placeholderB.GetProperty("tenantId").GetString());
        Assert.Equal("tenant-a-updated", placeholderA.GetProperty("value").GetString());
        Assert.Equal("tenant-b-original", placeholderB.GetProperty("value").GetString());

        using var deleteB = await tenantB.DeleteAsync($"/api/admin/placeholders/{key}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteB.StatusCode);
        using var listAAfterDeleteB = await tenantA.GetAsync("/api/admin/placeholders", cancellationToken);
        using var placeholdersAAfterDeleteB = JsonDocument.Parse(
            await listAAfterDeleteB.Content.ReadAsStringAsync(cancellationToken));
        Assert.Contains(
            placeholdersAAfterDeleteB.RootElement.EnumerateArray(),
            placeholder => placeholder.GetProperty("name").GetString() == key);

        using var deleteA = await tenantA.DeleteAsync($"/api/admin/placeholders/{key}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteA.StatusCode);
    }

    private static async Task AssertTenantScopedPolicyAsync(
        HttpClient tenantA,
        HttpClient tenantB,
        string collectionPath,
        object createBody,
        object updateBody,
        CancellationToken cancellationToken)
    {
        using var createA = await tenantA.PostAsJsonAsync(collectionPath, createBody, cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createA.StatusCode);
        using var createdA = JsonDocument.Parse(await createA.Content.ReadAsStringAsync(cancellationToken));
        var idA = createdA.RootElement.GetProperty("id").GetGuid();

        using var hiddenFromB = await tenantB.GetAsync($"{collectionPath}/{idA}", cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, hiddenFromB.StatusCode);
        using var createB = await tenantB.PostAsJsonAsync(collectionPath, createBody, cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createB.StatusCode);
        using var createdB = JsonDocument.Parse(await createB.Content.ReadAsStringAsync(cancellationToken));
        var idB = createdB.RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(idA, idB);

        using var updateA = await tenantA.PutAsJsonAsync($"{collectionPath}/{idA}", updateBody, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, updateA.StatusCode);
        using var deleteB = await tenantB.DeleteAsync($"{collectionPath}/{idB}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteB.StatusCode);
        using var stillExistsA = await tenantA.GetAsync($"{collectionPath}/{idA}", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, stillExistsA.StatusCode);
        using var deleteA = await tenantA.DeleteAsync($"{collectionPath}/{idA}", cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteA.StatusCode);
    }
}
