using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Storage.Infrastructure;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class RunSessionMediaOutputTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Run_SeesLiveMediaProducedInItsSession_AndNothingElse()
    {
        var runs = new InMemoryRunStore();
        var media = new InMemoryUserMediaRecordStore();
        var references = new RunStoreMediaReferences(runs, media);
        var now = DateTimeOffset.UtcNow;
        var run = new AgentRun(
            AgentRunId.Create(), AgentId.Create(), AgentVersionId.Create(), AgentRunState.Completed, "animate it", "tenant-a", now.AddMinutes(-1))
        {
            UserId = "user-1",
            SessionId = "session-1"
        };
        await runs.CreateAsync(run, Ct);

        await media.InsertAsync(Record("produced", now), Ct);
        await media.InsertAsync(Record("upload", now) with { Source = "chat-upload" }, Ct);
        await media.InsertAsync(Record("other-session", now) with { SessionId = "session-2" }, Ct);
        await media.InsertAsync(Record("other-user", now) with { OwnerUserId = "user-2" }, Ct);
        await media.InsertAsync(Record("other-tenant", now) with { TenantId = "tenant-b" }, Ct);
        await media.InsertAsync(Record("expired", now) with { ExpiresAt = now.AddMinutes(-1) }, Ct);
        await media.InsertAsync(Record("deleted", now) with { State = UserMediaState.Deleted }, Ct);

        var list = await references.ListAsync("tenant-a", run.Id, Ct);

        Assert.Equal("produced", Assert.Single(list).MediaId);
        Assert.NotNull(await references.FindAsync("tenant-a", run.Id, "produced", Ct));
    }

    private static UserMediaRecord Record(string mediaId, DateTimeOffset now) => new(
        mediaId, "tenant-a", "user-1", "key/" + mediaId, "image/png", 10, "hash", "image-tool",
        now, now.AddDays(1), UserMediaState.Available, "session-1");
}
