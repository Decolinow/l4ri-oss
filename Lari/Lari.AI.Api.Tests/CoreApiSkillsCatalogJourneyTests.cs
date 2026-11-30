using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Skills admin API edge cases and the agent skill-binding round trip over the community HTTP host.</summary>
public sealed class CoreApiSkillsCatalogJourneyTests
{
    private static object Skill(string key, string instructions = "Be brief.") => new
    {
        key, displayName = "Journey skill", description = "d", instructions,
        allowedTools = Array.Empty<string>(), ownerModule = "core-tests", tags = new[] { "t" }, isEnabled = true
    };

    [Fact]
    public async Task DuplicateAndMissingSkillsAreRejectedWithTheRightStatus()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var key = $"dup-{Guid.NewGuid():N}";

        using var created = await tenant.Client.PostAsJsonAsync("/api/admin/skills", Skill(key), ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var duplicate = await tenant.Client.PostAsJsonAsync("/api/admin/skills", Skill(key.ToUpperInvariant()), ct);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var missing = $"missing-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.Client.GetAsync($"/api/admin/skills/{missing}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.Client.PutAsJsonAsync($"/api/admin/skills/{missing}", Skill(missing), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.Client.DeleteAsync($"/api/admin/skills/{missing}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.Client.GetAsync($"/api/admin/skills/{missing}/export", ct)).StatusCode);
    }

    [Fact]
    public async Task ASkillExportsAndImportsBackAsANewVersionAndMalformedFilesFailIndependently()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        var key = $"roundtrip-{Guid.NewGuid():N}";
        using var created = await tenant.Client.PostAsJsonAsync("/api/admin/skills", Skill(key, "Summarise in one line."), ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var export = await tenant.Client.GetAsync($"/api/admin/skills/{key}/export", ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var markdown = await export.Content.ReadAsStringAsync(ct);
        Assert.Contains("Summarise in one line.", markdown);

        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes(markdown)), "files", $"{key}.md" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes("this is not a skill file")), "files", "broken.md" }
        };
        using var import = await tenant.Client.PostAsync("/api/admin/skills/import", form, ct);
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        using var results = JsonDocument.Parse(await import.Content.ReadAsStringAsync(ct));
        var items = results.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.True(items.Single(i => i.GetProperty("fileName").GetString() == $"{key}.md").GetProperty("success").GetBoolean());
        var broken = items.Single(i => i.GetProperty("fileName").GetString() == "broken.md");
        Assert.False(broken.GetProperty("success").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(broken.GetProperty("error").GetString()));

        using var after = await tenant.Client.GetAsync($"/api/admin/skills/{key}", ct);
        using var body = JsonDocument.Parse(await after.Content.ReadAsStringAsync(ct));
        Assert.Equal(2, body.RootElement.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task AgentSkillBindingsRoundTripAndAnUnknownSkillIsRejected()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;
        using var enableProvider = await tenant.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, ct);
        Assert.Equal(HttpStatusCode.OK, enableProvider.StatusCode);
        var key = $"bound-{Guid.NewGuid():N}";
        using var skill = await tenant.Client.PostAsJsonAsync("/api/admin/skills", Skill(key), ct);
        Assert.Equal(HttpStatusCode.Created, skill.StatusCode);

        object Agent(string name, object? bindings) => new
        {
            name, description = "binding journey", systemPrompt = "You are a test agent.",
            chatClientName = "openrouter", modelId = "openai/gpt-4o-mini", isEnabled = true,
            toolNames = Array.Empty<string>(), knowledgeBases = Array.Empty<string>(), skillBindings = bindings
        };

        var name = $"bound-agent-{Guid.NewGuid():N}";
        using var bad = await tenant.Client.PostAsJsonAsync("/api/admin/agents",
            Agent(name, new[] { new { skillKey = "does-not-exist", isEnabled = true } }), ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        using var ok = await tenant.Client.PostAsJsonAsync("/api/admin/agents",
            Agent(name, new[] { new { skillKey = key.ToUpperInvariant(), isEnabled = false } }), ct);
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        using var created = JsonDocument.Parse(await ok.Content.ReadAsStringAsync(ct));
        var id = created.RootElement.GetProperty("id").GetGuid();
        var binding = Assert.Single(created.RootElement.GetProperty("skillBindings").EnumerateArray());
        Assert.Equal(key, binding.GetProperty("skillKey").GetString());
        Assert.False(binding.GetProperty("isEnabled").GetBoolean());

        // Editing without skillBindings keeps the existing ones; sending an empty list clears them.
        using var kept = await tenant.Client.PutAsJsonAsync($"/api/admin/agents/{id}", Agent(name, null), ct);
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        using (var keptBody = JsonDocument.Parse(await kept.Content.ReadAsStringAsync(ct)))
            Assert.Single(keptBody.RootElement.GetProperty("skillBindings").EnumerateArray());

        using var cleared = await tenant.Client.PutAsJsonAsync($"/api/admin/agents/{id}", Agent(name, Array.Empty<object>()), ct);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using var clearedBody = JsonDocument.Parse(await cleared.Content.ReadAsStringAsync(ct));
        Assert.Empty(clearedBody.RootElement.GetProperty("skillBindings").EnumerateArray());
    }
}
