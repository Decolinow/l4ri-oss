using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Reasoning effort, reasoning output and delegation mode of an agent authored through the admin API.</summary>
public sealed class CoreApiAgentReasoningJourneyTests
{
    private static readonly string Executable = OperatingSystem.IsWindows()
        ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    [Fact]
    public async Task CreateStoresTheValuesAndUpdateKeepsReplacesAndClearsThem()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("thinker", reasoningEffort: "high", reasoningOutput: "summary"), ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("High", created.RootElement.GetProperty("reasoningEffort").GetString());
        Assert.Equal("Summary", created.RootElement.GetProperty("reasoningOutput").GetString());

        var stored = await factory.Services.GetRequiredService<IAgentRegistry>()
            .GetAsync(new AgentId(agentId), tenant.TenantId, cancellationToken: ct);
        Assert.Equal(Microsoft.Extensions.AI.ReasoningEffort.High, stored!.ReasoningEffort);
        Assert.Equal(Microsoft.Extensions.AI.ReasoningOutput.Summary, stored.ReasoningOutput);

        // A client that does not send the members keeps them.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("thinker"), ct)).StatusCode);
        var kept = await GetAsync(tenant.Client, agentId, ct);
        Assert.Equal("High", kept.GetProperty("reasoningEffort").GetString());
        Assert.Equal("Summary", kept.GetProperty("reasoningOutput").GetString());

        // A value replaces, case-insensitively.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("thinker", reasoningEffort: "extrahigh", reasoningOutput: "None"), ct)).StatusCode);
        var replaced = await GetAsync(tenant.Client, agentId, ct);
        Assert.Equal("ExtraHigh", replaced.GetProperty("reasoningEffort").GetString());
        Assert.Equal("None", replaced.GetProperty("reasoningOutput").GetString());

