using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiCliAgentJourneyTests
{
    private static readonly string Executable = OperatingSystem.IsWindows()
        ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    private static CoreApiFactory EnabledFactory() => new()
    {
        Settings = new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Id"] = "codex-default",
            ["Runtime:CliAgents:Profiles:0:TenantId"] = "default",
            ["Runtime:CliAgents:Profiles:0:ExecutionKind"] = "codex",
            ["Runtime:CliAgents:Profiles:0:Executable"] = Executable,
            ["Runtime:CliAgents:Profiles:0:CapFromBudget"] = "true",
            ["Runtime:CliAgents:MaxApprovalPausesPerRun"] = "3",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Id"] = "openai-main",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Provider"] = "openai",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ApiKey"] = "sk-test-never-returned",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Models:0"] = "gpt-test"
        }
    };

    private static object Payload(string name, string? kind, string? profile, string? connection, string model) => new
    {
        name,
        description = "cli agent",
        systemPrompt = "be brief",
        executionKind = kind,
        executionProfileId = profile,
        providerConnectionId = connection,
        modelId = model,
        isEnabled = true,
        toolNames = Array.Empty<string>(),
        knowledgeBases = Array.Empty<string>(),
        tags = Array.Empty<string>()
    };

    [Fact]
    public async Task CatalogListsOnlySanitizedTenantProfilesAndAgentsValidateAgainstIt()
    {
        await using var factory = EnabledFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var options = await tenant.Client.GetAsync("/api/admin/agent-execution-options", ct);
        Assert.Equal(HttpStatusCode.OK, options.StatusCode);
        var body = await options.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("sk-test-never-returned", body);
        Assert.DoesNotContain(Executable, body, StringComparison.OrdinalIgnoreCase);
        using var json = JsonDocument.Parse(body);
        var profile = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal("codex", profile.GetProperty("executionKind").GetString());
        Assert.Equal("openai-main", profile.GetProperty("connections")[0].GetProperty("id").GetString());

        using var created = await tenant.Client.PostAsJsonAsync("/api/admin/agents",
            Payload($"cli-{Guid.NewGuid():N}", "codex", "codex-default", "openai-main", "gpt-test"), ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var agent = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct));
        Assert.Equal("codex", agent.RootElement.GetProperty("executionKind").GetString());
        Assert.Equal("codex-default", agent.RootElement.GetProperty("executionProfileId").GetString());

        foreach (var invalid in new[]
        {
            Payload("bad-model", "codex", "codex-default", "openai-main", "other-model"),
            Payload("bad-connection", "codex", "codex-default", "other", "gpt-test"),
            Payload("bad-profile", "codex", "other", "openai-main", "gpt-test"),
            Payload("bad-kind", "claude-code", "codex-default", "openai-main", "gpt-test"),
            Payload("unknown-kind", "rm-rf", "codex-default", "openai-main", "gpt-test"),
        })
        {
            using var response = await tenant.Client.PostAsJsonAsync("/api/admin/agents", invalid, ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task AgentProvidersCatalogIsFilteredByExecutionKind()
    {
        await using var factory = EnabledFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        // No parameter: the legacy response, with no version header.
        using var legacy = await tenant.Client.GetAsync("/api/admin/agent-providers", ct);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.False(legacy.Headers.Contains("X-Lari-Catalog-Version"));
        var legacyBody = await legacy.Content.ReadAsStringAsync(ct);

        // lari: the same array as the unfiltered call, versioned.
        using var lari = await tenant.Client.GetAsync("/api/admin/agent-providers?executionKind=lari", ct);
        Assert.Equal(HttpStatusCode.OK, lari.StatusCode);
        Assert.Equal("2", Assert.Single(lari.Headers.GetValues("X-Lari-Catalog-Version")));
        Assert.Equal(legacyBody, await lari.Content.ReadAsStringAsync(ct));

        // A CLI kind lists the enabled connections of the tenant's profiles of that kind, with no secret.
        foreach (var query in new[] { "executionKind=codex", "executionKind=Codex", "executionKind=%20codex%20", "executionKind=codex&executionProfileId=codex-default" })
        {
            using var codex = await tenant.Client.GetAsync($"/api/admin/agent-providers?{query}", ct);
            Assert.Equal(HttpStatusCode.OK, codex.StatusCode);
            Assert.Equal("2", Assert.Single(codex.Headers.GetValues("X-Lari-Catalog-Version")));
            var body = await codex.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain("sk-test-never-returned", body);
            Assert.DoesNotContain(Executable, body, StringComparison.OrdinalIgnoreCase);
            using var json = JsonDocument.Parse(body);
            var entry = Assert.Single(json.RootElement.EnumerateArray());
            Assert.Equal("openai-main", entry.GetProperty("name").GetString());
            Assert.Equal("openai-main", entry.GetProperty("connectionId").GetString());
            Assert.Equal("codex", entry.GetProperty("executionKind").GetString());
            Assert.Equal("codex-default", entry.GetProperty("executionProfileId").GetString());
            Assert.Equal("openai", entry.GetProperty("provider").GetString());
            Assert.Equal("gpt-test", Assert.Single(entry.GetProperty("models").EnumerateArray()).GetProperty("id").GetString());
        }

        // Another kind, or an unknown profile, is an empty list.
        foreach (var query in new[] { "executionKind=claude-code", "executionKind=codex&executionProfileId=missing" })
        {
            using var empty = await tenant.Client.GetAsync($"/api/admin/agent-providers?{query}", ct);
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            Assert.Equal("[]", (await empty.Content.ReadAsStringAsync(ct)).Trim());
        }

        // Invalid combinations.
        foreach (var (query, message) in new[]
        {
            ("executionKind=bogus", "Unknown agent execution type."),
            ("executionKind=codex&executionKind=lari", "Unknown agent execution type."),
            ("executionProfileId=x", "executionProfileId requires a CLI executionKind."),
            ("executionKind=lari&executionProfileId=x", "executionProfileId requires a CLI executionKind.")
        })
        {
            using var bad = await tenant.Client.GetAsync($"/api/admin/agent-providers?{query}", ct);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains(message, await bad.Content.ReadAsStringAsync(ct));
        }

        // agent-execution-options is unchanged.
        using var options = await tenant.Client.GetAsync("/api/admin/agent-execution-options", ct);
        using var optionsJson = JsonDocument.Parse(await options.Content.ReadAsStringAsync(ct));
        Assert.Equal("openai-main", Assert.Single(optionsJson.RootElement.EnumerateArray())
            .GetProperty("connections")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task AgentProvidersCliKindsAreEmptyWhenTheHostHasNotEnabledCliAgents()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var response = await tenant.Client.GetAsync("/api/admin/agent-providers?executionKind=opencode", ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[]", (await response.Content.ReadAsStringAsync(ct)).Trim());
    }

    [Fact]
    public async Task CliTypesAreRejectedWhenTheHostHasNotEnabledThem()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var options = await tenant.Client.GetAsync("/api/admin/agent-execution-options", ct);
        Assert.Equal("[]", (await options.Content.ReadAsStringAsync(ct)).Trim());
        using var response = await tenant.Client.PostAsJsonAsync("/api/admin/agents",
            Payload("disabled", "claude-code", "p", "c", "m"), ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
