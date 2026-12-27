using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Providers;

/// <summary>A model the catalog lists but the provider refuses is found by a probe, remembered, and keeps runs from starting.</summary>
public sealed class ModelAvailabilityTests
{
    private const string Tenant = "tenant-1";

    [Fact]
    public async Task ARefusedModelIsReportedUnavailableAndRemembered()
    {
        var client = new ProbeClient(new LariException(LariErrorCategory.ModelUnavailable, "404") { IsRetryable = false });
        var service = new ModelAvailabilityService(new Provider(client));

        var first = await service.CheckAsync(Tenant, "fake", "gone-model", TestContext.Current.CancellationToken);
        var second = await service.CheckAsync(Tenant, "fake", "gone-model", TestContext.Current.CancellationToken);

        Assert.Equal(ModelAvailabilityStatus.Unavailable, first.Status);
        Assert.Contains("gone-model", first.Reason);
        Assert.Equal(ModelAvailabilityStatus.Unavailable, second.Status);
        Assert.Equal(1, client.Calls);
        Assert.Equal(ModelAvailabilityStatus.Unavailable, service.GetKnown(Tenant, "fake", "gone-model")?.Status);
    }

    [Fact]
    public async Task AnAnsweringModelIsAvailableAndTheAnswerExpires()
    {
        var clock = new ManualTime();
        var service = new ModelAvailabilityService(new Provider(new ProbeClient(null)), clock);

        Assert.Equal(ModelAvailabilityStatus.Available, (await service.CheckAsync(Tenant, "fake", "m", TestContext.Current.CancellationToken)).Status);
        Assert.NotNull(service.GetKnown(Tenant, "fake", "m"));
        clock.Advance(ModelAvailabilityService.CacheDuration + TimeSpan.FromMinutes(1));
        Assert.Null(service.GetKnown(Tenant, "fake", "m"));
    }

    [Theory]
    [InlineData(LariErrorCategory.RateLimited)]
    [InlineData(LariErrorCategory.Unauthorized)]
    [InlineData(LariErrorCategory.ProviderError)]
    public async Task AFailureThatSaysNothingAboutTheModelIsUnknownAndNotRemembered(LariErrorCategory category)
    {
        var service = new ModelAvailabilityService(new Provider(new ProbeClient(new LariException(category, "x"))));

        var result = await service.CheckAsync(Tenant, "fake", "m", TestContext.Current.CancellationToken);

        Assert.Equal(ModelAvailabilityStatus.Unknown, result.Status);
        Assert.Null(service.GetKnown(Tenant, "fake", "m"));
    }

    [Fact]
    public async Task ARetryableUnavailableAnswerIsNotTakenAsARefusal()
    {
        var service = new ModelAvailabilityService(new Provider(new ProbeClient(new LariException(LariErrorCategory.ModelUnavailable, "503"))));

        Assert.Equal(ModelAvailabilityStatus.Unknown, (await service.CheckAsync(Tenant, "fake", "m", TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task ARunOfAModelKnownToBeUnavailableFailsBeforeCallingIt()
    {
        var agent = AgentDefinitions.CreateDefault("Writer", "Writes.", "You write.") with { ModelId = "gone-model", ChatClientName = "fake" };
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var client = new ProbeClient(null);
        var availability = new ModelAvailabilityService(
            new Provider(new ProbeClient(new LariException(LariErrorCategory.ModelUnavailable, "404") { IsRetryable = false })));
        await availability.CheckAsync(Tenant, "fake", "gone-model", TestContext.Current.CancellationToken);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new Provider(client),
            messageStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(),
            modelAvailability: availability);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "hi") { TenantId = Tenant, UserId = "u" }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var failed = Assert.Single(events, evt => evt.Type == AgentRunEventType.RunFailed);
        Assert.Contains("gone-model", failed.Message);
        Assert.Equal(0, client.StreamCalls);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Provider(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["fake"];
    }

    private sealed class ProbeClient(Exception? failure) : IChatClient
    {
        public int Calls { get; private set; }

        public int StreamCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return failure is null
                ? Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")))
                : Task.FromException<ChatResponse>(failure);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamCalls++;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "m")
                : serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }
}
