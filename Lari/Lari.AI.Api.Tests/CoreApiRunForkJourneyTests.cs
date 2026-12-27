using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary><c>POST api/lari/runs/{runId}/fork</c> through the real host: the new run asks again before changing anything.</summary>
public sealed class CoreApiRunForkJourneyTests
{
    private const string ToolName = "run_fork_probe";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AForkedRun_PausesOnAWriteTheOriginalMadeFreely()
    {
        var tools = new ProbeTools();
        await using var factory = new Factory();
        var admin = await CoreApiTestTenant.CreateAsync(factory);
        await factory.Services.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(tools.GetType(), tools, "run-fork-test", Ct);
        await factory.Services.GetRequiredService<IModuleEnablementStore>().UpsertAsync(
            new ModuleEnablementRecord(admin.TenantId, "run-fork-test", true, DateTimeOffset.UtcNow, "test"), Ct);
        using (var module = await admin.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, module.StatusCode);
        }

        using var create = await admin.Client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "run-fork-agent",
            description = "Run fork journey agent",
            systemPrompt = "You are a deterministic test agent.",
            chatClientName = "openrouter",
            modelId = "openai/gpt-4o-mini",
            temperature = 0.5,
            topP = 1.0,
            topK = 40,
            maxOutputTokens = 512,
            isEnabled = true,
            toolNames = new[] { ToolName },
            knowledgeBases = Array.Empty<string>(),
            tags = new[] { "run-fork-test" }
        }, Ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(Ct));
        var agentId = (await create.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("id").GetGuid();

        using var start = await admin.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = "please save" }, Ct);
        Assert.True(start.StatusCode == HttpStatusCode.OK, await start.Content.ReadAsStringAsync(Ct));
        var runId = (await start.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("runId").GetGuid();
        await WaitForStateAsync(factory, runId, AgentRunState.Completed);
        Assert.Equal(1, tools.Calls);

        // A correction is user input: too long it is refused, and nothing is started.
        using var oversize = await admin.Client.PostAsJsonAsync(
            $"/api/lari/runs/{runId}/fork", new { fromSequence = 0, message = new string('a', 5_000_001) }, Ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversize.StatusCode);

        using var withheld = await admin.Client.PostAsJsonAsync(
            $"/api/lari/runs/{runId}/fork", new { fromSequence = 0, message = "the forbidden plan" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, withheld.StatusCode);
        Assert.Contains("guardrail_blocked", await withheld.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Sequence 0 is before the tool call, so the fork does it again.
        using var forked = await admin.Client.PostAsJsonAsync($"/api/lari/runs/{runId}/fork", new { fromSequence = 0 }, Ct);
        Assert.True(forked.StatusCode == HttpStatusCode.OK, await forked.Content.ReadAsStringAsync(Ct));
        var body = await forked.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        var forkId = body.GetProperty("runId").GetGuid();
        Assert.Equal(ToolName, Assert.Single(body.GetProperty("toolsRunAfter").EnumerateArray()).GetString());

        await WaitForStateAsync(factory, forkId, AgentRunState.WaitingForApproval);
        Assert.Equal(1, tools.Calls);

        // Only a finished run is forked, and a run nobody has is not found.
        using var unfinished = await admin.Client.PostAsJsonAsync($"/api/lari/runs/{forkId}/fork", new { fromSequence = 0 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, unfinished.StatusCode);
        using var unknown = await admin.Client.PostAsJsonAsync($"/api/lari/runs/{Guid.NewGuid()}/fork", new { fromSequence = 0 }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    private static async Task WaitForStateAsync(WebApplicationFactory<Program> factory, Guid runId, AgentRunState state)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var store = factory.Services.GetRequiredService<IRunStore>();
        while ((await store.GetAsync(new AgentRunId(runId), "default", timeout.Token))?.State != state)
        {
            await Task.Delay(50, timeout.Token);
        }
    }

    private sealed class ProbeTools
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        [LariTool(ToolName, Risk = ToolRisk.Write)]
        public string Save(string target) { Interlocked.Increment(ref _calls); return "saved"; }
    }

    private sealed class SavingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any()
                ? new ChatResponseUpdate(ChatRole.Assistant, "done")
                : new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent("call-1", ToolName, new Dictionary<string, object?> { ["target"] = "card-1" })]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ChatProvider : IChatClientProvider
    {
        private readonly SavingChatClient _client = new();
        public IChatClient? GetClient(string? name = null) => _client;
        public IReadOnlyList<string> GetRegisteredClientNames() => ["openrouter"];
        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(_client);
    }

    private sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-run-fork-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            // The host registers the guardrails itself; the test only configures them.
            builder.UseSetting("Lari:Guardrails:Mode", "Enforce");
            builder.UseSetting("Lari:Guardrails:DenyTerms:0", "forbidden");
            // The whole suite runs hosts in parallel: the default time limit of a layer can pass before a busy machine runs it.
            builder.UseSetting("Lari:Guardrails:Deterministic:Timeout", "00:01:00");
            builder.UseSetting("Lari:Guardrails:Heuristic:Timeout", "00:01:00");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new ChatProvider());
            });
        }
    }
}
