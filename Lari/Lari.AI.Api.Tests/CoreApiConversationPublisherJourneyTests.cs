using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>A host module publishes a result into a conversation, and the history route shows it (with the cursor the client polls with).</summary>
public sealed class CoreApiConversationPublisherJourneyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MediaPart Video() => new("media-1", MediaPartKind.Video, "video/mp4", 2_048, DateTimeOffset.UtcNow.AddDays(7))
    {
        FileName = "clip.mp4",
        PosterMediaId = "poster-1",
        DurationSeconds = 9.5
    };

    private static async Task<(Guid Id, string UserId)> CreateSessionAsync(CoreApiTestTenant tenant)
    {
        using var response = await tenant.Client.PostAsJsonAsync("/api/lari/sessions", new { title = "Publishing" }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (body.GetProperty("id").GetGuid(), body.GetProperty("userId").GetString()!);
    }

    [Fact]
    public async Task ThePublisherAndTheSessionChannelAreRegisteredByTheHost()
    {
        await using var factory = new CoreApiFactory();

        Assert.NotNull(factory.Services.GetService<IConversationMessagePublisher>());
        Assert.Contains(factory.Services.GetServices<ISessionEventSink>(), sink => sink.GetType().Name == "HubSessionEventSink");
    }

    [Fact]
    public async Task APublishedMessage_AppearsInTheHistoryWithTheMediaPartsTheSequenceAndTheCorrelationId()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, userId) = await CreateSessionAsync(tenant);
        var publisher = factory.Services.GetRequiredService<IConversationMessagePublisher>();

        var result = await publisher.AppendAssistantMessageAsync(tenant.TenantId, userId, sessionId, "", [Video()], "job-1", Ct);
        Assert.Equal(ConversationAppendStatus.Appended, result.Status);
        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", Ct);

        // A media-only assistant message is kept (it has no text).
        var item = Assert.Single(history.EnumerateArray().ToArray());
        Assert.Equal(result.MessageId, item.GetProperty("id").GetGuid());
        Assert.Equal("assistant", item.GetProperty("role").GetString());
        Assert.Equal(result.Sequence, item.GetProperty("sequence").GetInt64());
        Assert.Equal("job-1", item.GetProperty("correlationId").GetString());
        var part = item.GetProperty("mediaParts")[0];
        Assert.Equal("media-1", part.GetProperty("mediaId").GetString());
        Assert.Equal("video", part.GetProperty("kind").GetString());
        Assert.Equal("available", part.GetProperty("state").GetString());
        Assert.Equal("poster-1", part.GetProperty("posterMediaId").GetString());
        Assert.Equal(2_048, part.GetProperty("sizeBytes").GetInt64());
        // The internal metadata keys are not exposed.
        Assert.False(item.TryGetProperty("metadata", out _));
        Assert.DoesNotContain("lari.message_kind", item.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HistoryAfterTheCursor_ReturnsOnlyLaterMessagesAndTheSameMessageIsNeverReturnedTwice()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, userId) = await CreateSessionAsync(tenant);
        var publisher = factory.Services.GetRequiredService<IConversationMessagePublisher>();
        var first = await publisher.AppendAssistantMessageAsync(tenant.TenantId, userId, sessionId, "first", null, "job-1", Ct);

        var all = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history?after=0", Ct);
        Assert.Equal(["first"], all.EnumerateArray().Select(m => m.GetProperty("content").GetString()));
        var none = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history?after={first.Sequence}", Ct);
        Assert.Equal(0, none.GetArrayLength());

        await publisher.AppendAssistantMessageAsync(tenant.TenantId, userId, sessionId, "second", [Video()], "job-2", Ct);
        await publisher.AppendAssistantMessageAsync(tenant.TenantId, userId, sessionId, "second again", [Video()], "job-2", Ct);
        var later = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history?after={first.Sequence}", Ct);
        Assert.Equal(["second"], later.EnumerateArray().Select(m => m.GetProperty("content").GetString()));

        var limited = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history?after=0&limit=1", Ct);
        Assert.Equal(1, limited.GetArrayLength());
    }

    [Fact]
    public async Task HistoryWithABadCursorOrLimit_Answers400AndTheRouteStaysUnchangedWithoutThem()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, _) = await CreateSessionAsync(tenant);

        foreach (var query in new[] { "after=-1", "after=abc", "limit=0", "limit=201", "after=0&limit=0" })
        {
            using var response = await tenant.Client.GetAsync($"/api/lari/sessions/{sessionId}/history?{query}", Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        using var plain = await tenant.Client.GetAsync($"/api/lari/sessions/{sessionId}/history", Ct);
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
    }

    [Fact]
    public async Task HistoryAfterTheCursorOfSomeoneElsesSession_Answers404LikeTheWholeHistory()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var foreign = new ChatSession(Guid.NewGuid(), tenant.TenantId, DateTimeOffset.UtcNow, $"someone-{Guid.NewGuid():N}");
        await factory.Services.GetRequiredService<IChatSessionStore>().UpsertAsync(foreign, Ct);
        await factory.Services.GetRequiredService<IChatMessageStore>().AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), foreign.Id, ChatRole.Assistant, DateTimeOffset.UtcNow) { TenantId = tenant.TenantId, Content = "secret" }, Ct);

        using var polled = await tenant.Client.GetAsync($"/api/lari/sessions/{foreign.Id}/history?after=0", Ct);
        using var whole = await tenant.Client.GetAsync($"/api/lari/sessions/{foreign.Id}/history", Ct);

        Assert.Equal(HttpStatusCode.NotFound, polled.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, whole.StatusCode);
        Assert.DoesNotContain("secret", await polled.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePublisherRefusesAnotherUsersSessionAndStoresNothing()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, _) = await CreateSessionAsync(tenant);
        var publisher = factory.Services.GetRequiredService<IConversationMessagePublisher>();

        var result = await publisher.AppendAssistantMessageAsync(tenant.TenantId, "someone-else", sessionId, "x", null, "job-1", Ct);

        Assert.Equal(ConversationAppendStatus.SessionNotFound, result.Status);
        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", Ct);
        Assert.Equal(0, history.GetArrayLength());
    }

    [Fact]
    public async Task AMalformedMediaPartsValueIsLeftOutOfTheHistoryNotAnError()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, _) = await CreateSessionAsync(tenant);
        await factory.Services.GetRequiredService<IChatMessageStore>().AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Assistant, DateTimeOffset.UtcNow)
            {
                TenantId = tenant.TenantId,
                Content = "has a bad part",
                Metadata = new() { [ChatMessageKinds.MediaPartsKey] = "{ not json" }
            }, Ct);

        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", Ct);

        var item = Assert.Single(history.EnumerateArray().ToArray());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("mediaParts").ValueKind);
    }
}
