#pragma warning disable xUnit1051 // in-memory stores, nothing to cancel
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity;

public sealed class SecurityAuditActorNameTests
{
    private static SecurityAuditEntry Entry(string? userId)
        => new(Guid.NewGuid(), "t1", userId, "", SecurityAuditAction.UserDeleted, "", DateTimeOffset.UtcNow);

    [Fact]
    public async Task Record_KeepsTheName_AndErasureForgetsOnlyThatPerson()
    {
        var users = new InMemoryUserAccessStore();
        foreach (var (id, name) in new[] { ("u1", "Ana"), ("u2", "Bia") })
        {
            var profile = new UserAccessProfile(id, "t1", $"{id}@example.test", name, [], [], true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            await users.UpsertAsync(new UserAccessAccount(profile, "h", "s", 1));
        }

        var store = new InMemorySecurityAuditStore(users);
        await store.RecordAsync(Entry("u1"));
        await store.RecordAsync(Entry("u2"));
        await store.RecordAsync(Entry("system"));

        var before = await store.ListAsync("t1", null, 10);
        Assert.Equal("Ana", before.Single(entry => entry.UserId == "u1").ActorName);
        Assert.Null(before.Single(entry => entry.UserId == "system").ActorName);

        Assert.Equal(1, await store.ForgetActorNameAsync("t1", "u1"));

        var after = await store.ListAsync("t1", null, 10);
        Assert.Equal(3, after.Count);
        Assert.Null(after.Single(entry => entry.UserId == "u1").ActorName);
        Assert.Equal("Bia", after.Single(entry => entry.UserId == "u2").ActorName);
    }
}
