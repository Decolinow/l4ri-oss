using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// One conversation answers one message at a time: while a run of it is in progress a second one is refused, the run in progress can be
/// read (so a reloaded or second screen can follow it) and the session channel is told that it started.
/// </summary>
public sealed class CoreApiConversationBusyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASecondRunOnABusyConversationIsRefusedUntilTheFirstEnds()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var factory = new Factory(gate.Task);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        using var first = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "first question" }, Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var started = await first.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var runId = started.GetProperty("runId").GetGuid();
        var sessionId = started.GetProperty("sessionId").GetGuid();

        var active = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/active-run", Ct);
        Assert.Equal(runId, active.GetProperty("runId").GetGuid());
        Assert.Equal("first question", active.GetProperty("input").GetString());

        using var second = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "second", sessionId }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var refusal = await second.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("conversation_busy", refusal.GetProperty("code").GetString());
        Assert.Equal(runId, refusal.GetProperty("runId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(refusal.GetProperty("message").GetString()));

        gate.SetResult();
        await WaitForEndAsync(tenant, sessionId);

        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", Ct);
        Assert.DoesNotContain(history.EnumerateArray(), message => message.GetProperty("content").GetString() == "second");

        using var third = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "third", sessionId }, Ct);
        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
    }

    [Fact]
    public async Task TheSessionChannelIsToldThatARunStarted()
    {
        var sink = new RecordingSink();
        await using var factory = new Factory(Task.CompletedTask, sink);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        using var response = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "hello" }, Ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        var started = Assert.Single(sink.Events, item => item.Type == SessionEventTypes.RunStarted);
        Assert.Equal(body.GetProperty("sessionId").GetGuid(), started.SessionId);
        Assert.Equal(body.GetProperty("runId").GetGuid(), started.Run!.RunId);
        Assert.Equal("hello", started.Run.Input);
    }

    [Fact]
    public async Task ARunStartedByAnotherReplicaWhileThisOneWaitsForTheClaim_RefusesTheMessage()
    {
        var locks = new ReplicaLocks();
        await using var factory = new Factory(Task.CompletedTask, locks: locks);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (runId, sessionId) = await StartAndFinishAsync(tenant);
        Assert.Empty(locks.Held);

        // The other replica is between its own "is it busy" and "create the run".
        locks.HeldElsewhere = true;
        var send = tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "second", sessionId }, Ct);
        await Task.WhenAny(send, locks.Refused).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var runs = factory.Services.GetRequiredService<IRunStore>();
        var first = await runs.GetAsync(new AgentRunId(runId), tenant.TenantId, Ct);
        var theirs = first! with { Id = AgentRunId.Create(), State = AgentRunState.Running, CreatedAt = DateTimeOffset.UtcNow };
        await runs.CreateAsync(theirs, Ct);
        locks.HeldElsewhere = false;

        using var second = await send;
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var refusal = await second.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("conversation_busy", refusal.GetProperty("code").GetString());
        Assert.Equal(theirs.Id.Value, refusal.GetProperty("runId").GetGuid());
        Assert.Empty(locks.Held);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClaimThatCannotBeTaken_AcceptsNoRun(bool lockServiceFails)
    {
        var locks = new ReplicaLocks();
        await using var factory = new Factory(Task.CompletedTask, locks: locks);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (_, sessionId) = await StartAndFinishAsync(tenant);
        locks.HeldElsewhere = true;
        locks.Fails = lockServiceFails;

        using var response = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "second", sessionId }, Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("conversation_claim_unavailable", body.GetProperty("code").GetString());
        var history = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", Ct);
        Assert.DoesNotContain(history.EnumerateArray(), message => message.GetProperty("content").GetString() == "second");
    }

    private static async Task<(Guid RunId, Guid SessionId)> StartAndFinishAsync(CoreApiTestTenant tenant)
    {
        using var response = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "first" }, Ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var sessionId = body.GetProperty("sessionId").GetGuid();
        await WaitForEndAsync(tenant, sessionId);
        return (body.GetProperty("runId").GetGuid(), sessionId);
    }

    /// <summary>The lock service of a replicated host, whose conversation locks another replica may hold.</summary>
    private sealed class ReplicaLocks : IDistributedLockService
    {
        private readonly TaskCompletionSource _refused = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool HeldElsewhere;
        public volatile bool Fails;
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Held { get; } = new();
        public Task Refused => _refused.Task;

        public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
        {
            var conversation = resourceKey.StartsWith("conversation-run:", StringComparison.Ordinal);
            if (conversation && HeldElsewhere)
            {
                _refused.TrySetResult();
                return Fails
                    ? Task.FromException<IDistributedLockHandle?>(new InvalidOperationException("The lock store is down."))
                    : Task.FromResult<IDistributedLockHandle?>(null);
            }

            if (conversation) Held[resourceKey] = true;
            return Task.FromResult<IDistributedLockHandle?>(new Handle(this, resourceKey));
        }

        private sealed class Handle(ReplicaLocks owner, string resourceKey) : IDistributedLockHandle
        {
            public string ResourceKey => resourceKey;
            public string OwnerToken => "owner";
            public TimeSpan Expiry => TimeSpan.FromSeconds(30);
            public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public Task ReleaseAsync(CancellationToken cancellationToken = default)
            {
                owner.Held.TryRemove(resourceKey, out _);
                return Task.CompletedTask;
            }

            public void Dispose() => ReleaseAsync().GetAwaiter().GetResult();

            public ValueTask DisposeAsync() => new(ReleaseAsync());
        }
    }

    private static async Task WaitForEndAsync(CoreApiTestTenant tenant, Guid sessionId)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            using var response = await tenant.Client.GetAsync($"/api/lari/sessions/{sessionId}/active-run", timeout.Token);
            if (response.StatusCode == HttpStatusCode.NoContent) return;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed class RecordingSink : ISessionEventSink
    {
        private readonly List<SessionEvent> _events = [];

        public IReadOnlyList<SessionEvent> Events
        {
            get { lock (_events) return [.. _events]; }
        }

        public ValueTask PublishAsync(SessionEvent sessionEvent, CancellationToken cancellationToken = default)
        {
            lock (_events) _events.Add(sessionEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Factory(Task gate, ISessionEventSink? sink = null, IDistributedLockService? locks = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-core-busy-api-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("DefaultAgent:ChatClientName", "test-core-chat");
            builder.UseSetting("DefaultAgent:ModelId", "test-core-model");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new Provider(new GatedChatClient(gate)));
                if (sink is not null) services.AddSingleton(sink);
                if (locks is not null)
                {
                    services.RemoveAll<IDistributedLockService>();
                    services.AddSingleton(locks);
                }
            });
        }
    }

    private sealed class Provider(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["test-core-chat"];

        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(client);
    }

    private sealed class GatedChatClient(Task gate) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken);
            return new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, "Done."));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
