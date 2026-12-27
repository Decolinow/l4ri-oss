using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Provider settings of an agent authored through the admin API: the metadata, the validation and the persistence.</summary>
public sealed class CoreApiAgentProviderOptionsJourneyTests
{
    [Fact]
    public async Task TheOptionsEndpointListsOnlyAgentOverridableSettingsWithTheProviderValue()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var document = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/admin/agent-providers/openrouter/options", ct));
        var options = document.RootElement.GetProperty("options").EnumerateArray().ToArray();

        var names = options.Select(option => option.GetProperty("name").GetString()).ToArray();
        Assert.Equal(["TimeoutSeconds"], names);
        var timeout = options[0];
        Assert.Equal("int", timeout.GetProperty("type").GetString());
        Assert.Equal("600", timeout.GetProperty("providerValue").GetString());
        Assert.True(timeout.GetProperty("isCeiling").GetBoolean());
        // Nothing the operator set: the declared default is shown as the default but is not a limit.
        Assert.Equal(JsonValueKind.Null, timeout.GetProperty("limit").ValueKind);
        Assert.Equal(3600, timeout.GetProperty("max").GetInt32());
        Assert.False(timeout.GetProperty("isHostPinned").GetBoolean());
    }

    [Fact]
    public async Task TheOptionsEndpointNeverListsSecretsEndpointsOrDefaultModels()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        var body = await tenant.Client.GetStringAsync("/api/admin/agent-providers/openrouter/options", ct);

        foreach (var forbidden in new[] { "ApiKey", "BaseUrl", "SiteUrl", "SiteName", "EmbedModel", "\"Model\"" })
        {
            Assert.DoesNotContain(forbidden, body, StringComparison.Ordinal);
        }

        using var unknown = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/admin/agent-providers/nope/options", ct));
        Assert.False(unknown.RootElement.GetProperty("available").GetBoolean());
        Assert.Empty(unknown.RootElement.GetProperty("options").EnumerateArray());
    }

    [Fact]
    public async Task NoWiredModuleFlagsASecretAnEndpointAReadOnlyOrAnUntypedParameterAsAgentOverridable()
    {
        await using var factory = new CoreApiFactory();
        var registry = factory.Services.GetRequiredService<Lari.AI.Core.Modules.Ports.IModuleRegistry>();

        var flagged = registry.ListRegistered()
            .SelectMany(module => module.Parameters.Where(parameter => parameter.AgentOverridable).Select(parameter => (module, parameter)))
            .ToArray();

        Assert.NotEmpty(flagged);
        foreach (var (module, parameter) in flagged)
        {
            var label = $"{module.Name}.{parameter.Name}";
            Assert.True(!parameter.IsSecret, label);
            Assert.True(!parameter.IsReadOnly, label);
            Assert.True(parameter.Type is not null, label);
            Assert.True(parameter.Type is not (Lari.AI.Core.Modules.Domain.ModuleParameterType.Url or Lari.AI.Core.Modules.Domain.ModuleParameterType.Secret), label);
            Assert.DoesNotMatch("(Key|Secret|Password|Credential|Url|Endpoint|Host|Token(?!s|Counting))", parameter.Name);
            Assert.True(AgentProviderOptions.IsOverridable(parameter), label);
        }
    }

    [Fact]
    public async Task CreateStoresTheOptionsAndUpdateKeepsReplacesAndClearsThem()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("tuned", new Dictionary<string, string> { ["timeoutseconds"] = " 120 " }), ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("120", created.RootElement.GetProperty("providerOptions").GetProperty("TimeoutSeconds").GetString());

        var stored = await factory.Services.GetRequiredService<IAgentRegistry>()
            .GetAsync(new AgentId(agentId), tenant.TenantId, cancellationToken: ct);
        Assert.Equal("120", stored!.ProviderOptions!["TimeoutSeconds"]);

        // A client that does not send the member keeps it.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("tuned", null), ct)).StatusCode);
        Assert.Equal("120", (await GetAsync(tenant.Client, agentId, ct)).GetProperty("providerOptions").GetProperty("TimeoutSeconds").GetString());

        // A map replaces; an empty value means "not overridden".
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("tuned", new() { ["TimeoutSeconds"] = "300" }), ct)).StatusCode);
        Assert.Equal("300", (await GetAsync(tenant.Client, agentId, ct)).GetProperty("providerOptions").GetProperty("TimeoutSeconds").GetString());

        // An empty map clears them.
        Assert.Equal(HttpStatusCode.OK, (await Put(tenant.Client, agentId, Payload("tuned", new()), ct)).StatusCode);
        Assert.Empty((await GetAsync(tenant.Client, agentId, ct)).GetProperty("providerOptions").EnumerateObject());
    }

    [Theory]
    [InlineData("ApiKey", "sk-live", "cannot be set per agent")]
    [InlineData("BaseUrl", "https://evil.example", "cannot be set per agent")]
    [InlineData("Model", "x", "cannot be set per agent")]
    [InlineData("Gone", "1", "has no setting")]
    [InlineData("TimeoutSeconds", "soon", "whole number")]
    [InlineData("TimeoutSeconds", "5000", "at most 3600")]
    public async Task AnInvalidOrForbiddenSettingIsRejectedWithAReason(string key, string value, string reason)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var response = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("bad", new Dictionary<string, string> { [key] = value }), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains(reason, body);
        Assert.DoesNotContain("sk-live", body);
    }

    [Fact]
    public async Task ANumericSettingMayExceedTheDeclaredDefaultButNotAValueTheOperatorSet()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);

        var aboveDefault = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("patient", new Dictionary<string, string> { ["TimeoutSeconds"] = "900" }), ct);
        Assert.True(aboveDefault.StatusCode == HttpStatusCode.Created, await aboveDefault.Content.ReadAsStringAsync(ct));

        using (var saved = await tenant.Client.PutAsJsonAsync(
            "/api/admin/modules/openrouter/parameters/TimeoutSeconds", new { value = "300" }, ct))
        {
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(ct));
        }

        using var document = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/admin/agent-providers/openrouter/options", ct));
        var timeout = document.RootElement.GetProperty("options")[0];
        Assert.Equal("300", timeout.GetProperty("limit").GetString());
        Assert.Equal("300", timeout.GetProperty("providerValue").GetString());

        var raised = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("impatient", new Dictionary<string, string> { ["TimeoutSeconds"] = "900" }), ct);
        Assert.Equal(HttpStatusCode.BadRequest, raised.StatusCode);
        Assert.Contains("may not exceed the provider value 300", await raised.Content.ReadAsStringAsync(ct));

        var lowered = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("quick", new Dictionary<string, string> { ["TimeoutSeconds"] = "60" }), ct);
        Assert.Equal(HttpStatusCode.Created, lowered.StatusCode);
    }

    [Fact]
    public async Task ChangingTheProviderDropsTheStoredSettings()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        await EnableProviderAsync(tenant.Client, ct);
        using (var anthropic = await tenant.Client.PutAsJsonAsync("/api/admin/modules/anthropic", new { isEnabled = true }, ct))
        {
            Assert.Equal(HttpStatusCode.OK, anthropic.StatusCode);
        }

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", Payload("switcher", new Dictionary<string, string> { ["TimeoutSeconds"] = "120" }), ct);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();

        // Same request without the member, other provider: the openrouter settings do not follow.
        var moved = await Put(tenant.Client, agentId, Payload("switcher", null, provider: "anthropic", model: "claude-opus-5-5"), ct);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync(ct));
        Assert.Empty((await GetAsync(tenant.Client, agentId, ct)).GetProperty("providerOptions").EnumerateObject());

        // The anthropic descriptor offers prompt caching, validated by its own typed rules.
        var caching = await Put(
            tenant.Client, agentId,
            Payload("switcher", new() { ["PromptCaching"] = "true", ["CacheTtl"] = "1H" }, provider: "anthropic", model: "claude-opus-5-5"), ct);
        Assert.True(caching.StatusCode == HttpStatusCode.OK, await caching.Content.ReadAsStringAsync(ct));
        var stored = (await GetAsync(tenant.Client, agentId, ct)).GetProperty("providerOptions");
        Assert.Equal("true", stored.GetProperty("PromptCaching").GetString());
        Assert.Equal("1h", stored.GetProperty("CacheTtl").GetString());

        var badEnum = await Put(
            tenant.Client, agentId, Payload("switcher", new() { ["CacheTtl"] = "2h" }, provider: "anthropic", model: "claude-opus-5-5"), ct);
        Assert.Equal(HttpStatusCode.BadRequest, badEnum.StatusCode);
    }

    [Fact]
    public async Task SavingSamplingSettingsTheModelDoesNotTakeSaysSoAndStillSaves()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        using (var anthropic = await tenant.Client.PutAsJsonAsync("/api/admin/modules/anthropic", new { isEnabled = true }, ct))
        {
            Assert.Equal(HttpStatusCode.OK, anthropic.StatusCode);
        }

        object Agent(float? temperature) => new
        {
            name = "sampled",
            description = "Sampling test agent",
            chatClientName = "anthropic",
            modelId = "claude-sonnet-5-5",
            isEnabled = true,
            toolNames = Array.Empty<string>(),
            knowledgeBases = Array.Empty<string>(),
            temperature
        };

        using var create = await tenant.Client.PostAsJsonAsync("/api/admin/agents", Agent(0.3f), ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var warning = Assert.Single(created.RootElement.GetProperty("warnings").EnumerateArray()).GetString()!;
        Assert.Contains("claude-sonnet-5-5", warning);
        Assert.Contains("temperature", warning, StringComparison.OrdinalIgnoreCase);

        using var cleared = await Put(tenant.Client, created.RootElement.GetProperty("id").GetGuid(), Agent(null), ct);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using var updated = JsonDocument.Parse(await cleared.Content.ReadAsStringAsync(ct));
        Assert.Empty(updated.RootElement.GetProperty("warnings").EnumerateArray());
    }

    private static object Payload(string name,Dictionary<string, string>? providerOptions, string provider = "openrouter", string model = "openai/gpt-4o-mini") => new
    {
        name,
        description = "Provider options test agent",
        systemPrompt = "Be brief.",
        chatClientName = provider,
        modelId = model,
        isEnabled = true,
        toolNames = Array.Empty<string>(),
        knowledgeBases = Array.Empty<string>(),
        tags = new[] { "provider-options-test" },
        providerOptions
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
