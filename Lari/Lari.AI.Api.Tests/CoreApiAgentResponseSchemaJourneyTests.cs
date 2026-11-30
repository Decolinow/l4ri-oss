using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>The response schema of an agent authored through the admin API.</summary>
public sealed class CoreApiAgentResponseSchemaJourneyTests
{
    private const string Schema = """{"type":"object","properties":{"label":{"type":"string"}},"required":["label"],"additionalProperties":false}""";

    [Fact]
    public async Task CreateReturnsTheSchemaAndUpdateKeepsReplacesAndClearsIt()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            Payload("extractor", new { name = "classification", schema = JsonDocument.Parse(Schema).RootElement, strict = false }),
            ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();
        var returned = created.RootElement.GetProperty("responseSchema");
        Assert.Equal("classification", returned.GetProperty("name").GetString());
        Assert.False(returned.GetProperty("strict").GetBoolean());
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(Schema).RootElement, returned.GetProperty("schema")));

        var stored = await factory.Services.GetRequiredService<IAgentRegistry>()
            .GetAsync(new AgentId(agentId), tenant.TenantId, cancellationToken: ct);
        Assert.Equal("classification", stored!.ResponseSchema!.Name);

        // A client that does not send the member keeps the stored schema.
        var keep = await tenant.Client.PutAsJsonAsync($"/api/admin/agents/{agentId}", Payload("extractor", null), ct);
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        Assert.Equal("classification", (await GetSchemaAsync(tenant.Client, agentId, ct)).GetProperty("name").GetString());

        // A new schema replaces it.
        var replace = await tenant.Client.PutAsJsonAsync(
            $"/api/admin/agents/{agentId}",
            Payload("extractor", new { name = "other", schema = JsonDocument.Parse("""{"type":"object"}""").RootElement }),
            ct);
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        var replaced = await GetSchemaAsync(tenant.Client, agentId, ct);
        Assert.Equal("other", replaced.GetProperty("name").GetString());
        Assert.True(replaced.GetProperty("strict").GetBoolean());

        // The explicit flag clears it.
        var clear = await tenant.Client.PutAsJsonAsync(
            $"/api/admin/agents/{agentId}", Payload("extractor", null, clearResponseSchema: true), ct);
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await GetSchemaAsync(tenant.Client, agentId, ct)).ValueKind);
    }

    [Theory]
    [InlineData("""{"name":"bad name!","schema":{"type":"object"}}""", "name")]
    [InlineData("""{"name":"ok","schema":[1,2]}""", "JSON object")]
    [InlineData("""{"name":"ok"}""", "empty")]
    public async Task AnInvalidSchemaIsRejectedWithABadRequest(string schemaJson, string expectedFragment)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var response = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("extractor", JsonDocument.Parse(schemaJson).RootElement), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expectedFragment, await response.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task AnAgentCreatedWithoutASchemaReportsNone()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var create = await tenant.Client.PostAsJsonAsync("/api/admin/agents", Payload("plain", null), ct);

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        Assert.Equal(JsonValueKind.Null, created.RootElement.GetProperty("responseSchema").ValueKind);
    }

    private static object Payload(string name, object? responseSchema, bool? clearResponseSchema = null) => new
    {
        name,
        description = "Response schema test agent",
        systemPrompt = "Extract the label.",
        chatClientName = "openrouter",
        modelId = "openai/gpt-4o-mini",
        isEnabled = true,
        toolNames = Array.Empty<string>(),
        knowledgeBases = Array.Empty<string>(),
        tags = new[] { "response-schema-test" },
        responseSchema,
        clearResponseSchema
    };

    private static async Task EnableProviderAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<JsonElement> GetSchemaAsync(HttpClient client, Guid agentId, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/admin/agents", ct));
        var agent = document.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == agentId);
        return agent.GetProperty("responseSchema").Clone();
    }
}
