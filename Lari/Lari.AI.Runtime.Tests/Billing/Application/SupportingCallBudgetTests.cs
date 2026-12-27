using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Lari.AI.Runtime.Retrieval.Reranking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// The supporting model calls (query expansion, reranking, entity extraction, context summarization) pass the budget check
/// before the call; a used-up budget blocks them, and each caller degrades without failing the run or the document.
/// </summary>
public sealed class SupportingCallBudgetTests
{
    private const string Tenant = "t1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CountingChat : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "1,0")) { Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 2 } });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static async Task<(DefaultModelCallUsageRecorder Recorder, BudgetService Budgets, InMemoryEmbeddingUsageStore Ledger)> CreateAsync(
        decimal tokenLimit, long usedTokens = 0)
    {
        var budgets = new InMemoryBudgetStore();
        await budgets.UpsertAsync(
            new LariBudget(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Tokens, Limit: tokenLimit, Period: BudgetPeriod.Monthly), Ct);
        var ledger = new InMemoryEmbeddingUsageStore();
        if (usedTokens > 0)
        {
            await ledger.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, (int)usedTokens, Timestamp: DateTimeOffset.UtcNow), Ct);
        }

        var service = new BudgetService(budgets, ledger, usageCacheTtl: TimeSpan.Zero);
        var recorder = new DefaultModelCallUsageRecorder(UsageLedgerWriter.Over(ledger), budgets: service);
        return (recorder, service, ledger);
    }

    private static async Task<long> HeldAsync(BudgetService service)
        => await service.GetHeldTokensAsync((await service.GetStatusesAsync(Tenant, Ct)).Single().Budget, Ct);

    [Fact]
    public async Task AUsedUpBudgetBlocksTheCallBeforeItIsMade()
    {
        var (recorder, _, _) = await CreateAsync(tokenLimit: 100, usedTokens: 100);
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u1"));

        var blocked = await Assert.ThrowsAsync<SupportingCallBlockedException>(async () =>
            await recorder.BeginCallAsync(EmbeddingUsagePurpose.EntityExtraction, 10, Ct));

        Assert.Equal(EmbeddingUsagePurpose.EntityExtraction, blocked.Purpose);
    }

    [Fact]
    public async Task AnEstimateThatDoesNotFitBlocksTheCall()
    {
        var (recorder, service, _) = await CreateAsync(tokenLimit: 100, usedTokens: 60);
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u1"));

        await Assert.ThrowsAsync<SupportingCallBlockedException>(async () =>
            await recorder.BeginCallAsync(EmbeddingUsagePurpose.Reranking, 50, Ct));

        Assert.Equal(0, await HeldAsync(service));
    }

    [Fact]
    public async Task TheEstimateIsHeldUntilTheHoldIsDisposed()
    {
        var (recorder, service, _) = await CreateAsync(tokenLimit: 1_000);
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u1"));

        var hold = await recorder.BeginCallAsync(EmbeddingUsagePurpose.QueryExpansion, 300, Ct);
        Assert.Equal(300, await HeldAsync(service));

        await hold.DisposeAsync();
        Assert.Equal(0, await HeldAsync(service));
    }

    [Fact]
    public async Task ACliAttemptThatHoldsTheWholeHeadroomBlocksTheSupportingCallsOfTheSameBudget()
    {
        // The allowance of a CapFromBudget or gateway attempt without a profile cap is the whole headroom, so a
        // supporting call (a delegated child's search, a bridged tool's reranking) under the same budget has no room while the attempt runs.
        var (recorder, service, _) = await CreateAsync(tokenLimit: 5_000);
        var attempt = await service.ReserveUpToAsync(Tenant, "u1", null, 5_000, 1, TimeSpan.FromMinutes(12), Ct);
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u1"));

        await Assert.ThrowsAsync<SupportingCallBlockedException>(async () =>
            await recorder.BeginCallAsync(EmbeddingUsagePurpose.Reranking, 50, Ct));

        // Released once the attempt's usage is on the ledger, the room is back.
        await service.ReleaseReservationAsync(attempt, Ct);
        await using var hold = await recorder.BeginCallAsync(EmbeddingUsagePurpose.Reranking, 50, Ct);
    }

    [Fact]
    public async Task OutsideAScopeThereIsNoTenantAndNothingIsHeldOrBlocked()
    {
        var (recorder, service, _) = await CreateAsync(tokenLimit: 100, usedTokens: 100);

        var hold = await recorder.BeginCallAsync(EmbeddingUsagePurpose.EntityExtraction, 10, Ct);

        Assert.Same(IModelCallUsageRecorder.NoHold.Instance, hold);
        Assert.Equal(0, await HeldAsync(service));
    }

    [Fact]
    public async Task AFailingBudgetServiceNeverBlocksTheCall()
    {
        var recorder = new DefaultModelCallUsageRecorder(budgets: new FailingBudgetService());
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant));

        var hold = await recorder.BeginCallAsync(EmbeddingUsagePurpose.Reranking, 10, Ct);

        Assert.Same(IModelCallUsageRecorder.NoHold.Instance, hold);
    }

    [Fact]
    public async Task AFailingBudgetServiceBlocksTheCallWhenTheOptionAsksForIt()
    {
        var recorder = new DefaultModelCallUsageRecorder(
            budgets: new FailingBudgetService(),
            billingOptions: new BillingOptions(BlockSupportingCallsWhenBudgetCheckFails: true));
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant));

        var blocked = await Assert.ThrowsAsync<SupportingCallBlockedException>(async () =>
            await recorder.BeginCallAsync(EmbeddingUsagePurpose.Reranking, 10, Ct));

        Assert.Equal(EmbeddingUsagePurpose.Reranking, blocked.Purpose);
    }

    [Fact]
    public void TheBlockOnCheckFailureOptionIsOffByDefaultAndReadFromConfiguration()
    {
        Assert.False(new BillingOptions().BlockSupportingCallsWhenBudgetCheckFails);
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lari:Billing:BlockSupportingCallsWhenBudgetCheckFails"] = "true" })
            .Build();
        Assert.True(BillingOptions.FromConfiguration(config).BlockSupportingCallsWhenBudgetCheckFails);
    }

    [Fact]
    public async Task QueryExpansionWithAUsedUpBudgetSearchesTheQueryAsTyped()
    {
        var (recorder, _, _) = await CreateAsync(tokenLimit: 100, usedTokens: 100);
        var chat = new CountingChat();
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u1"));

        var queries = await new HydeQueryExpander(chat, recorder).ExpandAsync("refund policy", 3, Ct);

        Assert.Equal(["refund policy"], queries);
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task RerankingWithAUsedUpBudgetKeepsTheCandidateOrder()
    {
        var (recorder, _, _) = await CreateAsync(tokenLimit: 100, usedTokens: 100);
        var chat = new CountingChat();
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u1"));
        RankedResult[] candidates =
        [
            new("a", "first", 0.9, "vector", new Dictionary<string, object>()),
            new("b", "second", 0.8, "vector", new Dictionary<string, object>())
        ];

        var ranked = await new ChatModelReranker(chat, usageRecorder: recorder).RerankAsync("q", candidates, Ct);

        Assert.Equal(["a", "b"], ranked.Select(item => item.Id));
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task EntityExtractionWithAUsedUpBudgetIsBlockedBeforeTheModelIsCalled()
    {
        var (recorder, _, _) = await CreateAsync(tokenLimit: 100, usedTokens: 100);
        var chat = new CountingChat();
        var extractor = new ChatModelEntityExtractor(chat, usageRecorder: recorder);
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u1"));

        await Assert.ThrowsAsync<SupportingCallBlockedException>(async () =>
            await extractor.ExtractDocumentAsync([string.Concat(Enumerable.Repeat("Microsoft opened an office in Seattle last year with many people. ", 12))], Tenant, 2, Ct));

        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task ACallWithinTheBudgetIsMadeAndItsHoldGivesWayToTheRecordedUsage()
    {
        var (recorder, service, ledger) = await CreateAsync(tokenLimit: 100_000);
        var chat = new CountingChat();
        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(Tenant, "u1"));
        RankedResult[] candidates =
        [
            new("a", "first", 0.9, "vector", new Dictionary<string, object>()),
            new("b", "second", 0.8, "vector", new Dictionary<string, object>())
        ];

        await new ChatModelReranker(chat, usageRecorder: recorder).RerankAsync("q", candidates, Ct);

        Assert.Equal(1, chat.Calls);
        Assert.Equal(0, await HeldAsync(service));
        Assert.Equal(EmbeddingUsagePurpose.Reranking, Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Ct)).Purpose);
    }

    private sealed class FailingBudgetService : IBudgetService
    {
        public Task<BudgetStatus> GetStatusAsync(string tenantId, string? userId = null, string? agentId = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("budget store down");

        public Task<IReadOnlyList<BudgetStatus>> GetStatusesAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("budget store down");

        public Task ValidateAccessAsync(string tenantId, string? userId = null, string? agentId = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("budget store down");

        public ValueTask ValidateConversationUsageAsync(string tenantId, string? userId, string? agentId, int conversationTokens, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        public ValueTask ValidateEmbeddingUsageAsync(string tenantId, string? userId, string? agentId, int embeddingTokens, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        public ValueTask<BudgetReservation> ReserveTokensAsync(string tenantId, string? userId, string? agentId, long estimatedTokens, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("budget store down");

        public ValueTask<BudgetReservation> ReserveUpToAsync(string tenantId, string? userId, string? agentId, long requestedTokens, long minimumTokens, TimeSpan ttl, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        public ValueTask<GenerationBudgetReservation> ReserveUsdUpToAsync(string tenantId, string? userId, string? agentId, decimal requested, decimal minimum, TimeSpan ttl, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        public ValueTask ReleaseReservationAsync(BudgetReservation reservation, BudgetReleaseMode mode, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<GenerationBudgetReservation> ReserveGenerationCostAsync(string tenantId, string? userId, string? agentId, decimal projectedCost, string currency, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();

        public ValueTask ReleaseGenerationReservationAsync(GenerationBudgetReservation reservation, BudgetReleaseMode mode, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask ValidateGenerationUsageAsync(string tenantId, string? userId, string? agentId, decimal projectedCost, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException();
    }
}
