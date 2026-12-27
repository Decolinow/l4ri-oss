using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class RunStoreMediaReferencesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FollowUpTurn_AndItsDelegatedChild_ResolveEarlierSessionMediaForSameOwner()
    {
        var store = new InMemoryRunStore();
        var references = new RunStoreMediaReferences(store);
        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var photo = new MediaReference("media-turn-1", "image", "image/png", 1024, 640, 480, t0.AddDays(7));

        var turn1 = NewRun("tenant-a", "user-1", "session-1", t0, [photo]);
        var turn2 = NewRun("tenant-a", "user-1", "session-1", t0.AddMinutes(1), []);
        var childOfTurn2 = NewRun("tenant-a", "user-1", null, t0.AddMinutes(1).AddSeconds(5), [], rootRunId: turn2.Id, parentRunId: turn2.Id);

        await store.CreateAsync(turn1, Ct);
        await store.CreateAsync(turn2, Ct);
        await store.CreateAsync(childOfTurn2, Ct);

        var fromTurn2 = await references.FindAsync("tenant-a", turn2.Id, photo.MediaId, Ct);
        var fromChild = await references.FindAsync("tenant-a", childOfTurn2.Id, photo.MediaId, Ct);

        Assert.NotNull(fromTurn2);
        Assert.Equal(photo.MediaId, fromTurn2.MediaId);
        Assert.NotNull(fromChild);
        Assert.Equal(photo.MediaId, fromChild.MediaId);
    }

    [Fact]
    public async Task FollowUpTurn_DoesNotLeakMediaAcrossUsersSessionsOrTenants()
    {
        var store = new InMemoryRunStore();
        var references = new RunStoreMediaReferences(store);
        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var otherUserPhoto = new MediaReference("media-other-user", "image", "image/png", 512, 512, 512, t0.AddDays(7));
        var otherSessionPhoto = new MediaReference("media-other-session", "image", "image/png", 512, 512, 512, t0.AddDays(7));
        var otherTenantPhoto = new MediaReference("media-other-tenant", "image", "image/png", 512, 512, 512, t0.AddDays(7));

        await store.CreateAsync(NewRun("tenant-a", "user-2", "session-1", t0, [otherUserPhoto]), Ct);
        await store.CreateAsync(NewRun("tenant-a", "user-1", "session-2", t0, [otherSessionPhoto]), Ct);
        await store.CreateAsync(NewRun("tenant-b", "user-1", "session-1", t0, [otherTenantPhoto]), Ct);

        var current = NewRun("tenant-a", "user-1", "session-1", t0.AddMinutes(1), []);
        await store.CreateAsync(current, Ct);

        Assert.Empty(await references.ListAsync("tenant-a", current.Id, Ct));
        Assert.Null(await references.FindAsync("tenant-a", current.Id, otherUserPhoto.MediaId, Ct));
        Assert.Null(await references.FindAsync("tenant-a", current.Id, otherSessionPhoto.MediaId, Ct));
        Assert.Null(await references.FindAsync("tenant-a", current.Id, otherTenantPhoto.MediaId, Ct));
    }

    [Fact]
    public async Task ListAsync_DeduplicatesMediaIdsKeepingCurrentTurnFirst()
    {
        var store = new InMemoryRunStore();
        var references = new RunStoreMediaReferences(store);
        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var first = new MediaReference("media-1", "image", "image/png", 100, 512, 512, t0.AddDays(7));
        var refreshed = new MediaReference("media-1", "image", "image/png", 200, 512, 512, t0.AddDays(7));
        var second = new MediaReference("media-2", "image", "image/jpeg", 300, 800, 600, t0.AddDays(7));

        await store.CreateAsync(NewRun("tenant-a", "user-1", "session-1", t0, [first, second]), Ct);
        var turn2 = NewRun("tenant-a", "user-1", "session-1", t0.AddMinutes(1), [refreshed]);
        await store.CreateAsync(turn2, Ct);

        var list = await references.ListAsync("tenant-a", turn2.Id, Ct);

        Assert.Equal(2, list.Count);
        Assert.Equal("media-1", list[0].MediaId);
        Assert.Equal(200, list[0].SizeBytes);
        Assert.Equal("media-2", list[1].MediaId);
    }

    private static AgentRun NewRun(
        string tenantId,
        string userId,
        string? sessionId,
        DateTimeOffset createdAt,
        IReadOnlyList<MediaReference> mediaReferences,
        AgentRunId? rootRunId = null,
        AgentRunId? parentRunId = null) => new(
            AgentRunId.Create(),
            AgentId.Create(),
            AgentVersionId.Create(),
            AgentRunState.Completed,
            "hello",
            tenantId,
            createdAt)
        {
            UserId = userId,
            SessionId = sessionId,
            MediaReferences = mediaReferences,
            RootRunId = rootRunId,
            ParentRunId = parentRunId
        };
}
