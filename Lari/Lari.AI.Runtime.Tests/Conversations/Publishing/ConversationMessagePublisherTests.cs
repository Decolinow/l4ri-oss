using System.Text.Json;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Publishing;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.Publishing;

public sealed class ConversationMessagePublisherTests
{
    private const string Tenant = "tenant-a";
    private const string Owner = "user-1";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Expires = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    private readonly InMemoryChatStore _store = new();
    private readonly RecordingSink _sink = new();
    private readonly ManualClock _clock = new();
    private readonly SessionProgressTracker _tracker;
    private readonly ConversationMessagePublisher _publisher;

    public ConversationMessagePublisherTests()
    {
        _tracker = new SessionProgressTracker(_clock);
        _publisher = new ConversationMessagePublisher(_store, _store, _tracker, [_sink], _clock);
    }

    private async Task<Guid> SessionAsync(string tenant = Tenant, string? user = Owner)
    {
        var session = new ChatSession(Guid.NewGuid(), tenant, _clock.GetUtcNow(), user!);
        await _store.UpsertAsync(session, Ct);
        return session.Id;
    }

    private static MediaPart Video(string id = "m1") => new(id, MediaPartKind.Video, "video/mp4", 1_234, Expires)
    {
        FileName = "clip.mp4",
        Width = 720,
        Height = 1280,
        DurationSeconds = 12.5,
        PosterMediaId = "poster-1",
        CaptionsMediaId = "captions-1",
        CaptionsLanguage = "pt-BR"
    };

    [Fact]
    public async Task Append_StoresAnAssistantMessageWithTheMediaPartsAndRaisesOneEvent()
    {
        var sessionId = await SessionAsync();

        var result = await _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "Your video is ready.", [Video()], "job-1", Ct);

