using System.Net;
using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Pricing;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>
/// Provider usage reaches the ledger, the session and the cost end to end: a real <see cref="AnthropicChatClient"/>
/// over a recorded-shape stream, the real <see cref="AnthropicPricingProvider"/> and <see cref="DefaultCostCalculator"/>
/// through the runtime. The test lives here, not in the runtime test project, because this project already
/// references the runtime and the shared fake HTTP handler; the runtime test project has no provider dependency.
/// </summary>
public sealed class ProviderUsageLedgerTests
{
    // Seed prices (USD per 1M tokens), https://platform.claude.com/docs/en/about-claude/pricing:
    // Opus 5.5 input 4, output 20, cache read 0.20, 5m write 5, 1h write 8.
    // Haiku 5.5 input 0.10, output 0.50, read 0.01, 5m write 0.125, 1h write 0.20; above 100,000 prompt tokens
    // (reads and writes included) input 0.50, output 2.50, read 0.05, 5m write 0.625, 1h write 1.00.
    private const decimal Million = 1_000_000m;

    [Fact]
    public async Task ProviderUsageReachesTheLedger()
    {
        var (events, ledger, sessions, sessionId) = await RunAsync("stream.cache-usage.sse");

        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(EmbeddingUsagePurpose.ChatCompletion, record.Purpose);
        Assert.Equal("anthropic", record.ModuleName);
        Assert.Equal("claude-opus-5-5", record.Model);
        Assert.Equal((25, 120, 3000, 500), (record.InputTokens, record.OutputTokens, record.CacheReadTokens, record.CacheWriteTokens));
        Assert.False(record.IsPartial);

        var expected = 25m / Million * 4m + 120m / Million * 20m + 3000m / Million * 0.20m + 300m / Million * 5m + 200m / Million * 8m;
        Assert.Equal(expected, record.Cost);

        var message = events.Single(e => e.Type == AgentRunEventType.UsageRecorded).Message;
        Assert.Contains("Input: 25 | Output: 120 | Cache read: 3000 | Cache write: 500", message);
        Assert.Contains($"Est. Cost: {expected:F6} USD", message);

        ChatSession? session = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            session = await sessions.GetAsync(sessionId, "tenant-1", TestContext.Current.CancellationToken);
            if (session!.TotalUsage.InputTokens > 0) break;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.Equal((25, 120, 3000, 500), (session!.TotalUsage.InputTokens, session.TotalUsage.OutputTokens, session.TotalUsage.CacheReadTokens, session.TotalUsage.CacheWriteTokens));
        Assert.Equal(expected, session.TotalCost);
        var model = Assert.Single(session.ModelUsage.Values);
        Assert.Equal(expected, model.Cost);
        Assert.Equal(0, model.UnpricedCalls);
    }

    [Theory]
    [InlineData(40_000, 50_000, 20_000, 10_000, true)]
    [InlineData(1_000, 2_000, 500, 100, false)]
    public async Task Haiku55PricesTheWholeCallAtTheHigherTierOnlyAboveHundredThousandPromptTokens(
        int input, int cacheRead, int cacheWrite, int output, bool higherTier)
    {
        var stream = """
            data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":__IN__,"cache_creation_input_tokens":__W__,"cache_read_input_tokens":__R__,"cache_creation":{"ephemeral_5m_input_tokens":__W__,"ephemeral_1h_input_tokens":0},"output_tokens":1}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

            data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":__OUT__}}

            data: {"type":"message_stop"}


            """
            .Replace("__IN__", input.ToString()).Replace("__W__", cacheWrite.ToString())
            .Replace("__R__", cacheRead.ToString()).Replace("__OUT__", output.ToString());

        var (_, ledger, _, _) = await RunAsync(stream, "claude-haiku-5-5");

        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
        var (inRate, outRate, readRate, writeRate) = higherTier ? (0.50m, 2.50m, 0.05m, 0.625m) : (0.10m, 0.50m, 0.01m, 0.125m);
        var expected = input / Million * inRate + output / Million * outRate + cacheRead / Million * readRate + cacheWrite / Million * writeRate;
        Assert.Equal(expected, record.Cost);
        Assert.Equal(higherTier, input + cacheRead + cacheWrite > 100_000);
    }

