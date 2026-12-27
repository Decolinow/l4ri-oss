using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Hubs;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Publishing;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Hubs;

/// <summary><c>SubscribeSession</c> and <c>UnsubscribeSession</c> on the run hub, and the relay that feeds the session group.</summary>
public sealed class SessionChannelHubTests
{
    private const string Tenant = "tenant-1";
    private const string User = "user-1";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class Fixture
    {
        public InMemoryChatStore Store { get; } = new();
        public SessionProgressTracker Progress { get; } = new();
        public Guid SessionId { get; } = Guid.NewGuid();
        public List<SessionEventWire> Sent { get; } = [];
        public List<string> Joined { get; } = [];
        public List<string> Left { get; } = [];
        public List<string> Order { get; } = [];

        public async Task SeedAsync(string tenant = Tenant, string owner = User)
            => await Store.UpsertAsync(new ChatSession(SessionId, tenant, DateTimeOffset.UtcNow, owner), Ct);

        public async Task<ChatMessageRecord> AddAsync(ChatRole role, string content, Dictionary<string, string>? metadata = null)
        {
            var result = await Store.AddIfAbsentAsync(
                new ChatMessageRecord(Guid.NewGuid(), SessionId, role, DateTimeOffset.UtcNow)
                {
                    TenantId = Tenant,
                    Content = content,
                    Metadata = metadata ?? new()
                }, Ct);
            return result.Message;
        }

        public AgentRunHub CreateHub(string? tenant = Tenant, string user = User, bool withStores = true)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user) };
            if (tenant is not null)
            {
                claims.Add(new Claim(LariClaimTypes.TenantId, tenant));
            }

            var context = new Mock<HubCallerContext>();
            context.Setup(c => c.ConnectionId).Returns("connection-1");
            context.Setup(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")));
            context.Setup(c => c.ConnectionAborted).Returns(CancellationToken.None);

            var caller = new Mock<ISingleClientProxy>();
            caller.Setup(p => p.SendCoreAsync(SessionChannel.ClientMethod, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Callback((string _, object?[] args, CancellationToken _) =>
                {
                    Order.Add("send");
                    Sent.Add((SessionEventWire)args[0]!);
                })
                .Returns(Task.CompletedTask);
            var clients = new Mock<IHubCallerClients>();
            clients.Setup(c => c.Caller).Returns(caller.Object);
            var groups = new Mock<IGroupManager>();
            groups.Setup(g => g.AddToGroupAsync("connection-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string _, string name, CancellationToken _) =>
                {
                    Order.Add("join");
                    Joined.Add(name);
                })
                .Returns(Task.CompletedTask);
            groups.Setup(g => g.RemoveFromGroupAsync("connection-1", It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string _, string name, CancellationToken _) => Left.Add(name))
                .Returns(Task.CompletedTask);

            return new AgentRunHub(
                Mock.Of<IAgentRuntime>(), Mock.Of<IAgentRunOrchestrator>(), new InMemoryRunEventBus(), new InMemoryAgentRunEventStore(),
                new InMemoryRunStore(), NullLogger<AgentRunHub>.Instance,
                sessions: withStores ? Store : null,
                messages: withStores ? Store : null,
                progress: withStores ? Progress : null)
            {
                Context = context.Object,
                Clients = clients.Object,
                Groups = groups.Object
            };
        }
    }

    private static Dictionary<string, string> Published(string correlationId) => new()
    {
        [ChatMessageKinds.MetadataKey] = ChatMessageKinds.Published,
        [ChatMessageKinds.CorrelationIdKey] = correlationId,
        [ChatMessageKinds.MediaPartsKey] = MediaPart.Serialize([new MediaPart("m1", MediaPartKind.Video, "video/mp4", 10, DateTimeOffset.UtcNow.AddDays(7))])
    };

    [Fact]
    public async Task SubscribeSession_JoinsTheGroupBeforeReplayingAndReturns()
    {
        var f = new Fixture();
        await f.SeedAsync();
        await f.AddAsync(ChatRole.Assistant, "one", Published("job-1"));

        await f.CreateHub().SubscribeSession(f.SessionId).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal([SessionChannel.GroupName(Tenant, f.SessionId)], f.Joined);
        Assert.Equal(["join", "send"], f.Order);
        var sent = Assert.Single(f.Sent);
        Assert.Equal(SessionEventTypes.MessageAppended, sent.Type);
        Assert.Equal(f.SessionId, sent.SessionId);
        Assert.Equal("job-1", sent.Message!.CorrelationId);
        Assert.NotNull(sent.Message.MediaParts);
    }

    [Fact]
    public async Task SubscribeSession_ReplaysOnlyMessagesAfterTheCursorOldestFirst_AndOnlyThePublishedOnes()
    {
        var f = new Fixture();
        await f.SeedAsync();
        await f.AddAsync(ChatRole.User, "question");
        var first = await f.AddAsync(ChatRole.Assistant, "first", Published("job-1"));
        await f.AddAsync(ChatRole.Assistant, "recalled", new() { [ChatMessageKinds.MetadataKey] = ChatMessageKinds.RecalledMemory });
        await f.AddAsync(ChatRole.Assistant, "a run wrote this");
        await f.AddAsync(ChatRole.Assistant, "second", Published("job-2"));
        await f.AddAsync(ChatRole.Assistant, "third", Published("job-3"));

        await f.CreateHub().SubscribeSession(f.SessionId, first.Sequence);

        Assert.Equal(["second", "third"], f.Sent.Select(sent => sent.Message!.Content));
        Assert.True(f.Sent[0].Message!.Sequence < f.Sent[1].Message!.Sequence);
    }

    [Fact]
    public async Task SubscribeSession_AfterAReconnect_ReplaysWhatWasMissedAndNothingTwice()
    {
        var f = new Fixture();
        await f.SeedAsync();
        var seen = await f.AddAsync(ChatRole.Assistant, "seen", Published("job-1"));
        await f.AddAsync(ChatRole.Assistant, "missed", Published("job-2"));

        await f.CreateHub().SubscribeSession(f.SessionId, seen.Sequence);
        var cursor = f.Sent.Max(sent => sent.Message!.Sequence);
        f.Sent.Clear();
        await f.CreateHub().SubscribeSession(f.SessionId, cursor);

        Assert.Empty(f.Sent);
    }

    [Fact]
    public async Task SubscribeSession_ReplaysTheActiveProgressAfterTheMessages()
    {
        var f = new Fixture();
        await f.SeedAsync();
        await f.AddAsync(ChatRole.Assistant, "old", Published("job-0"));
        f.Progress.Set(Tenant, f.SessionId, new MediaJobProgress("job-1", "voice", 10));
        f.Progress.Set(Tenant, f.SessionId, new MediaJobProgress("job-1", "lipsync", 55, "working"));
        f.Progress.Set("other-tenant", f.SessionId, new MediaJobProgress("job-x", "voice"));

        await f.CreateHub().SubscribeSession(f.SessionId);

        Assert.Equal([SessionEventTypes.MessageAppended, SessionEventTypes.MediaJobProgress], f.Sent.Select(sent => sent.Type));
        var progress = f.Sent[1].Progress!;
        Assert.Equal(("job-1", "lipsync", 55, "working", "running"), (progress.JobId, progress.Stage, progress.Percent, progress.Message, progress.State));
        Assert.True(progress.Revision > 0);
    }

    [Fact]
    public async Task SubscribeSession_ReplaysAtMostTheLimit()
    {
        var f = new Fixture();
        await f.SeedAsync();
        for (var index = 0; index < AgentRunHub.MaxSessionReplay + 20; index++)
        {
            await f.AddAsync(ChatRole.Assistant, $"m{index}", Published($"job-{index}"));
        }

        await f.CreateHub().SubscribeSession(f.SessionId);

        Assert.Equal(AgentRunHub.MaxSessionReplay, f.Sent.Count);
        Assert.Equal("m0", f.Sent[0].Message!.Content);
    }

    [Fact]
    public async Task SubscribeSession_RefusesSomeoneElsesAnotherTenantsAndAMissingSessionAlike()
    {
        var f = new Fixture();
        await f.SeedAsync();
        await f.AddAsync(ChatRole.Assistant, "private", Published("job-1"));

        var otherUser = await Assert.ThrowsAsync<HubException>(() => f.CreateHub(user: "user-2").SubscribeSession(f.SessionId));
        var otherTenant = await Assert.ThrowsAsync<HubException>(() => f.CreateHub(tenant: "tenant-2").SubscribeSession(f.SessionId));
        var missing = await Assert.ThrowsAsync<HubException>(() => f.CreateHub().SubscribeSession(Guid.NewGuid()));
        var noStores = await Assert.ThrowsAsync<HubException>(() => f.CreateHub(withStores: false).SubscribeSession(f.SessionId));

        Assert.All([otherUser, otherTenant, missing, noStores], exception => Assert.Equal("Session not found or access denied.", exception.Message));
        Assert.Empty(f.Joined);
        Assert.Empty(f.Sent);
    }

    [Fact]
    public async Task SubscribeSession_WithoutATenantClaim_Fails()
    {
        var f = new Fixture();
        await f.SeedAsync();

        var exception = await Assert.ThrowsAsync<HubException>(() => f.CreateHub(tenant: null).SubscribeSession(f.SessionId));

        Assert.Equal("The connection has no tenant claim.", exception.Message);
        Assert.Empty(f.Joined);
    }

    [Fact]
    public async Task SubscribeSession_ToASessionWithoutAnOwner_IsOpenToTheTenant()
    {
        var f = new Fixture();
        await f.SeedAsync(owner: "");

        await f.CreateHub(user: "anyone").SubscribeSession(f.SessionId);

        Assert.Single(f.Joined);
    }

    [Fact]
    public async Task UnsubscribeSession_LeavesTheGroup()
    {
        var f = new Fixture();
        await f.SeedAsync();

        await f.CreateHub().UnsubscribeSession(f.SessionId);

        Assert.Equal([SessionChannel.GroupName(Tenant, f.SessionId)], f.Left);
    }

    [Fact]
    public async Task TheRelaySendsEachEventToTheGroupOfItsSession()
    {
        var sessionId = Guid.NewGuid();
        var sent = new List<(string Group, string Method, object? Payload)>();
        var proxy = new Mock<IClientProxy>();
        proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback((string method, object?[] args, CancellationToken _) => sent.Add(("", method, args[0])))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        string? group = null;
        clients.Setup(c => c.Group(It.IsAny<string>())).Callback((string name) => group = name).Returns(proxy.Object);
        var hub = new Mock<IHubContext<AgentRunHub>>();
        hub.Setup(h => h.Clients).Returns(clients.Object);

        var message = new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Assistant, DateTimeOffset.UtcNow) { TenantId = Tenant, Content = "done", Sequence = 3 };
        await new HubSessionEventSink(hub.Object).PublishAsync(
            new SessionEvent(SessionEventTypes.MessageAppended, Tenant, User, sessionId, Message: message), Ct);

        Assert.Equal(SessionChannel.GroupName(Tenant, sessionId), group);
        var delivered = Assert.Single(sent);
        Assert.Equal(SessionChannel.ClientMethod, delivered.Method);
        Assert.Equal(3, ((SessionEventWire)delivered.Payload!).Message!.Sequence);
    }

    [Fact]
    public void TheWirePayloadHasTheNamesTheWebClientReadsAndNoBytes()
    {
        var sessionId = Guid.NewGuid();
        var message = new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.Assistant, DateTimeOffset.UtcNow)
        {
            TenantId = Tenant,
            Content = "Your video is ready.",
            Sequence = 9,
            Metadata = Published("job-1")
        };
        var started = JsonSerializer.SerializeToElement(
            SessionEventWire.From(new SessionEvent(SessionEventTypes.RunStarted, Tenant, User, sessionId) { Run = new SessionRunStart(Guid.Empty, "Hi") }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("RunStarted", started.GetProperty("type").GetString());
        Assert.Equal(Guid.Empty, started.GetProperty("run").GetProperty("runId").GetGuid());
        Assert.Equal("Hi", started.GetProperty("run").GetProperty("input").GetString());

        var appended = JsonSerializer.SerializeToElement(
            SessionEventWire.From(new SessionEvent(SessionEventTypes.MessageAppended, Tenant, User, sessionId, Message: message)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var publishedAt = new DateTimeOffset(2026, 12, 12, 10, 30, 0, TimeSpan.Zero);
        var progress = JsonSerializer.SerializeToElement(
            SessionEventWire.From(new SessionEvent(
                SessionEventTypes.MediaJobProgress, Tenant, User, sessionId,
                Progress: new MediaJobProgressUpdate(new MediaJobProgress("job-1", "voice", 40, "x"), 7, publishedAt))),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal("MessageAppended", appended.GetProperty("type").GetString());
        var wireMessage = appended.GetProperty("message");
        Assert.Equal(9, wireMessage.GetProperty("sequence").GetInt64());
        Assert.Equal("job-1", wireMessage.GetProperty("correlationId").GetString());
        Assert.Equal("assistant", wireMessage.GetProperty("role").GetString());
        var part = wireMessage.GetProperty("mediaParts")[0];
        Assert.Equal("video", part.GetProperty("kind").GetString());
        Assert.Equal("available", part.GetProperty("state").GetString());
        Assert.False(wireMessage.TryGetProperty("metadata", out _));
        Assert.Equal(JsonValueKind.Null, appended.GetProperty("progress").ValueKind);
        Assert.Equal("MediaJobProgress", progress.GetProperty("type").GetString());
        Assert.Equal(7, progress.GetProperty("progress").GetProperty("revision").GetInt64());
        Assert.Equal("running", progress.GetProperty("progress").GetProperty("state").GetString());
        Assert.Equal(publishedAt, progress.GetProperty("progress").GetProperty("at").GetDateTimeOffset());
    }
}
