using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Reserve models (fallback models) of an agent authored through the admin API.</summary>
public sealed class CoreApiAgentFallbackModelsJourneyTests
{
    [Fact]
    public async Task CreateStoresTheListAndUpdateKeepsReplacesAndClearsIt()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("reserve", [new { modelId = "openai/gpt-4o" }]), ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();
        var reserve = Assert.Single(created.RootElement.GetProperty("fallbackModels").EnumerateArray());
        Assert.Equal("openai/gpt-4o", reserve.GetProperty("modelId").GetString());
        Assert.Equal(string.Empty, reserve.GetProperty("chatClientName").GetString());

        var stored = await factory.Services.GetRequiredService<IAgentRegistry>()
            .GetAsync(new AgentId(agentId), tenant.TenantId, cancellationToken: ct);
        Assert.Equal(new AgentFallbackModel("openai/gpt-4o"), Assert.Single(stored!.FallbackModels));

        // A client that does not send the member keeps the list.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("reserve"), ct)).StatusCode);
        Assert.Single((await GetAsync(tenant.Client, agentId, ct)).GetProperty("fallbackModels").EnumerateArray());

        // An explicit provider is stored by its canonical name; the new list replaces the old one in order.
        var replaced = await Put(tenant.Client, agentId, Payload("reserve", [
            new { modelId = "openai/gpt-4o", chatClientName = "openrouter" },
            new { modelId = "openai/gpt-4.1-mini", chatClientName = (string?)null }]), ct);
        Assert.True(replaced.StatusCode == HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync(ct));
        var models = (await GetAsync(tenant.Client, agentId, ct)).GetProperty("fallbackModels").EnumerateArray()
            .Select(item => item.GetProperty("modelId").GetString()).ToArray();
        Assert.Equal(["openai/gpt-4o", "openai/gpt-4.1-mini"], models);

        // An empty list turns the fallback off.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("reserve", []), ct)).StatusCode);
        Assert.Empty((await GetAsync(tenant.Client, agentId, ct)).GetProperty("fallbackModels").EnumerateArray());
    }

    [Fact]
    public async Task AnAgentWithoutReserveModelsReportsAnEmptyList()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var create = await tenant.Client.PostAsJsonAsync("/api/admin/agents", Payload("plain"), ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        Assert.Empty(created.RootElement.GetProperty("fallbackModels").EnumerateArray());
    }

    [Fact]
    public async Task InvalidListsAreRejectedWithAMessage()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        await AssertRejectedAsync(tenant.Client, [new { modelId = "  " }], "needs a model id", ct);
        await AssertRejectedAsync(tenant.Client, [new { modelId = "openai/gpt-4o-mini" }], "repeats the main model", ct);
        await AssertRejectedAsync(
            tenant.Client, [new { modelId = "openai/gpt-4o" }, new { modelId = "OPENAI/GPT-4O" }], "repeats", ct);
        await AssertRejectedAsync(tenant.Client, [new { modelId = "openai/gpt-4o", chatClientName = "nope" }], "not a configured model provider", ct);
        await AssertRejectedAsync(
            tenant.Client,
            Enumerable.Range(0, 4).Select(index => new { modelId = $"openai/gpt-4o-{index}" }).ToArray(),
            "At most 3", ct);
    }

    [Fact]
    public async Task AReserveModelOfADisabledProviderIsRejected()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var response = await tenant.Client.PostAsJsonAsync("/api/admin/agents", Payload(
            "disabled", [new { modelId = "gemini-2.5-flash", chatClientName = "google-gemini" }]), ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("not enabled", await response.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task AnAgentEditorWithoutThePermissionCannotSetReserveModels()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        using var anonymous = factory.CreateClient();

        var response = await anonymous.PostAsJsonAsync(
            "/api/admin/agents", Payload("denied", [new { modelId = "openai/gpt-4o" }]), ct);

        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TheIterationLimitOfAnAgentIsStoredKeptClearedAndBounded()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);
        object Limited(int? maxIterations, bool? clear = null) => new
        {
            name = "rounds",
            description = "Iteration limit test agent",
            chatClientName = "openrouter",
            modelId = "openai/gpt-4o-mini",
            isEnabled = true,
            maxIterations,
            clearMaxIterations = clear
        };

        var create = await tenant.Client.PostAsJsonAsync("/api/admin/agents", Limited(12), ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(12, created.RootElement.GetProperty("maxIterations").GetInt32());
        Assert.True(created.RootElement.GetProperty("defaultMaxIterations").GetInt32() > 0);
        var stored = await factory.Services.GetRequiredService<IAgentRegistry>()
            .GetAsync(new AgentId(agentId), tenant.TenantId, cancellationToken: ct);
        Assert.Equal(12, stored!.MaxIterations);

        // A client that does not send the member keeps the limit.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Limited(null), ct)).StatusCode);
        Assert.Equal(12, (await GetAsync(tenant.Client, agentId, ct)).GetProperty("maxIterations").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(tenant.Client, agentId, Limited(0), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(tenant.Client, agentId, Limited(101), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Limited(null, clear: true), ct)).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await GetAsync(tenant.Client, agentId, ct)).GetProperty("maxIterations").ValueKind);
    }

    private static async Task AssertRejectedAsync(HttpClient client, object[] fallback, string expected, CancellationToken ct)
    {
        var response = await client.PostAsJsonAsync("/api/admin/agents", Payload("bad", fallback), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, body);
        Assert.Contains(expected, body, StringComparison.OrdinalIgnoreCase);
    }

    private static object Payload(string name, object[]? fallbackModels = null) => new
    {
        name,
        description = "Reserve model test agent",
        systemPrompt = "Answer.",
        chatClientName = "openrouter",
        modelId = "openai/gpt-4o-mini",
        isEnabled = true,
        toolNames = Array.Empty<string>(),
        knowledgeBases = Array.Empty<string>(),
        tags = new[] { "fallback-test" },
        fallbackModels
    };

    private static Task<HttpResponseMessage> Put(HttpClient client, Guid agentId, object payload, CancellationToken ct)
        => client.PutAsJsonAsync($"/api/admin/agents/{agentId}", payload, ct);

    private static async Task EnableProviderAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, Guid agentId, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/admin/agents", ct));
        return document.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == agentId).Clone();
    }
}