        // The explicit flags clear them.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("thinker", clearEffort: true, clearOutput: true), ct)).StatusCode);
        var cleared = await GetAsync(tenant.Client, agentId, ct);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("reasoningEffort").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("reasoningOutput").ValueKind);
    }

    [Theory]
    [InlineData("reasoningEffort", "extreme", "None, Low, Medium, High, ExtraHigh")]
    [InlineData("reasoningEffort", "2", "None, Low, Medium, High, ExtraHigh")]
    [InlineData("reasoningOutput", "verbose", "None, Summary, Full")]
    [InlineData("delegationMode", "Everything", "Explicit, AllVisibleAgents, FirstLevelAgents")]
    public async Task AnInvalidValueIsRejectedWithTheAllowedValues(string field, string value, string allowed)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var response = await tenant.Client.PostAsJsonAsync("/api/admin/agents", Payload(
            "bad",
            reasoningEffort: field == "reasoningEffort" ? value : null,
            reasoningOutput: field == "reasoningOutput" ? value : null,
            delegationMode: field == "delegationMode" ? value : null), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(allowed, await response.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task DelegationModeWinsAndAConflictWithTheLegacyFlagIsRejected()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("router", delegationMode: "FirstLevelAgents"), ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("FirstLevelAgents", created.RootElement.GetProperty("delegationMode").GetString());
        Assert.False(created.RootElement.GetProperty("autoDelegateToAllAgents").GetBoolean());

        // Neither member sent: the stored mode survives an update (it used to fall back to Explicit).
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("router"), ct)).StatusCode);
        Assert.Equal("FirstLevelAgents", (await GetAsync(tenant.Client, agentId, ct)).GetProperty("delegationMode").GetString());

        // The legacy flag off does not discard FirstLevelAgents; on switches AllVisibleAgents on.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("router", autoDelegate: false), ct)).StatusCode);
        Assert.Equal("FirstLevelAgents", (await GetAsync(tenant.Client, agentId, ct)).GetProperty("delegationMode").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("router", autoDelegate: true), ct)).StatusCode);
        var all = await GetAsync(tenant.Client, agentId, ct);
        Assert.Equal("AllVisibleAgents", all.GetProperty("delegationMode").GetString());
        Assert.True(all.GetProperty("autoDelegateToAllAgents").GetBoolean());

        // The legacy flag off turns AllVisibleAgents back into Explicit.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("router", autoDelegate: false), ct)).StatusCode);
        Assert.Equal("Explicit", (await GetAsync(tenant.Client, agentId, ct)).GetProperty("delegationMode").GetString());

        // The mode wins and derives the flag.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("router", delegationMode: "allvisibleagents"), ct)).StatusCode);
        Assert.True((await GetAsync(tenant.Client, agentId, ct)).GetProperty("autoDelegateToAllAgents").GetBoolean());

        var conflict = await Put(tenant.Client, agentId, Payload("router", delegationMode: "Explicit", autoDelegate: true), ct);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Contains("conflicts", await conflict.Content.ReadAsStringAsync(ct));

        var agreeing = await Put(tenant.Client, agentId, Payload("router", delegationMode: "Explicit", autoDelegate: false), ct);
        Assert.Equal(HttpStatusCode.OK, agreeing.StatusCode);
    }

    [Fact]
    public async Task ACliAgentRejectsReasoningAndSwitchingToOneClearsTheStoredValues()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Runtime:CliAgents:Enabled"] = "true",
                ["Runtime:CliAgents:Profiles:0:Id"] = "codex-default",
                ["Runtime:CliAgents:Profiles:0:TenantId"] = "default",
                ["Runtime:CliAgents:Profiles:0:ExecutionKind"] = "codex",
                ["Runtime:CliAgents:Profiles:0:Executable"] = Executable,
                ["Runtime:CliAgents:Profiles:0:CapFromBudget"] = "true",
                ["Runtime:CliAgents:Profiles:0:Connections:0:Id"] = "openai-main",
                ["Runtime:CliAgents:Profiles:0:Connections:0:Provider"] = "openai",
                ["Runtime:CliAgents:Profiles:0:Connections:0:ApiKey"] = "sk-test-never-returned",
                ["Runtime:CliAgents:Profiles:0:Connections:0:Models:0"] = "gpt-test"
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var rejected = await tenant.Client.PostAsJsonAsync("/api/admin/agents", CliPayload("cli-bad", reasoningEffort: "High"), ct);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("native model loop", await rejected.Content.ReadAsStringAsync(ct));

        var create = await tenant.Client.PostAsJsonAsync("/api/admin/agents", Payload("native", reasoningEffort: "Low", reasoningOutput: "Full"), ct);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();

        var switched = await Put(tenant.Client, agentId, CliPayload("native"), ct);
        Assert.True(switched.StatusCode == HttpStatusCode.OK, await switched.Content.ReadAsStringAsync(ct));
        var after = await GetAsync(tenant.Client, agentId, ct);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("reasoningEffort").ValueKind);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("reasoningOutput").ValueKind);
    }

    private static object Payload(
        string name,
        string? reasoningEffort = null,
        string? reasoningOutput = null,
        string? delegationMode = null,
        bool? autoDelegate = null,
        bool? clearEffort = null,
        bool? clearOutput = null) => new
        {
            name,
            description = "Reasoning test agent",
            systemPrompt = "Think.",
            chatClientName = "openrouter",
            modelId = "openai/gpt-4o-mini",
            isEnabled = true,
            toolNames = Array.Empty<string>(),
            knowledgeBases = Array.Empty<string>(),
            tags = new[] { "reasoning-test" },
            reasoningEffort,
            reasoningOutput,
            delegationMode,
            autoDelegateToAllAgents = autoDelegate,
            clearReasoningEffort = clearEffort,
            clearReasoningOutput = clearOutput
        };

    private static object CliPayload(string name, string? reasoningEffort = null) => new
    {
        name,
        description = "cli agent",
        systemPrompt = "be brief",
        executionKind = "codex",
        executionProfileId = "codex-default",
        providerConnectionId = "openai-main",
        modelId = "gpt-test",
        isEnabled = true,
        toolNames = Array.Empty<string>(),
        knowledgeBases = Array.Empty<string>(),
        tags = Array.Empty<string>(),
        reasoningEffort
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
