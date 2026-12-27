using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Testing an unsaved agent, and what managing agents lets a person read.</summary>
public sealed class CoreApiAgentDraftJourneyTests
{
    private const string Password = "Valid-password-42!";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADraftIsRunWithoutChangingTheSavedAgent()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var agent = await DefaultAgentAsync(admin.Client);
        var id = agent.GetProperty("id").GetGuid();

        using var drafted = await admin.Client.PostAsJsonAsync($"/api/admin/agents/{id}/draft-test", Body(agent, "DRAFT-MARKER"), Ct);
        Assert.True(drafted.StatusCode == HttpStatusCode.OK, await drafted.Content.ReadAsStringAsync(Ct));
        var versionId = (await drafted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("versionId").GetGuid();

        using var started = await admin.Client.PostAsJsonAsync("/api/lari/runs", new { agentId = id, input = "hello", draftVersionId = versionId }, Ct);
        Assert.True(started.StatusCode == HttpStatusCode.OK, await started.Content.ReadAsStringAsync(Ct));
        var runId = (await started.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("runId").GetGuid();

        var run = await factory.Services.GetRequiredService<IRunStore>().GetAsync(new AgentRunId(runId), admin.TenantId, Ct);
        Assert.Equal(versionId, run!.VersionId!.Value);
        var registry = factory.Services.GetRequiredService<IAgentRegistry>();
        var draft = await registry.GetAsync(new AgentId(id), admin.TenantId, new AgentVersionId(versionId), Ct);
        Assert.Contains("DRAFT-MARKER", draft!.SystemPrompt);
        var saved = await registry.GetAsync(new AgentId(id), admin.TenantId, cancellationToken: Ct);
        Assert.DoesNotContain("DRAFT-MARKER", saved!.SystemPrompt);
        Assert.False((await DefaultAgentAsync(admin.Client)).GetProperty("isCustomized").GetBoolean());
    }

    [Fact]
    public async Task OnlyWhoManagesAgentsTestsADraft()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var agent = await DefaultAgentAsync(admin.Client);
        var id = agent.GetProperty("id").GetGuid();
        using var drafted = await admin.Client.PostAsJsonAsync($"/api/admin/agents/{id}/draft-test", Body(agent, "DRAFT"), Ct);
        var versionId = (await drafted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("versionId").GetGuid();
        using var runner = await UserAsync(factory, admin.Client, "runner", [LariPermissions.RunsExecute]);

        using var create = await runner.PostAsJsonAsync($"/api/admin/agents/{id}/draft-test", Body(agent, "DRAFT"), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        using var run = await runner.PostAsJsonAsync("/api/lari/runs", new { agentId = id, input = "hello", draftVersionId = versionId }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, run.StatusCode);
    }

    [Fact]
    public async Task WhoManagesAgentsReadsWhatAnAgentPointsToAndWritesNoneOfIt()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        using var manager = await UserAsync(factory, admin.Client, "agents", [LariPermissions.AgentsManage]);

        foreach (var path in new[] { "/api/admin/memory/policies", "/api/admin/rag/policies", "/api/admin/rag/collections", "/api/admin/access-profiles" })
        {
            using var read = await manager.GetAsync(path, Ct);
            Assert.True(read.StatusCode == HttpStatusCode.OK, $"{path}: {read.StatusCode}");
            using var write = await manager.PostAsJsonAsync(path, new { name = "Refused" }, Ct);
            Assert.True(write.StatusCode == HttpStatusCode.Forbidden, $"{path}: {write.StatusCode}");
        }
    }

    private static object Body(JsonElement agent, string prompt) => new
    {
        name = agent.GetProperty("name").GetString(),
        description = agent.GetProperty("description").GetString(),
        systemPrompt = prompt,
        chatClientName = agent.GetProperty("chatClientName").GetString(),
        modelId = agent.GetProperty("modelId").GetString(),
        isEnabled = true,
        toolNames = agent.GetProperty("toolNames").EnumerateArray().Select(item => item.GetString()).ToArray(),
    };

    private static async Task<JsonElement> DefaultAgentAsync(HttpClient client)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/admin/agents", Ct));
        return document.RootElement.EnumerateArray().Single(item => item.GetProperty("name").GetString() == "DefaultAgent").Clone();
    }

    // A person holding one custom profile with exactly these permissions.
    private static async Task<HttpClient> UserAsync(CoreApiFactory factory, HttpClient administrator, string name, string[] permissions)
    {
        using var profile = await administrator.PostAsJsonAsync("/api/admin/access-profiles", new { name, permissions }, Ct);
        Assert.Equal(HttpStatusCode.Created, profile.StatusCode);
        var profileId = (await profile.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
        var userName = $"{name}-{Guid.NewGuid():N}"[..24];
        using var created = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds = new[] { profileId } },
            Ct);
        Assert.True(created.IsSuccessStatusCode, $"{(int)created.StatusCode} {await created.Content.ReadAsStringAsync(Ct)}");
        var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, Ct);
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString());
        return client;
    }
}
