using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class MemoryUpdateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SaveMemoryCommand Command(string content)
        => new(content, "session-1", "run-1", "preference", 4, "Useful later");

    [Fact]
    public async Task Update_KeepsTheId_ReplacesTheText_AndAuditsItWithoutTheOldText()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()], auditStore: audit);
        var saved = await service.SaveAsync("t", "u", Command("The user's bank is Alpha"), cancellationToken: Ct);

        var updated = await service.UpdateAsync("t", "u", saved.Id, new UpdateMemoryCommand("The user's bank is Beta"), cancellationToken: Ct);

        Assert.Equal(saved.Id, updated?.Id);
        var found = Assert.Single(await service.SearchAsync("t", "u", "bank", cancellationToken: Ct));
        Assert.Equal("The user's bank is Beta", found.Content);
        Assert.Equal("preference", found.Category);
        var listed = Assert.Single(await service.ListByUserAsync("t", "u", cancellationToken: Ct));
        Assert.Equal("The user's bank is Beta", listed.Detail);
        var trail = await audit.ListAsync("t", "u", 50, Ct);
        Assert.Contains(trail, entry => entry.Action == MemoryAuditAction.Update && entry.MemoryId == saved.Id);
        Assert.DoesNotContain(trail, entry => entry.Action != MemoryAuditAction.Search && entry.Detail.Contains("Alpha"));
        Assert.Empty(await audit.GetDeletedMemoryIdsAsync("t", [saved.Id], Ct));
    }

    [Fact]
    public async Task Update_OfAnotherUsersMemory_ChangesNothing()
    {
        var service = new CompositeMemoryService(
            [new InMemoryFullTextMemoryBackend()], auditStore: new InMemoryMemoryAuditStore());
        var saved = await service.SaveAsync("t", "owner", Command("likes tea"), cancellationToken: Ct);

        var updated = await service.UpdateAsync("t", "intruder", saved.Id, new UpdateMemoryCommand("likes coffee"), cancellationToken: Ct);

        Assert.Null(updated);
        Assert.Equal("likes tea", (await service.GetAsync("t", "owner", saved.Id, Ct))?.Content);
    }
}
