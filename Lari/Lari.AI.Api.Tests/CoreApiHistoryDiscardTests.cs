using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Providers.Ports;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The owner of a conversation can discard the last answer, or a message and everything after it, so that it can be asked again or
/// changed: what is discarded leaves the history, the run events and what the model reads on the next turn.
/// </summary>
public sealed class CoreApiHistoryDiscardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DiscardingAnAnswer_KeepsItsQuestionAndRemovesTheRunThatGaveIt()
    {
        await using var factory = new Factory(new EchoModel());
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, _) = await SendAsync(tenant, "first question", null);
        var (_, secondRun) = await SendAsync(tenant, "second question", sessionId);
        var answer = (await HistoryAsync(tenant, sessionId)).Last();

        using var response = await DiscardAsync(tenant, sessionId, new { messageId = answer.GetProperty("id").GetGuid() });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["first question", "re: first question", "second question"], await ContentsAsync(tenant, sessionId));
        var events = await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history/events", Ct);
        Assert.NotEmpty(events.EnumerateArray());
        Assert.DoesNotContain(secondRun.ToString(), events.GetRawText(), StringComparison.OrdinalIgnoreCase);
        using var discardedRun = await tenant.Client.GetAsync($"/api/lari/runs/{secondRun}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, discardedRun.StatusCode);
    }

    [Fact]
    public async Task DiscardingFromATurn_RemovesItAndEverythingAfterFromWhatTheModelReads_AndIsAudited()
    {
        var model = new EchoModel();
        await using var factory = new Factory(model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, _) = await SendAsync(tenant, "first question", null);
        var (_, secondRun) = await SendAsync(tenant, "second question", sessionId);
        await SendAsync(tenant, "third question", sessionId);
        using (var rated = await tenant.Client.PutAsJsonAsync($"/api/lari/sessions/{sessionId}/runs/{secondRun}/feedback", new { rating = "up" }, Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, rated.StatusCode);
        }

        using var response = await DiscardAsync(tenant, sessionId, new { runId = secondRun });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["first question", "re: first question"], await ContentsAsync(tenant, sessionId));
        await SendAsync(tenant, "changed question", sessionId);
        var seen = string.Join('\n', model.LastRequest);
        Assert.Contains("first question", seen, StringComparison.Ordinal);
        Assert.DoesNotContain("second question", seen, StringComparison.Ordinal);
        Assert.DoesNotContain("third question", seen, StringComparison.Ordinal);

        var audit = factory.Services.GetRequiredService<ISecurityAuditStore>();
        var entries = await audit.ListAsync(tenant.TenantId, null, 100, Ct);
        var entry = Assert.Single(entries, item => item.Action == SecurityAuditAction.ConversationHistoryDiscarded);
        Assert.Equal(sessionId.ToString(), entry.Identifier);
    }

    [Fact]
    public async Task OnlyTheOwnerCanDiscard_AndAnUnknownMessageOrAnUnclearRequestChangesNothing()
    {
        await using var factory = new Factory(new EchoModel());
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, runId) = await SendAsync(owner, "mine", null);
        await using var other = await CoreApiTestTenant.CreateAdditionalAsync(factory, owner);

        using var foreign = await DiscardAsync(other, sessionId, new { runId });
        using var unknownMessage = await DiscardAsync(owner, sessionId, new { messageId = Guid.NewGuid() });
        using var unknownRun = await DiscardAsync(owner, sessionId, new { runId = Guid.NewGuid() });
        using var neither = await DiscardAsync(owner, sessionId, new { });
        using var both = await DiscardAsync(owner, sessionId, new { runId, messageId = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownMessage.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownRun.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, neither.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        Assert.Equal(["mine", "re: mine"], await ContentsAsync(owner, sessionId));
    }

    [Fact]
    public async Task AConversationThatIsStillAnswering_CannotBeDiscardedFrom()
    {
        var model = new EchoModel();
        await using var factory = new Factory(model);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var (sessionId, runId) = await SendAsync(tenant, "first question", null);
        var gate = model.Hold();
        using var second = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "second", sessionId }, Ct);
        second.EnsureSuccessStatusCode();

        using var response = await DiscardAsync(tenant, sessionId, new { runId });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("conversation_busy", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        gate.SetResult();
        await WaitForEndAsync(tenant, sessionId);
        Assert.Contains("first question", await ContentsAsync(tenant, sessionId));
    }

    private static Task<HttpResponseMessage> DiscardAsync(CoreApiTestTenant tenant, Guid sessionId, object body)
        => tenant.Client.PostAsJsonAsync($"/api/lari/sessions/{sessionId}/history/discard", body, Ct);

    private static async Task<(Guid SessionId, Guid RunId)> SendAsync(CoreApiTestTenant tenant, string input, Guid? sessionId)
    {
        using var response = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input, sessionId }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var started = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var session = started.GetProperty("sessionId").GetGuid();
        await WaitForEndAsync(tenant, session);
        return (session, started.GetProperty("runId").GetGuid());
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

    private static async Task<JsonElement[]> HistoryAsync(CoreApiTestTenant tenant, Guid sessionId)
        => (await tenant.Client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", Ct)).EnumerateArray().ToArray();

    private static async Task<string[]> ContentsAsync(CoreApiTestTenant tenant, Guid sessionId)
        => (await HistoryAsync(tenant, sessionId)).Select(message => message.GetProperty("content").GetString()!).ToArray();

    private sealed class Factory(EchoModel model) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-core-discard-api-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("DefaultAgent:ChatClientName", "test-core-chat");
            builder.UseSetting("DefaultAgent:ModelId", "test-core-model");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new Provider(model));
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

    /// <summary>Answers "re: {last user text}" and remembers what it was asked with.</summary>
    private sealed class EchoModel : IChatClient
    {
        private volatile TaskCompletionSource? _gate;

        public IReadOnlyList<string> LastRequest { get; private set; } = [];

        public TaskCompletionSource Hold() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task<string> AnswerAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, CancellationToken cancellationToken)
        {
            var request = messages.ToArray();
            if (_gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            LastRequest = request.Select(message => message.Text).ToArray();
            return "re: " + request.Last(message => message.Role == ChatRole.User).Text;
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => new(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, await AnswerAsync(messages, cancellationToken)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, await AnswerAsync(messages, cancellationToken));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
