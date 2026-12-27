using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Webhooks;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Webhooks;

/// <summary>The run events that reach the webhooks of a tenant: which ones, with which fields, and that nothing sensitive goes along.</summary>
public sealed class RunWebhookPublisherTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly IPAddress[] PublicAddress = [IPAddress.Parse("93.184.216.34")];

    private sealed class Encryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText)), "iv");

        public string Decrypt(string encryptedValue, string iv) => Encoding.UTF8.GetString(Convert.FromBase64String(encryptedValue));
    }

    private sealed class Harness
    {
        public InMemoryWebhookStore Store { get; } = new();
        public WebhookService Service { get; }
        public RunWebhookPublisher Publisher { get; }

        public Harness()
        {
            var options = new WebhookOptions();
            var validator = new WebhookEndpointValidator(options, (_, _) => Task.FromResult(PublicAddress));
            Service = new WebhookService(Store, new Encryption(), validator, options: options);
            Publisher = new RunWebhookPublisher(Service);
        }

        public Task CreateAsync(params string[] events)
            => Service.CreateAsync("acme", "admin", "https://hooks.example.test/in", events, null, Ct).AsTask();

        public async Task<IReadOnlyList<WebhookDeliverySnapshot>> DeliveriesAsync()
            => (await Service.ListDeliveriesAsync("acme", null, null, 100, Ct))
                .Select(delivery => new WebhookDeliverySnapshot(delivery.EventType, delivery.EventId, JsonDocument.Parse(delivery.Payload).RootElement.Clone()))
                .ToArray();
    }

    private sealed record WebhookDeliverySnapshot(string EventType, string EventId, JsonElement Body);

    private static AgentRunEvent Event(AgentRunEventType type, object? data = null, AgentRunId? parent = null)
        => new(type, "The customer jane@example.com asked for a refund", DateTimeOffset.UnixEpoch)
        {
            RunId = AgentRunId.Create(),
            ParentRunId = parent,
            TenantId = "acme",
            AgentName = "Support",
            SessionId = "session-1",
            Data = data
        };

    [Theory]
    [InlineData(AgentRunEventType.RunCompleted, "run.completed")]
    [InlineData(AgentRunEventType.RunFailed, "run.failed")]
    [InlineData(AgentRunEventType.ApprovalRequested, "approval.requested")]
    public void ThreeRunEventsHaveAWebhookType(AgentRunEventType type, string expected)
        => Assert.Equal(expected, RunWebhookPublisher.EventTypeOf(Event(type)));

    [Fact]
    public void OtherEventsAndTheRunsOfADelegationAreNotPublished()
    {
        Assert.Null(RunWebhookPublisher.EventTypeOf(Event(AgentRunEventType.ToolCallCompleted)));
        Assert.Null(RunWebhookPublisher.EventTypeOf(Event(AgentRunEventType.RunCompleted, parent: AgentRunId.Create())));
        Assert.Null(RunWebhookPublisher.EventTypeOf(Event(AgentRunEventType.RunFailed, parent: AgentRunId.Create())));
        Assert.NotNull(RunWebhookPublisher.EventTypeOf(Event(AgentRunEventType.ApprovalRequested, parent: AgentRunId.Create())));
    }

    [Fact]
    public async Task TheApprovalPayloadHasIdsAndTheToolNameButNeitherArgumentsNorMessage()
    {
        var h = new Harness();
        await h.CreateAsync("approval.*");
        var runEvent = Event(
            AgentRunEventType.ApprovalRequested,
            new { toolCallId = "call-1", toolName = "send_mail", risk = "Destructive", arguments = new { to = "jane@example.com", body = "secret text" } });

        await h.Publisher.PublishAsync(runEvent, Ct);

        var delivery = Assert.Single(await h.DeliveriesAsync());
        Assert.Equal("approval.requested", delivery.EventType);
        Assert.Equal("evt_" + runEvent.EventId.ToString("N"), delivery.EventId);
        var data = delivery.Body.GetProperty("data");
        Assert.Equal("call-1", data.GetProperty("toolCallId").GetString());
        Assert.Equal("send_mail", data.GetProperty("toolName").GetString());
        Assert.Equal("Destructive", data.GetProperty("risk").GetString());
        Assert.Equal("Support", data.GetProperty("agentName").GetString());
        Assert.Equal(runEvent.RunId.Value, data.GetProperty("runId").GetGuid());
        var text = delivery.Body.GetRawText();
        Assert.DoesNotContain("jane@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret text", text, StringComparison.Ordinal);
        Assert.DoesNotContain("refund", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedRunCarriesTheStableErrorCodeAndNotTheMessage()
    {
        var h = new Harness();
        await h.CreateAsync("run.failed");

        await h.Publisher.PublishAsync(Event(AgentRunEventType.RunFailed) with { Error = new AgentRunError("RateLimited", true) }, Ct);
        await h.Publisher.PublishAsync(Event(AgentRunEventType.RunCompleted), Ct);

        var delivery = Assert.Single(await h.DeliveriesAsync());
        var error = delivery.Body.GetProperty("data").GetProperty("error");
        Assert.Equal("RateLimited", error.GetProperty("kind").GetString());
        Assert.True(error.GetProperty("retryable").GetBoolean());
        Assert.DoesNotContain("jane@example.com", delivery.Body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARunOfAnotherTenantOrWithoutASubscriptionQueuesNothing()
    {
        var h = new Harness();
        await h.CreateAsync("run.completed");

        await h.Publisher.PublishAsync(Event(AgentRunEventType.RunCompleted) with { TenantId = "other" }, Ct);
        await h.Publisher.PublishAsync(Event(AgentRunEventType.RunFailed), Ct);

        Assert.Empty(await h.DeliveriesAsync());
    }

    [Fact]
    public async Task ARunThroughTheRuntimeQueuesRunCompletedForTheTenantOnly()
    {
        var h = new Harness();
        await h.CreateAsync("run.*");
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Support", "Desc", "Be brief.");
        registry.Register(agent);
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Stream());
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            webhookPublisher: h.Publisher);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "acme", UserId = "user-1" }, cancellationToken: Ct)
            .ToListAsync(cancellationToken: Ct);

        var delivery = Assert.Single(await h.DeliveriesAsync());
        Assert.Equal("run.completed", delivery.EventType);
        Assert.Equal("Support", delivery.Body.GetProperty("data").GetProperty("agentName").GetString());
        Assert.DoesNotContain("user-1", delivery.Body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("hello there", delivery.Body.GetRawText(), StringComparison.Ordinal);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream()
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("hello there") } };
        await Task.Yield();
    }
}