    [Fact]
    public async Task AnAdvisorIsBilledAtItsOwnPrice()
    {
        var stream = """
            data: {"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-5-5","content":[],"stop_reason":null,"usage":{"input_tokens":100,"output_tokens":1}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":50,"iterations":[{"type":"advisor_message","model":"claude-opus-5-5","input_tokens":1000,"output_tokens":2000}]}}

            data: {"type":"message_stop"}


            """;

        var (events, ledger, _, _) = await RunAsync(stream, "claude-sonnet-5-5", "claude-opus-5-5");

        var records = await ledger.ListAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, records.Count);
        var call = Assert.Single(records, r => r.Model == "claude-sonnet-5-5");
        var consulted = Assert.Single(records, r => r.Model == "claude-opus-5-5");
        var advisor = 1000m / Million * 4m + 2000m / Million * 20m;
        var own = 100m / Million * 2m + 50m / Million * 10m;
        Assert.Equal((100, 50, own), (call.InputTokens, call.OutputTokens, call.Cost));
        // A row of its own: token budgets count it and repricing prices it from its own model and tokens.
        Assert.Equal((1000, 2000, 3000, advisor), (consulted.InputTokens, consulted.OutputTokens, consulted.Tokens, consulted.Cost));
        Assert.Contains($"Est. Cost: {own + advisor:F6} USD", events.Single(e => e.Type == AgentRunEventType.UsageRecorded).Message);
    }

    [Fact]
    public async Task NoAdvisorIsOfferedWhenTheCostCeilingCannotPayOne()
    {
        var budget = new RootRunBudget();
        // Under the ceiling of 5 USD, but less than one consultation (2048 output tokens at 20 USD per million) from it.
        budget.AddCost(4.99m);
        var requests = new List<string>();

        await RunAsync("stream.cache-usage.sse", "claude-sonnet-5-5", "claude-opus-5-5", budget, requests);

        Assert.DoesNotContain("advisor_20260301", requests[0]);
    }

    [Fact]
    public async Task ATightTokenBudgetShrinksTheAdvisorInsteadOfRefusingTheCall()
    {
        var budgetStore = new InMemoryBudgetStore();
        // Room for the call and one consultation, far from the ten a run may ask for.
        await budgetStore.UpsertAsync(new LariBudget(Guid.CreateVersion7(), "tenant-1",
            LimitType: BudgetLimitType.Tokens, Limit: 5_000, Period: BudgetPeriod.Monthly), TestContext.Current.CancellationToken);
        var requests = new List<string>();

        var (events, _, _, _) = await RunAsync("stream.cache-usage.sse", "claude-sonnet-5-5", "claude-opus-5-5", requests: requests,
            budgetService: new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore()));

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Matches("\"max_uses\":1[,}]", requests[0]);
    }

    private static async Task<(List<AgentRunEvent> Events, InMemoryEmbeddingUsageStore Ledger, InMemoryChatStore Sessions, Guid SessionId)>
        RunAsync(
            string streamOrFixture, string? model = null, string? advisor = null, RootRunBudget? budget = null, List<string>? requests = null,
            BudgetService? budgetService = null)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var body = streamOrFixture.EndsWith(".sse", StringComparison.Ordinal) ? FixtureFile.ReadText(streamOrFixture) : streamOrFixture;
        var handler = new FakeHttpMessageHandler(request =>
        {
            requests?.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
        });
        using var client = new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "key", Model = model ?? "claude-opus-5-5", MaxRetries = 0 }, new HttpClient(handler));

        var sessions = new InMemoryChatStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt") with { MaxOutputTokens = 1_000 };
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: cancellationToken);
        var pricing = new PricingService([new AnthropicPricingProvider(new ConfigurationBuilder().Build())]);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client),
            sessionStore: sessions,
            pricingService: pricing,
            costCalculator: new DefaultCostCalculator(),
            ledgerWriter: UsageLedgerWriter.Over(ledger),
            budgetService: budgetService);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1", SessionId = sessionId.ToString(), AdvisorModel = advisor, RootBudget = budget },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);
        return (events, ledger, sessions, sessionId);
    }
}
