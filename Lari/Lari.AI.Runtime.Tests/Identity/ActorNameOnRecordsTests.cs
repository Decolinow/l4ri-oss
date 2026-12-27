#pragma warning disable xUnit1051 // in-memory stores, nothing to cancel
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity;

public sealed class ActorNameOnRecordsTests
{
    private static async Task<InMemoryUserAccessStore> UsersAsync()
    {
        var users = new InMemoryUserAccessStore();
        foreach (var (id, name) in new[] { ("u1", "Ana"), ("u2", "Bia") })
        {
            var profile = new UserAccessProfile(id, "t1", $"{id}@example.test", name, [], [], true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            await users.UpsertAsync(new UserAccessAccount(profile, "h", "s", 1));
        }

        return users;
    }

    [Fact]
    public async Task Run_KeepsTheName_UntilThePersonIsErased()
    {
        var store = new InMemoryRunStore(await UsersAsync());
        var run = new AgentRun(AgentRunId.Create(), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Created, "hi", "t1", DateTimeOffset.UtcNow) { UserId = "u1" };
        await store.CreateAsync(run);
        Assert.Equal("Ana", (await store.GetAsync(run.Id, "t1"))!.UserName);

        Assert.Equal(0, await store.ForgetActorNameAsync("other", "u1"));
        Assert.Equal(1, await store.ForgetActorNameAsync("t1", "u1"));
        Assert.Null((await store.GetAsync(run.Id, "t1"))!.UserName);
    }

    [Fact]
    public async Task BackgroundAction_KeepsBothNames_AndErasureForgetsOnlyThatPerson()
    {
        var store = new InMemoryBackgroundActionStore(await UsersAsync());
        var now = DateTimeOffset.UtcNow;
        var (created, _) = await store.CreateIfAbsentAsync(new BackgroundAction(
            "a1", "t1", "u1", Guid.NewGuid(), Guid.NewGuid(), "c1", "tool", ToolRisk.Write, BackgroundActionStatus.PendingApproval, now, now.AddHours(1), "k1"));
        Assert.Equal("Ana", created.UserName);

        var approved = await store.TryUpdateAsync(created.Approve("u2", null, now), created.Version);
        Assert.Equal("Bia", approved!.DecidedByName);

        Assert.Equal(1, await store.ForgetActorNameAsync("t1", "u1"));
        var after = await store.GetAsync("t1", "a1");
        Assert.Null(after!.UserName);
        Assert.Equal("Bia", after.DecidedByName);
    }
}
