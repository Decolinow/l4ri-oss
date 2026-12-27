using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class BudgetTests
{
    [Fact]
    public async Task Store_EnforcesTenantScopeAndSupportsCrud()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var budget = new LariBudget(
            Guid.CreateVersion7(),
            "tenant-1",
            Limit: 50,
            Period: BudgetPeriod.Monthly);

        await store.UpsertAsync(budget, cancellationToken);

        Assert.Equal(
            budget,
            await store.GetAsync(budget.Id, "tenant-1", cancellationToken));
        Assert.Null(await store.GetAsync(budget.Id, "tenant-2", cancellationToken));
        Assert.False(await store.DeleteAsync(
            budget.Id,
            "tenant-2",
            cancellationToken));
        Assert.True(await store.DeleteAsync(
            budget.Id,
            "tenant-1",
            cancellationToken));
    }

    [Fact]
    public async Task ReserveTokens_HoldsTheEstimateUntilReleased()
    {
        // A call holds its estimate before it is made, so a second call cannot take the same room.
        var cancellationToken = TestContext.Current.CancellationToken;
        var service = await CreateTokenBudgetServiceAsync(limit: 100, cancellationToken);

        var first = await service.ReserveTokensAsync("tenant-1", "user-1", null, 60, cancellationToken);
        var refused = await Assert.ThrowsAsync<LariException>(
            () => service.ReserveTokensAsync("tenant-1", "user-1", null, 60, cancellationToken).AsTask());
        Assert.Equal(LariErrorCategory.BudgetExceeded, refused.Category);

        await service.ReleaseReservationAsync(first, cancellationToken);
        await service.ReleaseReservationAsync(first, cancellationToken);
        await service.ReserveTokensAsync("tenant-1", "user-1", null, 60, cancellationToken);
    }

    [Fact]
    public async Task ReserveTokens_ParallelCallsCannotTogetherExceedTheBudget()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var service = await CreateTokenBudgetServiceAsync(limit: 100, cancellationToken);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            try
            {
                await service.ReserveTokensAsync("tenant-1", "user-1", null, 30, cancellationToken);
                return true;
            }
            catch (LariException exception) when (exception.Category == LariErrorCategory.BudgetExceeded)
            {
                return false;
            }
        }));

        // 3 x 30 = 90 fits under 100; a fourth would reach 120.
        Assert.Equal(3, attempts.Count(admitted => admitted));
    }

    [Fact]
    public async Task ReserveTokens_OneTenantDoesNotBlockAnother()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new BudgetService(new GatedBudgetStore(new InMemoryBudgetStore(), "slow", release.Task));

        var slow = service.ReserveTokensAsync("slow", "user-1", null, 10, cancellationToken).AsTask();
        try
        {
            var other = await service.ReserveTokensAsync("tenant-1", "user-1", null, 10, cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

            Assert.Equal("tenant-1", other.TenantId);
        }
        finally
        {
            release.SetResult();
            await slow;
        }
    }

    [Fact]
    public async Task ReserveTokens_TwoServiceInstancesShareTheSameLimit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 100,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        // Two replicas of a host share one hold store: the check and the hold are one atomic operation of it.
        var holds = new InMemoryBudgetReservationStore();
        var first = new BudgetService(store, reservationStore: holds);
        var second = new BudgetService(store, reservationStore: holds);

        await first.ReserveTokensAsync("tenant-1", "user-1", null, 60, cancellationToken);

        await Assert.ThrowsAsync<LariException>(async () =>
            await second.ReserveTokensAsync("tenant-1", "user-1", null, 60, cancellationToken));
    }

    [Fact]
    public async Task ReserveGenerationCost_ParallelCallsCannotTogetherExceedTheBudget()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, _) = await CreateCurrencyBudgetWithGenerationsAsync(
            limit: 100, agentId: null, cancellationToken);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            try
            {
                await service.ReserveGenerationCostAsync("tenant-1", "user-1", null, 30m, "USD", cancellationToken);
                return true;
            }
            catch (LariException exception) when (exception.Category == LariErrorCategory.BudgetExceeded)
            {
                return false;
            }
        }));

        // 3 x 30 = 90 fits under 100; a fourth would reach 120.
        Assert.Equal(3, attempts.Count(admitted => admitted));
    }

    [Fact]
    public async Task ReserveGenerationCost_ChecksACurrencyBudgetEvenWhenATokenBudgetIsMoreRestrictive()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var generations = new InMemoryGenerationUsageStore();
        var service = new BudgetService(store, ledger, generations);
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens, Limit: 10, Period: BudgetPeriod.Monthly),
            cancellationToken);
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Currency, Limit: 100, Period: BudgetPeriod.Monthly),
            cancellationToken);
        // The token budget is at 90 percent; the currency budget is at 50 percent.
        await ledger.RecordAsync(ChatRow(tokens: 9), cancellationToken);
        await generations.RecordAsync(
            new GenerationUsageRecord(Guid.CreateVersion7(), "tenant-1", new GenerationUsageLineItem("image", "p", 1, 50m, 50m)),
            cancellationToken);

        var exception = await Assert.ThrowsAsync<LariException>(async () =>
            await service.ReserveGenerationCostAsync("tenant-1", "user-1", null, 60m, "USD", cancellationToken));

        Assert.Equal(LariErrorCategory.BudgetExceeded, exception.Category);
    }

    [Fact]
    public async Task ReleaseGenerationReservation_Twice_IsHarmless()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, _) = await CreateCurrencyBudgetWithGenerationsAsync(
            limit: 100, agentId: null, cancellationToken);
        var first = await service.ReserveGenerationCostAsync("tenant-1", "user-1", null, 60m, "USD", cancellationToken);

        await service.ReleaseGenerationReservationAsync(first, cancellationToken);
        await service.ReleaseGenerationReservationAsync(first, cancellationToken);

        // The release freed the hold exactly once: another 60 fits, a third does not.
        var second = await service.ReserveGenerationCostAsync("tenant-1", "user-1", null, 60m, "USD", cancellationToken);
        await Assert.ThrowsAsync<LariException>(async () =>
            await service.ReserveGenerationCostAsync("tenant-1", "user-1", null, 60m, "USD", cancellationToken));
        await service.ReleaseGenerationReservationAsync(second, cancellationToken);
    }

    /// <summary>A priced chat-completion row of the usage ledger, the unit the budgets are summed from.</summary>
    private static EmbeddingUsageRecord ChatRow(
        int tokens,
        decimal? cost = null,
        string? user = "user-1",
        string? agent = null,
        DateTimeOffset? at = null,
        string currency = "USD")
        => new(
            Guid.CreateVersion7(),
            "tenant-1",
            EmbeddingUsagePurpose.ChatCompletion,
            tokens,
            UserId: user,
            AgentId: agent,
            Cost: cost,
            Currency: currency,
            Timestamp: at ?? DateTimeOffset.UtcNow);

    private static async Task<BudgetService> CreateTokenBudgetServiceAsync(long limit, CancellationToken cancellationToken)
    {
        var store = new InMemoryBudgetStore();
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: limit,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        return new BudgetService(store);
    }

    [Fact]
    public async Task Service_BlocksExecutionWhenTokenBudgetIsExceeded()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, ledger);
        var budget = new LariBudget(
            Guid.CreateVersion7(),
            "tenant-1",
            LimitType: BudgetLimitType.Tokens,
            Limit: 100,
            Period: BudgetPeriod.Monthly);
        await store.UpsertAsync(budget, cancellationToken);
        await ledger.RecordAsync(ChatRow(tokens: 110), cancellationToken);

        var status = await service.GetStatusAsync(
            "tenant-1",
            "user-1",
            cancellationToken: cancellationToken);
        var exception = await Assert.ThrowsAsync<LariException>(
            () => service.ValidateAccessAsync(
                "tenant-1",
                "user-1",
                cancellationToken: cancellationToken));

        Assert.True(status.IsExceeded);
        Assert.Equal(110, status.CurrentUsage);
        Assert.Equal(LariErrorCategory.BudgetExceeded, exception.Category);
    }

    [Fact]
    public async Task Service_ZeroLimitBudget_BlocksAnySpend()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetService(store);
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", Limit: 0m, Period: BudgetPeriod.Monthly),
            cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", cancellationToken: cancellationToken);
        var exception = await Assert.ThrowsAsync<LariException>(
            () => service.ValidateAccessAsync("tenant-1", cancellationToken: cancellationToken));

        Assert.True(status.IsExceeded);
        Assert.Equal(LariErrorCategory.BudgetExceeded, exception.Category);
    }

    [Fact]
    public async Task Service_UnlimitedBudget_DoesNotBlockSpend()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetService(store);
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", Limit: 0m, Period: BudgetPeriod.Monthly, IsUnlimited: true),
            cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", cancellationToken: cancellationToken);
        await service.ValidateAccessAsync("tenant-1", cancellationToken: cancellationToken);

        Assert.False(status.IsExceeded);
    }

    [Fact]
    public async Task Service_AppliesUserBudgetOnlyToItsOwner()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetService(store);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                "user-1",
                BudgetLimitType.Tokens,
                Limit: 10),
            cancellationToken);

        var ownerStatus = await service.GetStatusAsync(
            "tenant-1",
            "user-1",
            cancellationToken: cancellationToken);
        var otherStatus = await service.GetStatusAsync(
            "tenant-1",
            "user-2",
            cancellationToken: cancellationToken);

        Assert.Equal(10, ownerStatus.Budget.Limit);
        Assert.Equal(decimal.MaxValue, otherStatus.Budget.Limit);
    }

    // embedding usage included in budget computation

    [Fact]
    public async Task Service_CurrencyBudgetIncludesEmbeddingCost()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var embeddings = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, embeddings);

        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", Limit: 100, Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddings.RecordAsync(ChatRow(tokens: 50, cost: 50m), cancellationToken);
        await embeddings.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-1",
                EmbeddingUsagePurpose.RagIngest,
                Tokens: 1000,
                Cost: 60m,
                Timestamp: DateTimeOffset.UtcNow),
            cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);

        Assert.True(status.IsExceeded);
        Assert.Equal(110m, status.CurrentUsage);
    }

    [Fact]
    public async Task Service_TokenBudgetIncludesEmbeddingTokens()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var embeddings = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, embeddings);

        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 100,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddings.RecordAsync(ChatRow(tokens: 50), cancellationToken);
        await embeddings.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-1",
                EmbeddingUsagePurpose.RagSearch,
                Tokens: 70,
                Timestamp: DateTimeOffset.UtcNow),
            cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);

        Assert.True(status.IsExceeded);
        Assert.Equal(120m, status.CurrentUsage);
    }

    [Fact]
    public async Task Service_EmbeddingUsageOutsideBudgetPeriod_IsIgnored()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var embeddings = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, embeddings);

        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 100,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddings.RecordAsync(ChatRow(tokens: 50), cancellationToken);
        await embeddings.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-1",
                EmbeddingUsagePurpose.Chunking,
                Tokens: 999,
                Timestamp: DateTimeOffset.UtcNow.AddMonths(-2)),
            cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);

        Assert.False(status.IsExceeded);
        Assert.Equal(50m, status.CurrentUsage);
    }

    [Fact]
    public async Task Service_UnpricedLedgerRowsAddTokensButNoCost()
    {
        // A row without a stored cost is unpriced: it is never priced later by chance (no read-time price).
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var embeddings = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, embeddings);
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", Limit: 0.01m, Period: BudgetPeriod.Monthly),
            cancellationToken);
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens, Limit: 1_000_000, Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddings.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-1",
                EmbeddingUsagePurpose.MemoryWrite,
                Tokens: 1_000_000,
                ModuleName: "openrouter",
                Model: "text-embedding-3-small",
                Timestamp: DateTimeOffset.UtcNow),
            cancellationToken);

        var statuses = await service.GetStatusesAsync("tenant-1", cancellationToken);

        Assert.Equal(0m, statuses.Single(status => status.Budget.LimitType == BudgetLimitType.Currency).CurrentUsage);
        Assert.Equal(1_000_000m, statuses.Single(status => status.Budget.LimitType == BudgetLimitType.Tokens).CurrentUsage);
    }

    [Fact]
    public async Task Service_CostCountsOnlyTowardABudgetOfItsOwnCurrency_AndTokensCountInEveryCurrency()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var embeddings = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, embeddings);
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Currency, Limit: 100, Currency: "EUR", Period: BudgetPeriod.Monthly),
            cancellationToken);
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens, Limit: 1000, Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddings.RecordAsync(ChatRow(tokens: 10, cost: 7m, currency: "USD"), cancellationToken);
        await embeddings.RecordAsync(ChatRow(tokens: 20, cost: 3m, currency: "EUR"), cancellationToken);

        var statuses = await service.GetStatusesAsync("tenant-1", cancellationToken);

        Assert.Equal(3m, statuses.Single(status => status.Budget.LimitType == BudgetLimitType.Currency).CurrentUsage);
        Assert.Equal(30m, statuses.Single(status => status.Budget.LimitType == BudgetLimitType.Tokens).CurrentUsage);
    }

    // per-conversation / per-embedding / total token limits

    [Fact]
    public async Task Service_PerConversationLimit_BlocksOverLimitSessions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetService(store);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 1000,
                MaxTokensPerConversation: 100),
            cancellationToken);

        await service.ValidateConversationUsageAsync("tenant-1", "user-1", null, 100, cancellationToken);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            service.ValidateConversationUsageAsync("tenant-1", "user-1", null, 101, cancellationToken).AsTask());

        Assert.Equal(LariErrorCategory.BudgetExceeded, exception.Category);
        Assert.Contains("Per-conversation", exception.Message);
    }

    [Fact]
    public async Task Service_PerEmbeddingLimit_BlocksOverLimitCalls()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetService(store);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 1000,
                MaxTokensPerEmbedding: 50),
            cancellationToken);

        await service.ValidateEmbeddingUsageAsync("tenant-1", null, null, 50, cancellationToken);

        var exception = await Assert.ThrowsAsync<LariException>(() =>
            service.ValidateEmbeddingUsageAsync("tenant-1", null, null, 51, cancellationToken).AsTask());

        Assert.Equal(LariErrorCategory.BudgetExceeded, exception.Category);
        Assert.Contains("Per-embedding", exception.Message);
    }

    [Theory]
    [InlineData("agent", "Scope: Agent")]
    [InlineData("user", "Scope: User")]
    [InlineData("tenant", "Scope: Tenant")]
    public async Task Service_PerConversationAndPerEmbeddingMessages_NameTheScopeOfTheBudgetThatRefused_NotOfTheCaller(string budgetScope, string expected)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetService(store);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                UserId: budgetScope == "user" ? "user-1" : null,
                AgentId: budgetScope == "agent" ? "agent-1" : null,
                LimitType: BudgetLimitType.Tokens,
                Limit: 1000,
                MaxTokensPerConversation: 100,
                MaxTokensPerEmbedding: 50),
            cancellationToken);

        // The caller is a user running the agent: the label must still come from the budget.
        var conversation = await Assert.ThrowsAsync<LariException>(() =>
            service.ValidateConversationUsageAsync("tenant-1", "user-1", "agent-1", 101, cancellationToken).AsTask());
        var embedding = await Assert.ThrowsAsync<LariException>(() =>
            service.ValidateEmbeddingUsageAsync("tenant-1", "user-1", "agent-1", 51, cancellationToken).AsTask());

        Assert.EndsWith(expected, conversation.Message);
        Assert.EndsWith(expected, embedding.Message);
    }

    [Fact]
    public async Task Tracker_EnforcesPerEmbeddingLimit_AfterRecordingTheSpentTokens()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var embeddings = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, embeddings);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 1000,
                MaxTokensPerEmbedding: 50),
            cancellationToken);
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(embeddings), service);

        await Assert.ThrowsAsync<LariException>(() =>
            tracker.TrackAsync(
                EmbeddingUsagePurpose.RagIngest,
                "tenant-1",
                51,
                cancellationToken: cancellationToken).AsTask());

        Assert.Equal(51, Assert.Single(await embeddings.ListAsync("tenant-1", cancellationToken: cancellationToken)).Tokens);
    }

    [Fact]
    public async Task Service_MaxTokensTotal_OverridesLegacyLimitForTokenBudgets()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, ledger);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 10,
                MaxTokensTotal: 50,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await ledger.RecordAsync(ChatRow(tokens: 50), cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);

        Assert.Equal(50, status.Budget.EffectiveTotalLimit);
        Assert.True(status.IsExceeded);
        Assert.Equal(50m, status.CurrentUsage);
        Assert.Equal(0, status.Remaining);
    }

    // per-agent budget scope

    [Fact]
    public async Task Service_AppliesAgentBudgetOnlyToItsAgent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetService(store);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 10,
                Period: BudgetPeriod.Monthly,
                AgentId: "agent-1"),
            cancellationToken);

        var ownerStatus = await service.GetStatusAsync(
            "tenant-1",
            "user-1",
            "agent-1",
            cancellationToken);
        var otherStatus = await service.GetStatusAsync(
            "tenant-1",
            "user-1",
            "agent-2",
            cancellationToken);

        Assert.Equal(10, ownerStatus.Budget.Limit);
        Assert.Equal(decimal.MaxValue, otherStatus.Budget.Limit);
    }

    // alert threshold

    [Fact]
    public async Task Service_ReportsAlertWhenThresholdCrossedButNotExceeded()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, ledger);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                Limit: 100,
                AlertThreshold: 0.8m,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await ledger.RecordAsync(ChatRow(tokens: 85, cost: 85m), cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);

        Assert.False(status.IsExceeded);
        Assert.True(status.IsAlert);
    }

    [Fact]
    public async Task Service_DoesNotAlertBelowThreshold()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, ledger);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                Limit: 100,
                AlertThreshold: 0.8m,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await ledger.RecordAsync(ChatRow(tokens: 50, cost: 50m), cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);

        Assert.False(status.IsExceeded);
        Assert.False(status.IsAlert);
    }

    [Fact]
    public async Task Service_AgentCurrencyBudgetCountsOnlyItsOwnGenerations()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, _) = await CreateCurrencyBudgetWithGenerationsAsync(
            limit: 10, agentId: "a1", cancellationToken, ("a2", 8m));

        var status = await service.GetStatusAsync("tenant-1", null, "a1", cancellationToken);

        Assert.Equal(0m, status.CurrentUsage);
    }

    [Fact]
    public async Task Service_TenantCurrencyBudgetStillCountsEveryGeneration()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, _) = await CreateCurrencyBudgetWithGenerationsAsync(
            limit: 10, agentId: null, cancellationToken, ("a2", 8m));

        var status = await service.GetStatusAsync("tenant-1", null, "a1", cancellationToken);

        Assert.Equal(8m, status.CurrentUsage);
    }

    [Fact]
    public async Task Service_CurrencyBudgetCountsGenerationsBeyondTheListLimit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (service, _) = await CreateCurrencyBudgetWithGenerationsAsync(
            limit: 10_000, agentId: null, cancellationToken,
            Enumerable.Range(0, 5_010).Select(_ => ((string?)null, 1m)).ToArray());

        var status = await service.GetStatusAsync("tenant-1", null, null, cancellationToken);

        Assert.Equal(5010m, status.CurrentUsage);
    }

    private static async Task<(BudgetService Service, InMemoryGenerationUsageStore Generations)> CreateCurrencyBudgetWithGenerationsAsync(
        decimal limit,
        string? agentId,
        CancellationToken cancellationToken,
        params (string? AgentId, decimal Cost)[] records)
    {
        var store = new InMemoryBudgetStore();
        var generations = new InMemoryGenerationUsageStore();
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Currency,
                Limit: limit,
                Period: BudgetPeriod.Monthly,
                AgentId: agentId),
            cancellationToken);
        foreach (var (recordAgentId, cost) in records)
        {
            await generations.RecordAsync(
                new GenerationUsageRecord(
                    Guid.CreateVersion7(),
                    "tenant-1",
                    new GenerationUsageLineItem("image", "p", 1, cost, cost),
                    AgentId: recordAgentId),
                cancellationToken);
        }

        return (new BudgetService(store, generationUsageStore: generations), generations);
    }

    // agent-scoped budgets count only that agent's sessions.

    [Fact]
    public async Task Service_AgentBudgetCountsOnlyItsOwnCalls()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, ledger);
        var agentA = AgentId.Create().Value.ToString();
        var agentB = AgentId.Create().Value.ToString();
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 10,
                Period: BudgetPeriod.Monthly,
                AgentId: agentA),
            cancellationToken);
        await ledger.RecordAsync(ChatRow(tokens: 6, agent: agentA), cancellationToken);
        await ledger.RecordAsync(ChatRow(tokens: 10, agent: agentB), cancellationToken);

        var status = await service.GetStatusAsync("tenant-1", "user-1", agentA, cancellationToken);

        Assert.Equal(6, status.CurrentUsage);
        Assert.False(status.IsExceeded);
    }

    // usage beyond the store's single-page limit is counted (paging).

    [Fact]
    public async Task Service_TokenBudgetCountsMoreLedgerRowsThanTheOldReadCap()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var service = new BudgetService(store, ledger);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 50_000,
                Period: BudgetPeriod.Monthly),
            cancellationToken);

        const int rows = 6_200;
        for (var i = 0; i < rows; i++)
        {
            await ledger.RecordAsync(ChatRow(tokens: 1), cancellationToken);
        }

        var status = await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);

        Assert.Equal(rows, status.CurrentUsage);
        Assert.False(status.IsExceeded);
    }

    [Fact]
    public async Task Service_StoreReadsPerCheckDoNotGrowWithRowCount()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        var smallCheckReads = await CountReadsOfWarmCheckAsync(rows: 3, cancellationToken);
        var largeCheckReads = await CountReadsOfWarmCheckAsync(rows: 1200, cancellationToken);

        Assert.Equal(smallCheckReads, largeCheckReads);
    }

    [Fact]
    public async Task Service_SeveralBudgetsShareOneUsageSnapshotPerCheck()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var inner = new InMemoryEmbeddingUsageStore();
        var counting = new CountingLedger(inner);
        var budgets = new InMemoryBudgetStore();
        var service = new BudgetService(budgets, counting);
        for (var i = 0; i < 4; i++)
        {
            await budgets.UpsertAsync(
                new LariBudget(
                    Guid.CreateVersion7(),
                    "tenant-1",
                    LimitType: BudgetLimitType.Tokens,
                    Limit: 100_000 + i,
                    Period: BudgetPeriod.Monthly),
                cancellationToken);
        }

        await inner.RecordAsync(ChatRow(tokens: 10), cancellationToken);

        var statuses = await service.GetStatusesAsync("tenant-1", cancellationToken);

        Assert.Equal(4, statuses.Count);
        Assert.All(statuses, status => Assert.Equal(10, status.CurrentUsage));
        // One sum of the settled part of the period and one of the recent rows, however many budgets share the period.
        Assert.Equal(2, counting.SumCalls);
    }

    private static async Task<int> CountReadsOfWarmCheckAsync(int rows, CancellationToken cancellationToken)
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var counting = new CountingLedger(inner);
        var budgets = new InMemoryBudgetStore();
        var service = new BudgetService(budgets, counting);
        await budgets.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 1_000_000,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        for (var i = 0; i < rows; i++)
        {
            await inner.RecordAsync(ChatRow(tokens: 1), cancellationToken);
        }

        // The first check may have to read the store; the second is what a
        // busy tenant pays on every request.
        await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);
        var before = counting.TotalCalls;
        await service.GetStatusAsync("tenant-1", "user-1", cancellationToken: cancellationToken);
        return counting.TotalCalls - before;
    }

    private sealed class GatedBudgetStore(IBudgetStore inner, string gatedTenantId, Task gate) : IBudgetStore
    {
        public ValueTask<LariBudget?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.GetAsync(id, tenantId, cancellationToken);

        public async ValueTask<IReadOnlyList<LariBudget>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            if (string.Equals(tenantId, gatedTenantId, StringComparison.Ordinal))
            {
                await gate;
            }

            return await inner.ListAsync(tenantId, cancellationToken);
        }

        public ValueTask UpsertAsync(LariBudget budget, CancellationToken cancellationToken = default)
            => inner.UpsertAsync(budget, cancellationToken);

        public ValueTask<bool> DeleteAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(id, tenantId, cancellationToken);
    }

    /// <summary>Counts the reads a budget check makes of the ledger, whichever member it uses.</summary>
    private sealed class CountingLedger(IEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        public int SumCalls { get; private set; }

        public int TotalCalls { get; private set; }

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
            => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId,
            string? userId = null,
            string? agentId = null,
            DateTimeOffset? since = null,
            DateTimeOffset? until = null,
            int limit = 5000,
            CancellationToken cancellationToken = default)
        {
            TotalCalls++;
            return inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);
        }

        public ValueTask<IReadOnlyList<UsageLedgerTotal>> SumAsync(
            string tenantId,
            DateTimeOffset? since = null,
            DateTimeOffset? untilExclusive = null,
            CancellationToken cancellationToken = default)
        {
            SumCalls++;
            TotalCalls++;
            return inner.SumAsync(tenantId, since, untilExclusive, cancellationToken);
        }
    }
}
