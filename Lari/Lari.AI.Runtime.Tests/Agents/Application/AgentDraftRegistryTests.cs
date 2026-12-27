using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class AgentDraftRegistryTests
{
    [Fact]
    public async Task ADraftResolvesOnlyForItsTenantAndNeverAsTheSavedAgent()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = new InMemoryAgentRegistry();
        var drafts = new AgentDraftStore();
        var registry = new AgentOverlayRegistry(inner, new InMemoryAgentOverrideStore(), drafts);
        var saved = AgentDefinitions.CreateDefault("Shared", "Host agent", systemPrompt: "Saved.");
        inner.Register(saved);
        var draft = saved with { VersionId = AgentDraftVersions.Create(), SystemPrompt = "Draft." };
        drafts.Add("t1", "u1", draft);

        Assert.Equal("Draft.", (await registry.GetAsync(saved.Id, "t1", draft.VersionId, ct))!.SystemPrompt);
        Assert.Equal("Saved.", (await registry.GetAsync(saved.Id, "t1", cancellationToken: ct))!.SystemPrompt);
        Assert.Null(await registry.GetAsync(saved.Id, "t2", draft.VersionId, ct));
        Assert.Null(await registry.GetAsync(saved.Id, "t1", AgentDraftVersions.Create(), ct));
        Assert.True(drafts.IsOwner("t1", draft.VersionId, "u1"));
        Assert.False(drafts.IsOwner("t1", draft.VersionId, "u2"));
        Assert.Null(AgentDraftVersions.PinOf(saved.VersionId));
    }

    [Fact]
    public void TestingManyDraftsDropsOnlyThatPersonsOldest()
    {
        var drafts = new AgentDraftStore();
        var saved = AgentDefinitions.CreateDefault("Shared", "Host agent");
        AgentDefinition Add(string tenant, string user)
        {
            var draft = saved with { VersionId = AgentDraftVersions.Create() };
            drafts.Add(tenant, user, draft);
            return draft;
        }

        var other = Add("t2", "u1");
        var colleague = Add("t1", "u2");
        var own = Enumerable.Range(0, AgentDraftStore.MaxDraftsPerUser + 5).Select(_ => Add("t1", "u1")).ToList();

        Assert.Equal(AgentDraftStore.MaxDraftsPerUser, own.Count(draft => drafts.Get("t1", draft.VersionId) is not null));
        Assert.NotNull(drafts.Get("t1", own[^1].VersionId));
        Assert.NotNull(drafts.Get("t1", colleague.VersionId));
        Assert.NotNull(drafts.Get("t2", other.VersionId));
    }
}