        Assert.Equal(ConversationAppendStatus.Appended, result.Status);
        Assert.True(result.Sequence > 0);
        var stored = Assert.Single(await _store.GetHistoryAsync(sessionId, Tenant, 50, Ct));
        Assert.Equal(result.MessageId, stored.Id);
        Assert.Equal(Microsoft.Extensions.AI.ChatRole.Assistant, stored.Role);
        Assert.Null(stored.RunId);
        Assert.Equal("Your video is ready.", stored.Content);
        Assert.Equal("job-1", stored.Metadata[ChatMessageKinds.CorrelationIdKey]);
        Assert.Equal(ChatMessageKinds.Published, stored.Metadata[ChatMessageKinds.MetadataKey]);
        var evt = Assert.Single(_sink.Events);
        Assert.Equal(SessionEventTypes.MessageAppended, evt.Type);
        Assert.Equal(sessionId, evt.SessionId);
        Assert.Equal(stored.Id, evt.Message!.Id);
        Assert.Equal(result.Sequence, evt.Message.Sequence);
    }

    [Fact]
    public async Task Append_WritesThePartsWithTheExactNamesOfTheWebClientType()
    {
        var sessionId = await SessionAsync();
        await _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "", [Video()], "job-1", Ct);

        var stored = Assert.Single(await _store.GetHistoryAsync(sessionId, Tenant, 50, Ct));
        using var document = JsonDocument.Parse(stored.Metadata[ChatMessageKinds.MediaPartsKey]);
        var part = Assert.Single(document.RootElement.EnumerateArray().ToArray());
        var names = part.EnumerateObject().Select(property => property.Name).Order().ToArray();
        Assert.Equal(
            ["captionsLanguage", "captionsMediaId", "contentType", "durationSeconds", "expiresAt", "fileName", "height", "kind", "mediaId", "posterMediaId", "sizeBytes", "state", "width"],
            names);
        Assert.Equal("video", part.GetProperty("kind").GetString());
        Assert.Equal("available", part.GetProperty("state").GetString());
        Assert.Equal(1_234, part.GetProperty("sizeBytes").GetInt64());
        // The web client rejects a part whose expiresAt is not a date.
        Assert.True(DateTimeOffset.TryParse(part.GetProperty("expiresAt").GetString(), out var parsed));
        Assert.Equal(Expires, parsed);
        Assert.Equal(Video(), MediaPart.Parse(stored.Metadata[ChatMessageKinds.MediaPartsKey]).Single());
    }

    [Fact]
    public async Task Append_OmitsTheOptionalFieldsThatAreNotSet()
    {
        var sessionId = await SessionAsync();
        var minimal = new MediaPart("m2", MediaPartKind.Image, "image/png", 10, Expires, MediaPartState.Expired);
        await _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "x", [minimal], "job-2", Ct);

        var stored = Assert.Single(await _store.GetHistoryAsync(sessionId, Tenant, 50, Ct));
        using var document = JsonDocument.Parse(stored.Metadata[ChatMessageKinds.MediaPartsKey]);
        var part = document.RootElement[0];
        Assert.False(part.TryGetProperty("fileName", out _));
        Assert.False(part.TryGetProperty("posterMediaId", out _));
        Assert.False(part.TryGetProperty("captionsMediaId", out _));
        Assert.Equal("expired", part.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Append_TheSameCorrelationIdTwice_StoresOnceRaisesOneEventAndReturnsTheSameMessage()
    {
        var sessionId = await SessionAsync();

        var first = await _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "done", [Video()], "job-1", Ct);
        var second = await _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "done (retry)", [Video("other")], "job-1", Ct);

        Assert.Equal(ConversationAppendStatus.Appended, first.Status);
        Assert.Equal(ConversationAppendStatus.AlreadyAppended, second.Status);
        Assert.Equal(first.MessageId, second.MessageId);
        Assert.Equal(first.Sequence, second.Sequence);
        var stored = Assert.Single(await _store.GetHistoryAsync(sessionId, Tenant, 50, Ct));
        Assert.Equal("done", stored.Content);
        Assert.Single(_sink.Events);
    }

    [Fact]
    public async Task Append_ConcurrentCallsWithOneCorrelationId_StoreOnceAndRaiseOneEvent()
    {
        var sessionId = await SessionAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "done", [Video()], "job-1", Ct)));

        Assert.Equal(1, results.Count(result => result.Status == ConversationAppendStatus.Appended));
        Assert.Equal(11, results.Count(result => result.Status == ConversationAppendStatus.AlreadyAppended));
        Assert.Single(await _store.GetHistoryAsync(sessionId, Tenant, 50, Ct));
        Assert.Single(_sink.Events);
    }

    [Fact]
    public async Task Append_TheSameCorrelationIdInAnotherSession_IsAnotherMessage()
    {
        var one = await SessionAsync();
        var two = await SessionAsync();

        var first = await _publisher.AppendAssistantMessageAsync(Tenant, Owner, one, "a", null, "job-1", Ct);
        var second = await _publisher.AppendAssistantMessageAsync(Tenant, Owner, two, "a", null, "job-1", Ct);

        Assert.Equal(ConversationAppendStatus.Appended, second.Status);
        Assert.NotEqual(first.MessageId, second.MessageId);
    }

    [Fact]
    public async Task Append_ToASessionOfAnotherUserTenantOrNobody_AnswersNotFoundWithoutStoringOrRaising()
    {
        var sessionId = await SessionAsync();

        var otherUser = await _publisher.AppendAssistantMessageAsync(Tenant, "user-2", sessionId, "x", null, "job-1", Ct);
        var otherTenant = await _publisher.AppendAssistantMessageAsync("tenant-b", Owner, sessionId, "x", null, "job-1", Ct);
        var unknown = await _publisher.AppendAssistantMessageAsync(Tenant, Owner, Guid.NewGuid(), "x", null, "job-1", Ct);

        Assert.All([otherUser, otherTenant, unknown], result =>
        {
            Assert.Equal(ConversationAppendStatus.SessionNotFound, result.Status);
            Assert.Null(result.MessageId);
        });
        Assert.Empty(await _store.GetHistoryAsync(sessionId, Tenant, 50, Ct));
        Assert.Empty(_sink.Events);
    }

    [Fact]
    public async Task Append_ToASessionWithoutAnOwner_IsOpenToTheTenantLikeTheHistoryRoute()
    {
        var sessionId = await SessionAsync(user: "");

        var result = await _publisher.AppendAssistantMessageAsync(Tenant, "anyone", sessionId, "x", null, "job-1", Ct);

        Assert.Equal(ConversationAppendStatus.Appended, result.Status);
    }

    [Fact]
    public async Task Append_AMediaOnlyMessageIsAllowedButAnEmptyOneIsNot()
    {
        var sessionId = await SessionAsync();

        var mediaOnly = await _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "", [Video()], "job-1", Ct);
        Assert.Equal(ConversationAppendStatus.Appended, mediaOnly.Status);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "  ", null, "job-2", Ct));
    }

    [Fact]
    public async Task Append_RejectsInvalidArgumentsBeforeTouchingTheStore()
    {
        var sessionId = await SessionAsync();
        var tooMany = Enumerable.Range(0, IConversationMessagePublisher.MaxMediaParts + 1).Select(i => Video($"m{i}")).ToArray();

        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "x", null, " ", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.AppendAssistantMessageAsync(Tenant, "", sessionId, "x", null, "j", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.AppendAssistantMessageAsync(Tenant, Owner, Guid.Empty, "x", null, "j", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "x", null, new string('j', 129), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, new string('x', 8_001), null, "j", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "x", tooMany, "j", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.AppendAssistantMessageAsync(
            Tenant, Owner, sessionId, "x", [Video() with { MediaId = " " }], "j", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.AppendAssistantMessageAsync(
            Tenant, Owner, sessionId, "x", [Video() with { ExpiresAt = default }], "j", Ct));
        Assert.Empty(await _store.GetHistoryAsync(sessionId, Tenant, 50, Ct));
    }

    [Fact]
    public async Task Append_AFailingSinkDoesNotFailTheCallAndTheMessageIsStored()
    {
        var sessionId = await SessionAsync();
        var publisher = new ConversationMessagePublisher(_store, _store, _tracker, [new ThrowingSink(), _sink], _clock);

        var result = await publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "done", null, "job-1", Ct);

        Assert.Equal(ConversationAppendStatus.Appended, result.Status);
        Assert.Single(await _store.GetHistoryAsync(sessionId, Tenant, 50, Ct));
        Assert.Single(_sink.Events);
    }

    [Fact]
    public async Task Append_WithoutAnySink_StillStoresTheMessage()
    {
        var sessionId = await SessionAsync();
        var publisher = new ConversationMessagePublisher(_store, _store, _tracker, null, _clock);

        Assert.Equal(ConversationAppendStatus.Appended, (await publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "x", null, "j", Ct)).Status);
    }

    [Fact]
    public async Task Append_DropsTheProgressOfTheJobItDelivers()
    {
        var sessionId = await SessionAsync();
        await _publisher.PublishProgressAsync(Tenant, Owner, sessionId, new MediaJobProgress("job-1", "compose", 80), Ct);
        await _publisher.PublishProgressAsync(Tenant, Owner, sessionId, new MediaJobProgress("job-2", "voice", 10), Ct);

        await _publisher.AppendAssistantMessageAsync(Tenant, Owner, sessionId, "done", null, "job-1", Ct);

        Assert.Equal(["job-2"], _tracker.Snapshot(Tenant, sessionId).Select(update => update.Progress.JobId));
    }

    [Fact]
    public async Task Progress_IsDeliveredInTheOrderPublishedWithIncreasingRevisions()
    {
        var sessionId = await SessionAsync();
        string[] stages = ["queued", "voice", "lipsync", "compose", "publish"];

        for (var index = 0; index < stages.Length; index++)
        {
            var result = await _publisher.PublishProgressAsync(
                Tenant, Owner, sessionId, new MediaJobProgress("job-1", stages[index], index * 25, $"step {index}"), Ct);
            Assert.Equal(ConversationProgressStatus.Published, result.Status);
        }

        var delivered = _sink.Events.Select(evt => evt.Progress!).ToArray();
        Assert.Equal(stages, delivered.Select(update => update.Progress.Stage));
        Assert.All(_sink.Events, evt => Assert.Equal(SessionEventTypes.MediaJobProgress, evt.Type));
        for (var index = 1; index < delivered.Length; index++)
        {
            Assert.True(delivered[index].Revision > delivered[index - 1].Revision);
        }

        var latest = Assert.Single(_tracker.Snapshot(Tenant, sessionId));
        Assert.Equal("publish", latest.Progress.Stage);
        Assert.Equal(delivered[^1].Revision, latest.Revision);
    }

    [Fact]
    public async Task Progress_ForASessionThatIsNotTheCallers_AnswersNotFoundAndRecordsNothing()
    {
        var sessionId = await SessionAsync();

        var result = await _publisher.PublishProgressAsync(Tenant, "user-2", sessionId, new MediaJobProgress("job-1", "voice"), Ct);

        Assert.Equal(ConversationProgressStatus.SessionNotFound, result.Status);
        Assert.Empty(_sink.Events);
        Assert.Empty(_tracker.Snapshot(Tenant, sessionId));
    }

    [Fact]
    public async Task Progress_RejectsInvalidReports()
    {
        var sessionId = await SessionAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.PublishProgressAsync(Tenant, Owner, sessionId, new MediaJobProgress(" ", "voice"), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.PublishProgressAsync(Tenant, Owner, sessionId, new MediaJobProgress("j", ""), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.PublishProgressAsync(Tenant, Owner, sessionId, new MediaJobProgress("j", "s", 101), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.PublishProgressAsync(Tenant, Owner, sessionId, new MediaJobProgress("j", "s", -1), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.PublishProgressAsync(Tenant, Owner, sessionId, new MediaJobProgress("j", "s", null, null, "done"), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _publisher.PublishProgressAsync(Tenant, Owner, sessionId, new MediaJobProgress("j", "s", null, new string('m', 501)), Ct));
        Assert.Empty(_sink.Events);
    }

    [Fact]
    public void MessageIdFor_IsStableAndDependsOnBothInputs()
    {
        var session = Guid.NewGuid();
        Assert.Equal(ConversationMessagePublisher.MessageIdFor(session, "a"), ConversationMessagePublisher.MessageIdFor(session, "a"));
        Assert.NotEqual(ConversationMessagePublisher.MessageIdFor(session, "a"), ConversationMessagePublisher.MessageIdFor(session, "b"));
        Assert.NotEqual(ConversationMessagePublisher.MessageIdFor(session, "a"), ConversationMessagePublisher.MessageIdFor(Guid.NewGuid(), "a"));
    }

    [Fact]
    public void MediaPartParse_ToleratesBadJson()
    {
        Assert.Empty(MediaPart.Parse(null));
        Assert.Empty(MediaPart.Parse(""));
        Assert.Empty(MediaPart.Parse("not json"));
        Assert.Empty(MediaPart.Parse("{\"mediaId\":\"x\"}"));
        Assert.Empty(MediaPart.Parse("[{\"mediaId\":\"\",\"kind\":\"image\",\"contentType\":\"image/png\",\"sizeBytes\":1,\"expiresAt\":\"2026-12-19T10:00:00Z\",\"state\":\"available\"}]"));
    }
}
