using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class MemoryRevisionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SaveMemoryCommand Command(string content, int importance = 3, params string[] tags)
        => new(content, "session-1", "run-1", "project", importance, "Useful later") { Tags = tags };

    private static CompositeMemoryService Service(InMemoryMemoryAuditStore? audit = null)
        => new([new InMemoryFullTextMemoryBackend()], auditStore: audit ?? new InMemoryMemoryAuditStore());

    [Fact]
    public async Task Update_KeepsTheCreationDate_AndDatesTheChange()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = Service(audit);
        var saved = await service.SaveAsync("t", "u", Command("The server is heron-one"), cancellationToken: Ct);

        var updated = await service.UpdateAsync("t", "u", saved.Id, new UpdateMemoryCommand("The server is heron-two"), cancellationToken: Ct);

        Assert.Equal(saved.CreatedAt, updated!.CreatedAt);
        Assert.NotNull(updated.UpdatedAt);
        Assert.Equal(saved.CreatedAt, Assert.Single(await service.ListByUserAsync("t", "u", cancellationToken: Ct)).Timestamp);
        Assert.Empty(await audit.GetDeletedMemoryIdsAsync("t", [saved.Id], Ct));
        Assert.Null((await audit.GetWriteEntryAsync("t", saved.Id, Ct))!.DeletedAt);
    }

    [Fact]
    public async Task SavingTheSameFactAgain_KeepsTheHigherImportanceAndAllTags()
    {
        var service = Service();
        var first = await service.SaveAsync("t", "u", Command("Prefers metric units", 4, "units"), cancellationToken: Ct);

        var second = await service.SaveAsync("t", "u", Command("prefers  metric units", 2, "style"), cancellationToken: Ct);

        Assert.False(first.AlreadyExisted);
        Assert.True(second.AlreadyExisted);
        Assert.Equal(first.Id, second.Id);
        var stored = await service.GetAsync("t", "u", first.Id, Ct);
        Assert.Equal(4, stored!.Importance);
        Assert.Equal(["units", "style"], stored.Tags);
        Assert.Equal(first.CreatedAt, stored.CreatedAt);
    }

    [Theory]
    [InlineData("other-tenant", "u")]
    [InlineData("t", "other-user")]
    public async Task AnotherOwner_CannotReadSearchChangeOrDelete(string tenant, string user)
    {
        var service = Service();
        var saved = await service.SaveAsync("t", "u", Command("The vault code name is heron", 1), cancellationToken: Ct);

        Assert.Null(await service.GetAsync(tenant, user, saved.Id, Ct));
        Assert.Empty(await service.SearchAsync(tenant, user, "vault heron", cancellationToken: Ct));
        Assert.Null(await service.UpdateAsync(tenant, user, saved.Id, new UpdateMemoryCommand("changed"), cancellationToken: Ct));
        await service.DeleteAsync(tenant, user, saved.Id, Ct);
        var theirs = await service.SaveAsync(tenant, user, Command("The vault code name is heron", 5), cancellationToken: Ct);

        Assert.NotEqual(saved.Id, theirs.Id);
        Assert.False(theirs.AlreadyExisted);
        var mine = await service.GetAsync("t", "u", saved.Id, Ct);
        Assert.Equal(("The vault code name is heron", 1), (mine!.Content, mine.Importance));
    }

    [Fact]
    public async Task Search_PutsTheMoreImportantMemoryFirst_AmongEquallyRelevantOnes()
    {
        var service = Service();
        await service.SaveAsync("t", "u", Command("coffee without sugar", 5), cancellationToken: Ct);
        await service.SaveAsync("t", "u", Command("coffee with oat milk", 1), cancellationToken: Ct);

        var found = await service.SearchAsync("t", "u", "coffee", cancellationToken: Ct);

        Assert.Equal("coffee without sugar", found[0].Content);
    }

    [Fact]
    public async Task AutoInjection_FollowsTheTenantDefault_UnlessTheAgentSetsItsOwn()
    {
        var policies = new InMemoryMemoryRankingPolicyStore();
        var agent = AgentId.Create();
        Assert.False((await policies.GetAsync("t", agent, Ct)).AutoInjectIntoContext);

        await policies.UpsertAsync(MemoryRankingPolicy.CreateDefault("t") with { AutoInjectIntoContext = true }, Ct);
        Assert.True((await policies.GetAsync("t", agent, Ct)).AutoInjectIntoContext);

        await policies.UpsertAsync(MemoryRankingPolicy.CreateDefault("t") with { AgentId = agent, AutoInjectIntoContext = false }, Ct);
        Assert.False((await policies.GetAsync("t", agent, Ct)).AutoInjectIntoContext);
        Assert.True((await policies.GetAsync("t", AgentId.Create(), Ct)).AutoInjectIntoContext);
    }

    [Fact]
    public async Task SaveMemory_PointsAtAnOlderValueOfTheSameFact()
    {
        var tools = new MemoryTools(Service());
        var first = await SaveAsync(tools, "call-1", "The deployment server is heron-one");

        var second = await SaveAsync(tools, "call-2", "The deployment server is heron-two");
        var unrelated = await SaveAsync(tools, "call-3", "Lunch is usually at noon");

        var conflict = Assert.Single(second.GetProperty("possibleConflicts").EnumerateArray());
        Assert.Equal(first.GetProperty("memoryId").GetString(), conflict.GetProperty("memoryId").GetString());
        Assert.False(unrelated.TryGetProperty("possibleConflicts", out var none) && none.ValueKind == JsonValueKind.Array);
    }

    private static async Task<JsonElement> SaveAsync(MemoryTools tools, string callId, string content)
    {
        var context = new ToolInvocationContext(callId, "save_memory", "{}", AgentRunId.Create(), "t")
        {
            UserId = "u",
            SessionId = "session-1"
        };
        var json = await tools.SaveMemory(context, content, "Useful later", "project", cancellationToken: Ct);
        return JsonDocument.Parse(json).RootElement.Clone();
    }
}
