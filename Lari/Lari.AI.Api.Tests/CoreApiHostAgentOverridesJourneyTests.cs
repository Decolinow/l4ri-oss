using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Agents the host defines (the DefaultAgent) are editable per tenant: the edit is stored as a field-level override, the run uses
/// the effective agent, and "reset to default" removes the override. Also the automatic provider of the DefaultAgent.
/// </summary>
public sealed class CoreApiHostAgentOverridesJourneyTests
{
    private const string Marker = "HOST-OVERRIDE-MARKER";

    [Fact]
    public async Task TheDefaultAgentIsListedAsHostDefinedAndNotCustomized()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        var agent = await DefaultAgentAsync(tenant.Client);

        Assert.Equal("host", agent.GetProperty("origin").GetString());
        Assert.True(agent.GetProperty("isShared").GetBoolean());
        Assert.False(agent.GetProperty("isCustomized").GetBoolean());
        Assert.Empty(agent.GetProperty("customizedFields").EnumerateArray());
        Assert.Empty(agent.GetProperty("hostDefault").EnumerateObject());
        // Automatic: the host pins no provider and no model.
        Assert.Equal(string.Empty, agent.GetProperty("chatClientName").GetString());
    }

    [Fact]
    public async Task EditingTheDefaultAgentStoresAFieldLevelOverrideAndLeavesTheHostDefinitionAlone()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var before = await DefaultAgentAsync(tenant.Client);
        var hostPrompt = before.GetProperty("systemPrompt").GetString()!;

        var response = await Put(tenant.Client, before, new() { ["systemPrompt"] = hostPrompt + "\n" + Marker, ["temperature"] = 0.3 });

        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        using var updated = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = updated.RootElement;
        Assert.True(root.GetProperty("isCustomized").GetBoolean());
        Assert.Equal(["systemPrompt", "temperature"], root.GetProperty("customizedFields").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal(hostPrompt, root.GetProperty("hostDefault").GetProperty("systemPrompt").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("hostDefault").GetProperty("temperature").ValueKind);
        Assert.EndsWith(Marker, root.GetProperty("systemPrompt").GetString());

        var listed = await DefaultAgentAsync(tenant.Client);
        Assert.True(listed.GetProperty("isCustomized").GetBoolean());
        Assert.NotEqual(before.GetProperty("versionId").GetGuid(), listed.GetProperty("versionId").GetGuid());

        // The registry the runtime reads gives the effective agent; the host definition underneath is unchanged.
        var overlay = factory.Services.GetRequiredService<AgentOverlayRegistry>();
        var id = new AgentId(before.GetProperty("id").GetGuid());
        var effective = await overlay.GetAsync(id, tenant.TenantId, cancellationToken: ct);
        var host = await overlay.GetHostAsync(id, tenant.TenantId, ct);
        Assert.EndsWith(Marker, effective!.SystemPrompt);
        Assert.Equal(0.3f, effective.Temperature);
        Assert.Equal(hostPrompt, host!.SystemPrompt);
        Assert.Null(host.Temperature);
    }

    [Fact]
    public async Task TheIterationLimitOfAHostAgentIsAnOverrideLikeTheOtherFields()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var before = await DefaultAgentAsync(tenant.Client);

        var response = await Put(tenant.Client, before, new() { ["maxIterations"] = 5 });

        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        var listed = await DefaultAgentAsync(tenant.Client);
        Assert.Equal(5, listed.GetProperty("maxIterations").GetInt32());
        Assert.Equal(["maxIterations"], listed.GetProperty("customizedFields").EnumerateArray().Select(item => item.GetString()).ToArray());
    }

    [Fact]
    public async Task ASaveThatChangesNothingStoresNoOverrideAndRemovesAnEarlierOne()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var before = await DefaultAgentAsync(tenant.Client);

        var unchanged = await Put(tenant.Client, before, new());
        Assert.True(unchanged.StatusCode == HttpStatusCode.OK, await unchanged.Content.ReadAsStringAsync(ct));
        Assert.False((await DefaultAgentAsync(tenant.Client)).GetProperty("isCustomized").GetBoolean());

        await Put(tenant.Client, before, new() { ["maxOutputTokens"] = 777 });
        Assert.True((await DefaultAgentAsync(tenant.Client)).GetProperty("isCustomized").GetBoolean());

        // Setting the field back to the host value leaves nothing to customize.
        await Put(tenant.Client, before, new() { ["maxOutputTokens"] = null });
        Assert.False((await DefaultAgentAsync(tenant.Client)).GetProperty("isCustomized").GetBoolean());
    }

    [Fact]
    public async Task TheDefaultAgentTakesACollectionByVectorStoreNameNameOrId()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        using (var enable = await tenant.Client.PutAsJsonAsync("/api/admin/modules/in-memory-vector", new { isEnabled = true }, ct))
        {
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        }

        using var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/rag/collections",
            new { name = "Product Handbook", description = "Handbook.", embeddingDimensions = (int?)null, isEnabled = true },
            ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var collection = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var id = collection.RootElement.GetProperty("id").GetGuid().ToString();
        var vectorStoreName = collection.RootElement.GetProperty("vectorStoreName").GetString()!;
        Assert.NotEqual("Product Handbook", vectorStoreName);
        var agent = await DefaultAgentAsync(tenant.Client);
        Assert.Empty(agent.GetProperty("knowledgeBases").EnumerateArray());

        foreach (var reference in new[] { "Product Handbook", id, vectorStoreName })
        {
            var saved = await Put(tenant.Client, agent, new() { ["knowledgeBases"] = new[] { reference } });

            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(ct));
            Assert.Equal(
                [vectorStoreName],
                (await DefaultAgentAsync(tenant.Client)).GetProperty("knowledgeBases").EnumerateArray().Select(item => item.GetString()).ToArray());
        }

        var unknown = await Put(tenant.Client, agent, new() { ["knowledgeBases"] = new[] { "Product Handbook", "no-such-collection" } });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task ResetReturnsTheAgentToTheHostDefinition_AndAnUncustomizedAgentCannotBeReset()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var before = await DefaultAgentAsync(tenant.Client);
        var id = before.GetProperty("id").GetGuid();
        var hostPrompt = before.GetProperty("systemPrompt").GetString();

        var notCustomized = await tenant.Client.DeleteAsync($"/api/admin/agents/{id}/override", ct);
        Assert.Equal(HttpStatusCode.NotFound, notCustomized.StatusCode);

        await Put(tenant.Client, before, new() { ["systemPrompt"] = "Only answer in haiku." });
        Assert.Equal("Only answer in haiku.", (await DefaultAgentAsync(tenant.Client)).GetProperty("systemPrompt").GetString());

        var reset = await tenant.Client.DeleteAsync($"/api/admin/agents/{id}/override", ct);
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        var after = await DefaultAgentAsync(tenant.Client);
        Assert.Equal(hostPrompt, after.GetProperty("systemPrompt").GetString());
        Assert.False(after.GetProperty("isCustomized").GetBoolean());
        Assert.Empty(after.GetProperty("customizedFields").EnumerateArray());

        Assert.Equal(HttpStatusCode.NotFound, (await tenant.Client.DeleteAsync($"/api/admin/agents/{id}/override", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.Client.DeleteAsync($"/api/admin/agents/{Guid.NewGuid()}/override", ct)).StatusCode);
    }

    [Fact]
    public async Task OverridesArePerTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var first = await CoreApiTestTenant.CreateAsync(factory);
        await using var second = await CoreApiTestTenant.CreateAdditionalAsync(factory, first);
        var ct = TestContext.Current.CancellationToken;
        var firstView = await DefaultAgentAsync(first.Client);
        var hostPrompt = firstView.GetProperty("systemPrompt").GetString();

        await Put(first.Client, firstView, new() { ["systemPrompt"] = "First tenant only." });

        var secondView = await DefaultAgentAsync(second.Client);
        Assert.False(secondView.GetProperty("isCustomized").GetBoolean());
        Assert.Equal(hostPrompt, secondView.GetProperty("systemPrompt").GetString());
        var id = firstView.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await second.Client.DeleteAsync($"/api/admin/agents/{id}/override", ct)).StatusCode);

        // The second tenant customizes independently; resetting the first does not touch it.
        await Put(second.Client, secondView, new() { ["systemPrompt"] = "Second tenant only." });
        Assert.Equal(HttpStatusCode.NoContent, (await first.Client.DeleteAsync($"/api/admin/agents/{id}/override", ct)).StatusCode);
        Assert.Equal("Second tenant only.", (await DefaultAgentAsync(second.Client)).GetProperty("systemPrompt").GetString());
        Assert.Equal(hostPrompt, (await DefaultAgentAsync(first.Client)).GetProperty("systemPrompt").GetString());
    }

    [Fact]
    public async Task EditAndResetAreAudited()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var agent = await DefaultAgentAsync(tenant.Client);

        await Put(tenant.Client, agent, new() { ["systemPrompt"] = "Audited prompt.", ["tags"] = new[] { "built-in", "mine" } });
        await tenant.Client.DeleteAsync($"/api/admin/agents/{agent.GetProperty("id").GetGuid()}/override", ct);

        using var audit = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/admin/security-audit?limit=100", ct));
        var entries = audit.RootElement.EnumerateArray().ToArray();
        var set = Assert.Single(entries, entry => entry.GetProperty("action").ValueKind == JsonValueKind.String
            ? entry.GetProperty("action").GetString() == "AgentOverrideSet"
            : entry.GetProperty("action").GetInt32() == (int)Lari.AI.Core.Identity.Auditing.SecurityAuditAction.AgentOverrideSet);
        Assert.Equal("DefaultAgent", set.GetProperty("identifier").GetString());
        Assert.Contains("systemPrompt", set.GetProperty("detail").GetString());
        Assert.Contains("tags", set.GetProperty("detail").GetString());
        Assert.Contains(entries, entry => entry.GetProperty("action").ValueKind == JsonValueKind.String
            ? entry.GetProperty("action").GetString() == "AgentOverrideReset"
            : entry.GetProperty("action").GetInt32() == (int)Lari.AI.Core.Identity.Auditing.SecurityAuditAction.AgentOverrideReset);
    }

    [Fact]
    public async Task AHostAgentCanBeDisabledButNotDeletedOrRenamed()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var agent = await DefaultAgentAsync(tenant.Client);
        var id = agent.GetProperty("id").GetGuid();

        var delete = await tenant.Client.DeleteAsync($"/api/admin/agents/{id}", ct);
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Contains("Disable it instead", await delete.Content.ReadAsStringAsync(ct));

        var renamed = await Put(tenant.Client, agent, new() { ["name"] = "Renamed" });
        Assert.Equal(HttpStatusCode.BadRequest, renamed.StatusCode);

        var disabled = await Put(tenant.Client, agent, new() { ["isEnabled"] = false });
        Assert.True(disabled.StatusCode == HttpStatusCode.OK, await disabled.Content.ReadAsStringAsync(ct));
        var listed = await DefaultAgentAsync(tenant.Client);
        Assert.False(listed.GetProperty("isEnabled").GetBoolean());
        Assert.Equal(["isEnabled"], listed.GetProperty("customizedFields").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal(HttpStatusCode.NoContent, (await tenant.Client.DeleteAsync($"/api/admin/agents/{id}/override", ct)).StatusCode);
        Assert.True((await DefaultAgentAsync(tenant.Client)).GetProperty("isEnabled").GetBoolean());
    }

    [Fact]
    public async Task ATenantAgentHasNothingToResetAndIsLabelledTenantOwned()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        using (var enable = await tenant.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, ct))
        {
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        }

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            new
            {
                name = "mine",
                description = "A tenant agent",
                systemPrompt = "Hi.",
                chatClientName = "openrouter",
                modelId = "openai/gpt-4o-mini",
                isEnabled = true,
                toolNames = Array.Empty<string>(),
                knowledgeBases = Array.Empty<string>(),
                tags = Array.Empty<string>()
            },
            ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        Assert.Equal("tenant", created.RootElement.GetProperty("origin").GetString());
        Assert.False(created.RootElement.GetProperty("isCustomized").GetBoolean());

        var reset = await tenant.Client.DeleteAsync($"/api/admin/agents/{created.RootElement.GetProperty("id").GetGuid()}/override", ct);
        Assert.Equal(HttpStatusCode.Conflict, reset.StatusCode);
    }

    [Fact]
    public async Task TheRunUsesTheEffectiveAgent_AndAResetRestoresTheHostPrompt()
    {
        var client = new RecordingChatClient();
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Modules:openrouter:ApiKey"] = "test-only-fake-key",
                ["Modules:openrouter:Model"] = "vendor/test-model"
            },
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new FixedProvider(client));
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var agent = await DefaultAgentAsync(tenant.Client);
        var id = agent.GetProperty("id").GetGuid();

        await Put(tenant.Client, agent, new() { ["systemPrompt"] = agent.GetProperty("systemPrompt").GetString() + "\n" + Marker });
        await RunDefaultAgentAsync(factory, tenant, "first");
        Assert.Contains(Marker, client.LastSystemPrompt);

        await tenant.Client.DeleteAsync($"/api/admin/agents/{id}/override", TestContext.Current.CancellationToken);
        await RunDefaultAgentAsync(factory, tenant, "second");
        Assert.DoesNotContain(Marker, client.LastSystemPrompt);
    }

    [Fact]
    public async Task ARunsRecordedVersion_StillResolves_AfterTheAgentIsEditedOrReset()
    {
        // A paused run resumes with the version it recorded: after an edit or reset replaced it, the registry answers with the current effective definition instead of failing.
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var agent = await DefaultAgentAsync(tenant.Client);
        var overlay = factory.Services.GetRequiredService<AgentOverlayRegistry>();
        var id = new AgentId(agent.GetProperty("id").GetGuid());
        var hostVersion = (await overlay.GetHostAsync(id, tenant.TenantId, ct))!.VersionId;

        await Put(tenant.Client, agent, new() { ["systemPrompt"] = "Version one." });
        var running = await overlay.GetAsync(id, tenant.TenantId, cancellationToken: ct);
        Assert.NotEqual(hostVersion, running!.VersionId);

        await Put(tenant.Client, agent, new() { ["systemPrompt"] = "Version two." });
        await tenant.Client.DeleteAsync($"/api/admin/agents/{id.Value}/override", ct);

        // The run recorded the effective version, which is gone now: it resumes on the current definition.
        var resumed = await overlay.GetAsync(id, tenant.TenantId, running.VersionId, ct);
        Assert.NotNull(resumed);
        Assert.Equal(hostVersion, resumed.VersionId);
        // A version the host stored is returned exactly.
        Assert.Equal(hostVersion, (await overlay.GetAsync(id, tenant.TenantId, hostVersion, ct))!.VersionId);
    }

    // The automatic provider of the DefaultAgent.

    [Fact]
    public async Task WithNoUsableProvider_TheDefaultAgentRunFailsWithTheNotConfiguredError()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        var runId = await StartDefaultAgentRunAsync(tenant, "hello");
        var run = await PollUntilTerminalAsync(factory, runId);

        Assert.Equal(AgentRunState.Failed, run.State);
        // The terminal state is visible a moment before the failure event is appended: wait for the event.
        var eventStore = factory.Services.GetRequiredService<IAgentRunEventStore>();
        IReadOnlyList<AgentRunEvent> events = [];
        for (var attempt = 0; attempt < 50; attempt++)
        {
            events = await eventStore.GetByRunAsync(new AgentRunId(runId), cancellationToken: TestContext.Current.CancellationToken);
            if (events.Any(evt => evt.Type == AgentRunEventType.RunFailed)) break;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        var failure = Assert.Single(events, evt => evt.Type == AgentRunEventType.RunFailed);
        Assert.Equal("No model provider is configured: add a key in Admin > Modules.", failure.Message);
        Assert.Contains("provider_not_configured", JsonSerializer.Serialize(failure.Data));

        // The chat selector says so too.
        using var agents = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/lari/agents", TestContext.Current.CancellationToken));
        var resolved = agents.RootElement.EnumerateArray().Single(item => item.GetProperty("isDefault").GetBoolean()).GetProperty("resolvedProvider");
        Assert.Equal("none", resolved.GetProperty("source").GetString());
    }

    [Fact]
    public async Task AConfiguredProviderServesTheAutomaticDefaultAgent_AndTheTraceSaysWhich()
    {
        var client = new RecordingChatClient();
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Modules:openrouter:ApiKey"] = "test-only-fake-key",
                ["Modules:openrouter:Model"] = "vendor/test-model"
            },
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new FixedProvider(client));
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        var runId = await StartDefaultAgentRunAsync(tenant, "hello");
        var run = await PollUntilTerminalAsync(factory, runId);

        Assert.Equal(AgentRunState.Completed, run.State);
        Assert.Equal("openrouter", run.ResolvedChatClientName);
        Assert.Equal("vendor/test-model", run.ResolvedModelId);
        Assert.Equal("openrouter", client.LastProvider);
        var events = await factory.Services.GetRequiredService<IAgentRunEventStore>().GetByRunAsync(new AgentRunId(runId), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(events, evt => evt.Message == "Automatic provider: OpenRouter · vendor/test-model.");

        using var agents = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/lari/agents", TestContext.Current.CancellationToken));
        var resolved = agents.RootElement.EnumerateArray().Single(item => item.GetProperty("isDefault").GetBoolean()).GetProperty("resolvedProvider");
        Assert.Equal("automatic", resolved.GetProperty("source").GetString());
        Assert.Equal("OpenRouter", resolved.GetProperty("displayName").GetString());
        Assert.Equal("vendor/test-model", resolved.GetProperty("model").GetString());
    }

    [Fact]
    public async Task AnExplicitDefaultAgentProvider_PinsItAsBefore()
    {
        var client = new RecordingChatClient();
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["DefaultAgent:ChatClientName"] = "anthropic",
                ["DefaultAgent:ModelId"] = "claude-test",
                ["Modules:openrouter:ApiKey"] = "test-only-fake-key"
            },
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new FixedProvider(client));
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        var runId = await StartDefaultAgentRunAsync(tenant, "hello");
        var run = await PollUntilTerminalAsync(factory, runId);

        Assert.Equal("anthropic", run.ResolvedChatClientName);
        Assert.Equal("claude-test", run.ResolvedModelId);
        Assert.Equal("anthropic", client.LastProvider);
        var events = await factory.Services.GetRequiredService<IAgentRunEventStore>().GetByRunAsync(new AgentRunId(runId), cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(events, evt => evt.Message.StartsWith("Automatic provider", StringComparison.Ordinal));
    }

    // Helpers.

    private static async Task<JsonElement> DefaultAgentAsync(HttpClient client)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/admin/agents", TestContext.Current.CancellationToken));
        return document.RootElement.EnumerateArray().Single(item => item.GetProperty("name").GetString() == "DefaultAgent").Clone();
    }

    /// <summary>PUTs the agent as the editor would: everything it shows, with the given changes on top.</summary>
    private static Task<HttpResponseMessage> Put(HttpClient client, JsonElement agent, Dictionary<string, object?> changes)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = agent.GetProperty("name").GetString(),
            ["description"] = agent.GetProperty("description").GetString(),
            ["systemPrompt"] = agent.GetProperty("systemPrompt").GetString(),
            ["chatClientName"] = agent.GetProperty("chatClientName").GetString(),
            ["modelId"] = agent.GetProperty("modelId").GetString(),
            ["isEnabled"] = agent.GetProperty("isEnabled").GetBoolean(),
            ["toolNames"] = agent.GetProperty("toolNames").EnumerateArray().Select(item => item.GetString()).ToArray(),
            ["knowledgeBases"] = agent.GetProperty("knowledgeBases").EnumerateArray().Select(item => item.GetString()).ToArray(),
            ["tags"] = agent.GetProperty("tags").EnumerateArray().Select(item => item.GetString()).ToArray(),
            ["skillBindings"] = agent.GetProperty("skillBindings").Deserialize<object[]>(),
        };
        foreach (var (key, value) in changes)
        {
            body[key] = value;
        }

        return client.PutAsJsonAsync($"/api/admin/agents/{agent.GetProperty("id").GetGuid()}", body, TestContext.Current.CancellationToken);
    }

    private static async Task<Guid> StartDefaultAgentRunAsync(CoreApiTestTenant tenant, string input)
    {
        var response = await tenant.Client.PostAsJsonAsync(
            "/api/lari/runs", new { useDefaultAgent = true, input }, TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.GetProperty("runId").GetGuid();
    }

    private static async Task RunDefaultAgentAsync(CoreApiFactory factory, CoreApiTestTenant tenant, string input)
    {
        var run = await PollUntilTerminalAsync(factory, await StartDefaultAgentRunAsync(tenant, input));
        Assert.True(
            run.State == AgentRunState.Completed,
            string.Join(" | ", (await factory.Services.GetRequiredService<IAgentRunEventStore>().GetByRunAsync(run.Id, cancellationToken: TestContext.Current.CancellationToken)).Select(evt => evt.Type + ":" + evt.Message)));
    }

    private static async Task<AgentRun> PollUntilTerminalAsync(CoreApiFactory factory, Guid runId)
    {
        var runStore = factory.Services.GetRequiredService<IRunStore>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var run = await runStore.GetAsync(new AgentRunId(runId), "default", timeout.Token);
            if (run is not null
                && run.State is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut)
            {
                return run;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private sealed class FixedProvider(RecordingChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null)
        {
            client.LastProvider = name;
            return client;
        }

        public IReadOnlyList<string> GetRegisteredClientNames() => ["openrouter", "anthropic"];

        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
        {
            client.LastProvider = name;
            return ValueTask.FromResult<IChatClient?>(client);
        }
    }

    private sealed class RecordingChatClient : IChatClient
    {
        public string? LastProvider { get; set; }
        public string LastSystemPrompt { get; private set; } = string.Empty;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Record(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Record(messages);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        private void Record(IEnumerable<ChatMessage> messages)
            => LastSystemPrompt = string.Join("\n", messages.Where(message => message.Role == ChatRole.System).Select(message => message.Text));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
