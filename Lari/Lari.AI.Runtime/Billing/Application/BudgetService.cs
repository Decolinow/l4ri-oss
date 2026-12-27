using Lari.AI.Core.Identity.Configuration;
using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Evaluates budgets against recorded usage.
/// <para>
/// Usage is read from the usage ledger and the generation rows only (never from sessions): the stores sum it themselves per
/// user, agent and currency, with no row limit, and the snapshot is cached per tenant and period for <c>usageCacheTtl</c>, so a
/// check reads the stores once per tenant and period instead of once per budget per check. A chat call counts in the period of the
/// call, the moment its ledger row is written. Consequence: a budget check can lag recorded usage by up to the TTL.
/// When rollups are on, the clean rolled days of the period come from the rollup store and only the tail (today, the grace window, the
/// days not rolled yet or marked dirty) is summed by the stores, so a check does not aggregate the whole period again.
/// The part of a period that is settled (before the last full hour, with a quarter of an hour of grace) is summed once and kept for
/// <c>settledUsageTtl</c>, so a fresh read, as a reservation makes, sums only the recent rows. A row written late with an old time, or a
/// repriced one, is counted when that total expires.
/// <see cref="InvalidateUsage"/> drops everything cached for a tenant, for a writer that wants the next check to see its own write.
/// </para>
/// <para>
/// The holds of calls in flight live in an <see cref="IBudgetReservationStore"/> shared by the replicas of a host: the budget check and the
/// hold are one atomic operation of that store (committed usage is read fresh just before, headroom is limit minus committed usage). The
/// hold is released after the usage is on the ledger, so a parallel call never sees a budget that is spent but neither held nor recorded.
/// </para>
/// </summary>
public sealed class BudgetService : IBudgetService
{
    private static readonly TimeSpan DefaultUsageCacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultSettledUsageTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SettlingGrace = TimeSpan.FromMinutes(15);
    private const int MaxCachedSnapshots = 256;

    private readonly IBudgetStore _budgetStore;
    private readonly IEmbeddingUsageStore? _embeddingUsageStore;
    private readonly IGenerationUsageStore? _generationUsageStore;
    private readonly IUsageRollupStore? _rollupStore;
    private readonly UsageAnalyticsOptions _analytics;
    private readonly TimeSpan _usageCacheTtl;
    private readonly TimeSpan _settledUsageTtl;
    private readonly ConcurrentDictionary<(string TenantId, DateTimeOffset? Since), SettledUsage> _settledCache = new();
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<(string TenantId, DateTimeOffset? Since), CachedUsage> _usageCache = new();
    private readonly IBudgetReservationStore _holds;
    private readonly BudgetHoldOptions _holdOptions;
    private readonly ISystemSettingsStore? _settings;
    private readonly ConcurrentDictionary<string, (TimeZoneInfo Zone, DateTimeOffset ExpiresAt)> _zones = new(StringComparer.Ordinal);
    private static readonly TimeSpan ZoneCacheTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Creates the service. The usage snapshot of a tenant and period is cached for <paramref name="usageCacheTtl"/>, default 5 seconds.
    /// The total of the settled part of a period is kept for <paramref name="settledUsageTtl"/>, default 60 seconds, and not at all when
    /// <paramref name="usageCacheTtl"/> is zero.
    /// </summary>
    public BudgetService(
        IBudgetStore budgetStore,
        IEmbeddingUsageStore? embeddingUsageStore = null,
        IGenerationUsageStore? generationUsageStore = null,
        TimeSpan? usageCacheTtl = null,
        TimeProvider? clock = null,
        IUsageRollupStore? rollupStore = null,
        UsageAnalyticsOptions? analyticsOptions = null,
        IBudgetReservationStore? reservationStore = null,
        BudgetHoldOptions? holdOptions = null,
        ISystemSettingsStore? systemSettings = null,
        TimeSpan? settledUsageTtl = null)
    {
        _settings = systemSettings;
        _budgetStore = budgetStore;
        _embeddingUsageStore = embeddingUsageStore;
        _generationUsageStore = generationUsageStore;
        _rollupStore = rollupStore;
        _analytics = analyticsOptions ?? new UsageAnalyticsOptions();
        _usageCacheTtl = usageCacheTtl ?? DefaultUsageCacheTtl;
        if (_usageCacheTtl < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(usageCacheTtl), "The usage cache TTL cannot be negative.");
        }

        _settledUsageTtl = settledUsageTtl ?? (_usageCacheTtl == TimeSpan.Zero ? TimeSpan.Zero : DefaultSettledUsageTtl);
        if (_settledUsageTtl < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(settledUsageTtl), "The settled usage TTL cannot be negative.");
        }

        _clock = clock ?? TimeProvider.System;
        _holdOptions = (holdOptions ?? new BudgetHoldOptions()).Validate();
        _holds = reservationStore ?? new InMemoryBudgetReservationStore(_clock, _holdOptions.MaxPerTenant);
    }

    /// <inheritdoc />
    public async Task<BudgetStatus> GetStatusAsync(string tenantId, string? userId = null, string? agentId = null, CancellationToken cancellationToken = default)
    {
        var budgets = await _budgetStore.ListAsync(tenantId, cancellationToken);
        var activeBudgets = budgets
            .Where(budget =>
                budget.IsActive
                && (budget.UserId is null
                    || budget.UserId.Equals(userId, StringComparison.Ordinal))
                && (budget.AgentId is null
                    || budget.AgentId.Equals(agentId, StringComparison.Ordinal)))
            .ToList();

        if (!activeBudgets.Any())
        {
            return new BudgetStatus(new LariBudget(Guid.Empty, tenantId, userId, Limit: decimal.MaxValue, AgentId: agentId, IsUnlimited: true), 0, false);
        }

        BudgetStatus? mostRestrictive = null;

        foreach (var budget in activeBudgets)
        {
            var status = await CalculateStatusAsync(budget, cancellationToken);
            if (mostRestrictive == null || (status.IsExceeded && !mostRestrictive.IsExceeded) || status.UsagePercentage > mostRestrictive.UsagePercentage)
            {
                mostRestrictive = status;
            }
        }

        return mostRestrictive!;
    }

    /// <inheritdoc />
    public async ValueTask<decimal?> GetUsageAsync(LariBudget budget, CancellationToken cancellationToken = default)
        => (await CalculateStatusAsync(budget, cancellationToken)).CurrentUsage;

    /// <inheritdoc />
    public async ValueTask<BudgetHeadroom> GetHeadroomAsync(
        string tenantId, string? userId, string? agentId, CancellationToken cancellationToken = default)
    {
        // Read usage fresh, as a reservation does: a cached snapshot can miss attempts that finished moments ago and overstate the room.
        DropRecentUsage(tenantId);
        var statuses = await GetStatusesAsync(tenantId, cancellationToken);
        var now = _clock.GetUtcNow();
        var heldTokens = new Dictionary<Guid, long>();
        var heldUsd = new Dictionary<Guid, decimal>();
        foreach (var status in statuses)
        {
            var budget = status.Budget;
            if (!budget.IsActive || budget.IsUnlimited)
            {
                continue;
            }

            if (budget.LimitType == BudgetLimitType.Tokens)
            {
                heldTokens[budget.Id] = (long)await _holds.SumLiveAsync(
                    tenantId, budget.UserId, budget.AgentId, BudgetHoldUnit.Tokens, string.Empty, now, cancellationToken).ConfigureAwait(false);
            }
            else if (string.Equals(budget.Currency, "USD", StringComparison.OrdinalIgnoreCase))
            {
                heldUsd[budget.Id] = await _holds.SumLiveAsync(
                    tenantId, budget.UserId, budget.AgentId, BudgetHoldUnit.Currency, "USD", now, cancellationToken).ConfigureAwait(false);
            }
        }

        return BudgetHeadroom.From(statuses, userId, agentId, budget => heldTokens.GetValueOrDefault(budget.Id), budget => heldUsd.GetValueOrDefault(budget.Id));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BudgetStatus>> GetStatusesAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var budgets = await _budgetStore.ListAsync(tenantId, cancellationToken);
        var activeBudgets = budgets.Where(budget => budget.IsActive).ToList();

        var statuses = new List<BudgetStatus>(activeBudgets.Count);
        foreach (var budget in activeBudgets)
        {
            statuses.Add(await CalculateStatusAsync(budget, cancellationToken));
        }

        return statuses;
    }

    /// <inheritdoc />
    public async Task ValidateAccessAsync(string tenantId, string? userId = null, string? agentId = null, CancellationToken cancellationToken = default)
    {
        var status = await GetStatusAsync(tenantId, userId, agentId, cancellationToken);
        if (status.IsExceeded)
        {
            throw new LariException(LariErrorCategory.BudgetExceeded,
                $"Budget exceeded for {status.Budget.LimitType}. Limit: {status.Budget.EffectiveTotalLimit}, Current: {status.CurrentUsage}. Scope: {ScopeName(status.Budget)}");
        }
    }

    /// <inheritdoc />
    public async ValueTask ValidateConversationUsageAsync(
        string tenantId,
        string? userId,
        string? agentId,
        int conversationTokens,
        CancellationToken cancellationToken = default)
    {
        var budgets = await _budgetStore.ListAsync(tenantId, cancellationToken);
        foreach (var budget in budgets
            .Where(budget =>
                budget.IsActive
                && budget.LimitType == BudgetLimitType.Tokens
                && (budget.UserId is null
                    || budget.UserId.Equals(userId, StringComparison.Ordinal))
                && (budget.AgentId is null
                    || budget.AgentId.Equals(agentId, StringComparison.Ordinal))
                && budget.MaxTokensPerConversation is { } limit
                && conversationTokens > limit))
        {
            throw new LariException(LariErrorCategory.BudgetExceeded,
                $"Per-conversation token limit exceeded. Limit: {budget.MaxTokensPerConversation}, Current: {conversationTokens}. Scope: {ScopeName(budget)}");
        }
    }

    /// <inheritdoc />
    public async ValueTask ValidateEmbeddingUsageAsync(
        string tenantId,
        string? userId,
        string? agentId,
        int embeddingTokens,
        CancellationToken cancellationToken = default)
    {
        var budgets = await _budgetStore.ListAsync(tenantId, cancellationToken);
        foreach (var budget in budgets
            .Where(budget =>
                budget.IsActive
                && budget.LimitType == BudgetLimitType.Tokens
                && (budget.UserId is null
                    || budget.UserId.Equals(userId, StringComparison.Ordinal))
                && (budget.AgentId is null
                    || budget.AgentId.Equals(agentId, StringComparison.Ordinal))
                && budget.MaxTokensPerEmbedding is { } limit
                && embeddingTokens > limit))
        {
            throw new LariException(LariErrorCategory.BudgetExceeded,
                $"Per-embedding token limit exceeded. Limit: {budget.MaxTokensPerEmbedding}, Current: {embeddingTokens}. Scope: {ScopeName(budget)}");
        }
    }

    /// <inheritdoc />
    public async ValueTask ValidateGenerationUsageAsync(
        string tenantId,
        string? userId,
        string? agentId,
        decimal projectedCost,
        CancellationToken cancellationToken = default)
    {
        if (projectedCost <= 0)
        {
            return;
        }

        await CheckGenerationBudgetsAsync(tenantId, userId, agentId, projectedCost, currency: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Checks every active currency budget that applies to the caller (every currency when <paramref name="currency"/>
    /// is null) against committed spend, outstanding generation holds and the projection. It does not take a hold.
    /// </summary>
    private async ValueTask CheckGenerationBudgetsAsync(
        string tenantId,
        string? userId,
        string? agentId,
        decimal projectedCost,
        string? currency,
        CancellationToken cancellationToken)
    {
        if (projectedCost <= 0)
        {
            return;
        }

        var budgets = await _budgetStore.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        foreach (var budget in budgets.Where(budget =>
            budget.IsActive
            && !budget.IsUnlimited
            && budget.LimitType == BudgetLimitType.Currency
            && AppliesTo(budget, userId, agentId)
            && (currency is null || string.Equals(budget.Currency, currency, StringComparison.OrdinalIgnoreCase))))
        {
            var status = await CalculateStatusAsync(budget, cancellationToken).ConfigureAwait(false);
            var held = await _holds.SumLiveAsync(
                tenantId, budget.UserId, budget.AgentId, BudgetHoldUnit.Currency, budget.Currency, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (status.CurrentUsage + held + projectedCost > budget.EffectiveTotalLimit)
            {
                throw new LariException(LariErrorCategory.BudgetExceeded,
                    $"Generation cost would exceed the currency budget. Limit: {budget.EffectiveTotalLimit}, Current: {status.CurrentUsage}, Held: {held}, Projected: {projectedCost}.");
            }
        }
    }

    // ---- Holds ---------------------------------------------------------------------------------------------------------------------

    private sealed record HoldScope(LariBudget Budget, decimal Used);

    private sealed record HoldAttempt(BudgetHold Hold, BudgetHoldResult Result, IReadOnlyList<HoldScope> Scope, bool Stored);

    /// <summary>
    /// The one place a hold is taken: reads committed usage fresh, builds one constraint per applicable budget (headroom = effective limit
    /// minus committed usage) and hands the hold and the constraints to the store, which decides atomically. With no applicable budget nothing
    /// is stored (nothing could ever count the hold) and the attempt is accepted.
    /// </summary>
    private async ValueTask<HoldAttempt> TryTakeHoldAsync(
        string tenantId,
        string? userId,
        string? agentId,
        BudgetHoldUnit unit,
        string currency,
        decimal amount,
        decimal minimum,
        BudgetHoldMode mode,
        TimeSpan ttl,
        CancellationToken cancellationToken)
    {
        // Read usage fresh: a cached snapshot can miss calls that finished moments ago.
        DropRecentUsage(tenantId);
        var normalizedCurrency = BudgetHoldEvaluator.NormalizeCurrency(unit, currency);
        var budgets = await _budgetStore.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        var scope = new List<HoldScope>();
        var constraints = new List<BudgetHoldConstraint>();
        foreach (var budget in budgets.Where(budget =>
            budget.IsActive
            && !budget.IsUnlimited
            && AppliesTo(budget, userId, agentId)
            && (unit == BudgetHoldUnit.Tokens
                ? budget.LimitType == BudgetLimitType.Tokens
                : budget.LimitType == BudgetLimitType.Currency
                    && string.Equals(budget.Currency, normalizedCurrency, StringComparison.OrdinalIgnoreCase))))
        {
            var status = await CalculateStatusAsync(budget, cancellationToken).ConfigureAwait(false);
            scope.Add(new HoldScope(budget, status.CurrentUsage));
            constraints.Add(new BudgetHoldConstraint(budget.UserId, budget.AgentId, budget.EffectiveTotalLimit - status.CurrentUsage));
        }

        var hold = new BudgetHold(Guid.NewGuid(), tenantId, userId, agentId, unit, normalizedCurrency, amount, _clock.GetUtcNow() + ttl);
        if (constraints.Count == 0)
        {
            return new HoldAttempt(hold, new BudgetHoldResult(true, amount, null, 0m), scope, Stored: false);
        }

        var result = await _holds.TryHoldAsync(hold, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
        if (result.Accepted)
        {
            LariDiagnostics.RecordHoldTaken();
        }
        else
        {
            LariDiagnostics.RecordBudgetHoldRefused(unit == BudgetHoldUnit.Tokens ? "tokens" : "currency");
        }

        return new HoldAttempt(hold, result, scope, Stored: result.Accepted);
    }

    /// <summary>
    /// When the room left after the hold is under <see cref="BudgetHoldOptions.VerifyBandPercent"/> of a limit, reads committed usage once more:
    /// the first read can be stale by one round trip (another replica may have committed usage and released its hold in between), and
    /// "commit first, release after" makes that usage visible to a read made after our hold is stored. Over the limit the hold is dropped
    /// and the call refused. Far from the limit no race can cross it and the read is skipped.
    /// </summary>
    private async ValueTask VerifyNearLimitAsync(
        HoldAttempt attempt, string tenantId, CancellationToken cancellationToken)
    {
        if (!attempt.Stored
            || _holdOptions.VerifyBandPercent <= 0
            || attempt.Result.RoomAfter is not { } room
            || attempt.Scope.Count == 0
            || room >= attempt.Scope.Max(item => item.Budget.EffectiveTotalLimit) * _holdOptions.VerifyBandPercent / 100m)
        {
            return;
        }

        DropRecentUsage(tenantId);
        foreach (var item in attempt.Scope)
        {
            var status = await CalculateStatusAsync(item.Budget, cancellationToken).ConfigureAwait(false);
            var held = await _holds.SumLiveAsync(
                tenantId, item.Budget.UserId, item.Budget.AgentId, attempt.Hold.Unit, attempt.Hold.Currency, _clock.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
            if (status.CurrentUsage + held > item.Budget.EffectiveTotalLimit)
            {
                await _holds.ReleaseAsync(tenantId, attempt.Hold.Id, CancellationToken.None).ConfigureAwait(false);
                LariDiagnostics.RecordHoldReleased();
                LariDiagnostics.BudgetHoldsVerifyRefusedCounter.Add(1);
                LariDiagnostics.RecordBudgetHoldRefused(attempt.Hold.Unit == BudgetHoldUnit.Tokens ? "tokens" : "currency");
                throw attempt.Hold.Unit == BudgetHoldUnit.Tokens
                    ? TokenRefusal(item.Budget, status.CurrentUsage, Math.Max(0m, held - attempt.Result.Granted), (long)attempt.Result.Granted)
                    : CurrencyRefusal(item.Budget, status.CurrentUsage, Math.Max(0m, held - attempt.Result.Granted), attempt.Result.Granted);
            }
        }
    }

    private static LariException TokenRefusal(LariBudget budget, decimal used, decimal held, long estimatedTokens)
    {
        var remaining = Math.Max(0m, budget.EffectiveTotalLimit - used - held);
        return new LariException(LariErrorCategory.BudgetExceeded,
            $"Token budget limit exceeded before the model call (pre-flight check): the call is not sent because the used tokens plus the estimated size of the call would cross the limit. Limit: {budget.EffectiveTotalLimit:0.##}, Used: {used:0.##}, Held: {(long)held}, Estimated call size: {estimatedTokens}, Remaining: {remaining:0.##}. Scope: {ScopeName(budget)}.");
    }

    private static LariException CurrencyRefusal(LariBudget budget, decimal used, decimal held, decimal projected)
        => new(LariErrorCategory.BudgetExceeded,
            $"Generation cost would exceed the currency budget. Limit: {budget.EffectiveTotalLimit}, Current: {used}, Held: {held}, Projected: {projected}.");

    /// <inheritdoc />
    /// <remarks>
    /// The check and the hold are one atomic operation of the shared hold store, so concurrent calls on any replica cannot both pass
    /// against the same remaining budget.
    /// </remarks>
    public async ValueTask<GenerationBudgetReservation> ReserveGenerationCostAsync(
        string tenantId,
        string? userId,
        string? agentId,
        decimal projectedCost,
        string currency,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(projectedCost);
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);

        if (projectedCost <= 0)
        {
            // Nothing is projected, so nothing is checked and nothing is held.
            return new GenerationBudgetReservation(Guid.NewGuid(), tenantId, userId, agentId, projectedCost, currency);
        }

        var attempt = await TryTakeHoldAsync(
            tenantId, userId, agentId, BudgetHoldUnit.Currency, currency, projectedCost, projectedCost, BudgetHoldMode.Exact, _holdOptions.Ttl, cancellationToken)
            .ConfigureAwait(false);
        if (!attempt.Result.Accepted)
        {
            var failed = attempt.Scope[attempt.Result.FailedConstraint ?? 0];
            throw CurrencyRefusal(failed.Budget, failed.Used, attempt.Result.HeldAtDecision, projectedCost);
        }

        await VerifyNearLimitAsync(attempt, tenantId, cancellationToken).ConfigureAwait(false);
        return new GenerationBudgetReservation(
            attempt.Hold.Id, tenantId, userId, agentId, attempt.Result.Granted, currency, attempt.Stored ? attempt.Hold.ExpiresAt : null);
    }

    /// <inheritdoc />
    public async ValueTask<GenerationBudgetReservation> ReserveUsdUpToAsync(
        string tenantId,
        string? userId,
        string? agentId,
        decimal requested,
        decimal minimum,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requested);
        ArgumentOutOfRangeException.ThrowIfNegative(minimum);
        var attempt = await TryTakeHoldAsync(
            tenantId, userId, agentId, BudgetHoldUnit.Currency, "USD", requested, minimum, BudgetHoldMode.UpTo, ttl, cancellationToken).ConfigureAwait(false);
        if (!attempt.Result.Accepted)
        {
            var failed = attempt.Scope[attempt.Result.FailedConstraint ?? 0];
            throw new LariException(LariErrorCategory.BudgetExceeded,
                $"The remaining USD budget is below the {minimum:0.####} USD this call needs. Limit: {failed.Budget.EffectiveTotalLimit}, Current: {failed.Used}, Held: {attempt.Result.HeldAtDecision}. Scope: {ScopeName(failed.Budget)}.");
        }

        await VerifyNearLimitAsync(attempt, tenantId, cancellationToken).ConfigureAwait(false);
        return new GenerationBudgetReservation(
            attempt.Hold.Id, tenantId, userId, agentId, attempt.Result.Granted, "USD", attempt.Stored ? attempt.Hold.ExpiresAt : null);
    }

    /// <inheritdoc />
    public async ValueTask ReleaseGenerationReservationAsync(
        GenerationBudgetReservation reservation,
        BudgetReleaseMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        await ReleaseHoldAsync(reservation.TenantId, reservation.Id, reservation.ExpiresAt, mode, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ReleaseGenerationReservationAsync(GenerationBudgetReservation, BudgetReleaseMode, CancellationToken)" />
    public ValueTask ReleaseGenerationReservationAsync(
        GenerationBudgetReservation reservation,
        CancellationToken cancellationToken = default)
        => ReleaseGenerationReservationAsync(reservation, BudgetReleaseMode.Committed, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<BudgetReservation> ReserveTokensAsync(
        string tenantId,
        string? userId,
        string? agentId,
        long estimatedTokens,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(estimatedTokens);

        var attempt = await TryTakeHoldAsync(
            tenantId, userId, agentId, BudgetHoldUnit.Tokens, string.Empty, estimatedTokens, estimatedTokens, BudgetHoldMode.Exact, _holdOptions.Ttl, cancellationToken)
            .ConfigureAwait(false);
        if (!attempt.Result.Accepted)
        {
            var failed = attempt.Scope[attempt.Result.FailedConstraint ?? 0];
            throw TokenRefusal(failed.Budget, failed.Used, attempt.Result.HeldAtDecision, estimatedTokens);
        }

        await VerifyNearLimitAsync(attempt, tenantId, cancellationToken).ConfigureAwait(false);
        return new BudgetReservation(
            attempt.Hold.Id, tenantId, userId, agentId, estimatedTokens, attempt.Stored ? attempt.Hold.ExpiresAt : null);
    }

    /// <inheritdoc />
    public async ValueTask<BudgetReservation> ReserveUpToAsync(
        string tenantId,
        string? userId,
        string? agentId,
        long requestedTokens,
        long minimumTokens,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requestedTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(minimumTokens);
        var attempt = await TryTakeHoldAsync(
            tenantId, userId, agentId, BudgetHoldUnit.Tokens, string.Empty, requestedTokens, minimumTokens, BudgetHoldMode.UpTo, ttl, cancellationToken)
            .ConfigureAwait(false);
        if (!attempt.Result.Accepted)
        {
            var failed = attempt.Scope[attempt.Result.FailedConstraint ?? 0];
            var remaining = Math.Max(0m, failed.Budget.EffectiveTotalLimit - failed.Used - attempt.Result.HeldAtDecision);
            throw new LariException(LariErrorCategory.BudgetExceeded,
                $"The remaining token budget leaves no room for this run. Limit: {failed.Budget.EffectiveTotalLimit:0.##}, Used: {failed.Used:0.##}, Held: {(long)attempt.Result.HeldAtDecision}, Needed at least: {minimumTokens}, Remaining: {remaining:0.##}. Scope: {ScopeName(failed.Budget)}.");
        }

        await VerifyNearLimitAsync(attempt, tenantId, cancellationToken).ConfigureAwait(false);
        return new BudgetReservation(
            attempt.Hold.Id, tenantId, userId, agentId, (long)Math.Floor(attempt.Result.Granted), attempt.Stored ? attempt.Hold.ExpiresAt : null);
    }

    /// <inheritdoc />
    public async ValueTask ReleaseReservationAsync(
        BudgetReservation reservation, BudgetReleaseMode mode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        await ReleaseHoldAsync(reservation.TenantId, reservation.Id, reservation.ExpiresAt, mode, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ReleaseReservationAsync(BudgetReservation, BudgetReleaseMode, CancellationToken)" />
    public ValueTask ReleaseReservationAsync(BudgetReservation reservation, CancellationToken cancellationToken = default)
        => ReleaseReservationAsync(reservation, BudgetReleaseMode.Committed, cancellationToken);

    /// <summary>
    /// A hold the store never saw (no budget applied) has no expiry and needs nothing. Otherwise the hold is dropped, or with
    /// <see cref="BudgetReleaseMode.KeepUntilExpiry"/> extended by <see cref="BudgetHoldOptions.OutboxHold"/> so the budget does not forget a
    /// call that was charged but is not readable on the ledger yet (the outbox replay needs not know about the hold: it lapses by itself).
    /// </summary>
    private async ValueTask ReleaseHoldAsync(
        string tenantId, Guid holdId, DateTimeOffset? expiresAt, BudgetReleaseMode mode, CancellationToken cancellationToken)
    {
        if (expiresAt is null)
        {
            return;
        }

        LariDiagnostics.RecordHoldReleased();
        if (mode == BudgetReleaseMode.KeepUntilExpiry)
        {
            await _holds.ExtendAsync(tenantId, holdId, _clock.GetUtcNow() + _holdOptions.OutboxHold, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _holds.ReleaseAsync(tenantId, holdId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<long> GetHeldTokensAsync(LariBudget budget, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        return (long)await _holds.SumLiveAsync(
            budget.TenantId ?? string.Empty, budget.UserId, budget.AgentId, BudgetHoldUnit.Tokens, string.Empty, _clock.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<decimal> GetHeldAmountAsync(LariBudget budget, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        return await _holds.SumLiveAsync(
            budget.TenantId ?? string.Empty, budget.UserId, budget.AgentId, BudgetHoldUnit.Currency, budget.Currency, _clock.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);
    }

    internal static string ScopeName(LariBudget budget)
        => budget.UserId is not null ? "User" : budget.AgentId is not null ? "Agent" : "Tenant";

    private static bool AppliesTo(LariBudget budget, string? userId, string? agentId)
        => (budget.UserId is null || budget.UserId.Equals(userId, StringComparison.Ordinal))
            && (budget.AgentId is null || budget.AgentId.Equals(agentId, StringComparison.Ordinal));

    /// <summary>
    /// Drops the cached usage snapshots of <paramref name="tenantId"/> so the next
    /// check reads the usage stores again.
    /// </summary>
    public void InvalidateUsage(string tenantId)
    {
        foreach (var key in _settledCache.Keys.Where(key => string.Equals(key.TenantId, tenantId, StringComparison.Ordinal)))
        {
            _settledCache.TryRemove(key, out _);
        }

        DropRecentUsage(tenantId);
    }

    /// <summary>Drops the snapshots but keeps the settled totals: the next check sums the recent rows again.</summary>
    internal void DropRecentUsage(string tenantId)
    {
        foreach (var key in _usageCache.Keys.Where(key => string.Equals(key.TenantId, tenantId, StringComparison.Ordinal)))
        {
            _usageCache.TryRemove(key, out _);
        }
    }

    private async Task<BudgetStatus> CalculateStatusAsync(LariBudget budget, CancellationToken cancellationToken)
    {
        var zone = await ZoneOfAsync(budget.TenantId!, cancellationToken).ConfigureAwait(false);
        var since = BudgetPeriodCalculator.GetPeriodStartDate(budget.Period, _clock.GetUtcNow(), zone);
        var usage = await GetTenantUsageAsync(budget.TenantId!, since, cancellationToken);
        var currentUsage = SumForBudget(budget, usage);

        return new BudgetStatus(budget, currentUsage, budget.IsLimitExceeded(currentUsage));
    }

    /// <summary>
    /// The time zone of the tenant's presentation settings, which fixes when a daily, weekly or monthly budget turns over.
    /// <see cref="SpendCalendar.Zone"/> when the host has no settings store, the tenant kept the default, or the store fails. Cached for a few minutes.
    /// </summary>
    private async ValueTask<TimeZoneInfo> ZoneOfAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (_settings is null)
        {
            return SpendCalendar.Zone;
        }

        var now = _clock.GetUtcNow();
        if (_zones.TryGetValue(tenantId, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Zone;
        }

        var zone = SpendCalendar.Zone;
        try
        {
            var settings = await _settings.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
            if (settings.Presentation.TimeZone != TenantPresentationSettings.DefaultTimeZone)
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(settings.Presentation.TimeZone);
            }
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException or InvalidOperationException)
        {
            // A zone the host cannot resolve keeps the budget on the default zone rather than failing every check.
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A settings store that is down keeps the budget on the default zone for this check, and is asked again at the next one.
            return SpendCalendar.Zone;
        }

        if (_zones.Count >= MaxCachedSnapshots) _zones.Clear();
        _zones[tenantId] = (zone, now + ZoneCacheTtl);
        return zone;
    }

    private static decimal SumForBudget(LariBudget budget, TenantUsageSnapshot usage)
    {
        var tokenLimit = budget.LimitType == BudgetLimitType.Tokens;
        decimal currentUsage = 0;

        foreach (var row in usage.Ledger)
        {
            if (!MatchesUser(budget, row.UserId)
                || budget.AgentId is not null
                    && !string.Equals(row.AgentId, budget.AgentId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Tokens of every currency count against a token budget; a cost counts against the budget of its own currency only.
            if (tokenLimit)
            {
                currentUsage += row.BudgetTokens;
            }
            else if (string.Equals(row.Currency, budget.Currency, StringComparison.OrdinalIgnoreCase))
            {
                currentUsage += row.Cost;
            }
        }

        if (!tokenLimit)
        {
            foreach (var generation in usage.Generations)
            {
                if (budget.AgentId is not null
                    && !string.Equals(generation.AgentId, budget.AgentId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (MatchesUser(budget, generation.UserId)
                    && string.Equals(generation.Currency, budget.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    currentUsage += generation.Cost;
                }
            }
        }

        return currentUsage;
    }

    private static bool MatchesUser(LariBudget budget, string? userId)
        => budget.UserId is null
            || string.Equals(userId, budget.UserId, StringComparison.Ordinal);

    private async Task<TenantUsageSnapshot> GetTenantUsageAsync(
        string tenantId,
        DateTimeOffset? since,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var key = (tenantId, since);
        if (_usageCache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Snapshot;
        }

        var snapshot = await LoadTenantUsageAsync(tenantId, since, cancellationToken);
        if (_usageCache.Count >= MaxCachedSnapshots)
        {
            PurgeExpired(now);
        }

        _usageCache[key] = new CachedUsage(snapshot, now + _usageCacheTtl);
        return snapshot;
    }

    private void PurgeExpired(DateTimeOffset now)
    {
        foreach (var entry in _usageCache)
        {
            if (entry.Value.ExpiresAt <= now)
            {
                _usageCache.TryRemove(entry.Key, out _);
            }
        }
    }

    private async Task<TenantUsageSnapshot> LoadTenantUsageAsync(
        string tenantId,
        DateTimeOffset? since,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var key = (tenantId, since);
        if (!_settledCache.TryGetValue(key, out var settled) || settled.ExpiresAt <= now)
        {
            var graced = now.ToUniversalTime() - SettlingGrace;
            var before = new DateTimeOffset(graced.Ticks - graced.Ticks % TimeSpan.TicksPerHour, TimeSpan.Zero);
            if (_settledUsageTtl == TimeSpan.Zero || since >= before)
            {
                return await SumUsageAsync(tenantId, since, untilExclusive: null, useRollups: true, cancellationToken);
            }

            settled = new SettledUsage(
                await SumUsageAsync(tenantId, since, before, useRollups: true, cancellationToken), before, now + _settledUsageTtl);
            if (_settledCache.Count >= MaxCachedSnapshots) _settledCache.Clear();
            _settledCache[key] = settled;
        }

        var recent = await SumUsageAsync(tenantId, settled.Before, untilExclusive: null, useRollups: false, cancellationToken);
        return new TenantUsageSnapshot(
            [.. settled.Snapshot.Ledger, .. recent.Ledger], [.. settled.Snapshot.Generations, .. recent.Generations]);
    }

    private async Task<TenantUsageSnapshot> SumUsageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? untilExclusive,
        bool useRollups,
        CancellationToken cancellationToken)
    {
        var ledgerBuckets = new List<LedgerBucket>();
        var generationBuckets = new List<GenerationBucket>();

        // The clean rolled days of the period come from the rollups; everything else (today, the grace window, days not rolled yet or
        // dirty) is the tail the stores sum themselves. With rollups off, or no rollup store, the whole period is the tail.
        var rolledDays = new HashSet<DateOnly>();
        if (useRollups && _rollupStore is not null && _analytics.RollupsEnabled)
        {
            rolledDays = await ReadRolledDaysAsync(tenantId, since, untilExclusive, ledgerBuckets, generationBuckets, cancellationToken);
        }

        foreach (var (from, rangeEnd) in TailRanges(since, rolledDays))
        {
            var toExclusive = untilExclusive is { } end && (rangeEnd is null || rangeEnd > end) ? end : rangeEnd;
            if (from >= toExclusive) continue;

            if (_embeddingUsageStore is not null)
            {
                foreach (var total in await _embeddingUsageStore.SumAsync(tenantId, from, toExclusive, cancellationToken))
                {
                    ledgerBuckets.Add(new LedgerBucket(
                        total.UserId, total.AgentId, total.Currency, total.Tokens, total.Cost, total.CacheReadTokens, total.CacheWriteTokens));
                }
            }

            if (_generationUsageStore is not null)
            {
                // The generation sum takes an inclusive end; the ledger sum an exclusive one.
                var totals = await _generationUsageStore.SumAsync(
                    tenantId, from, toExclusive?.AddTicks(-1), cancellationToken);
                foreach (var total in totals)
                {
                    generationBuckets.Add(new GenerationBucket(Blank(total.UserId), Blank(total.AgentId), total.Currency, total.TotalCost));
                }
            }
        }

        return new TenantUsageSnapshot(ledgerBuckets, generationBuckets);
    }

    /// <summary>Blank means none, like the rollup rows: the tail and the rolled days must name a user or agent alike.</summary>
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Adds the totals of the period's rolled days to the buckets and returns those days. A day is read from its rollup only when it is
    /// clean (not dirty, current schema) or its raw rows were already purged, inside the period and over (its end is not after now).
    /// </summary>
    private async Task<HashSet<DateOnly>> ReadRolledDaysAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? untilExclusive,
        List<LedgerBucket> ledgerBuckets,
        List<GenerationBucket> generationBuckets,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var states = await _rollupStore!.ListDayStatesAsync(
            tenantId, since is { } start ? UsageRollupFold.DayOf(start) : DateOnly.MinValue, UsageRollupFold.DayOf(now), cancellationToken);
        var days = new HashSet<DateOnly>();
        foreach (var state in await RolledUsageDays.ReadableAsync(_rollupStore, tenantId, states, cancellationToken))
        {
            var dayStart = UsageRollupBuilder.StartOf(state.Day);
            if ((since is null || dayStart >= since) && dayStart.AddDays(1) <= (untilExclusive ?? now)) days.Add(state.Day);
        }

        if (days.Count == 0)
        {
            return days;
        }

        foreach (var sum in await _rollupStore.SumRowsAsync(tenantId, days, cancellationToken))
        {
            if (sum.Kind == UsageRollupKind.Ledger)
            {
                ledgerBuckets.Add(new LedgerBucket(
                    Blank(sum.UserId), Blank(sum.AgentId), sum.Currency, sum.Tokens, sum.Cost, sum.CacheReadTokens, sum.CacheWriteTokens));
            }
            else
            {
                generationBuckets.Add(new GenerationBucket(Blank(sum.UserId), Blank(sum.AgentId), sum.Currency, sum.Cost));
            }
        }

        return days;
    }

    /// <summary>
    /// The time ranges the stores must sum: the period from <paramref name="since"/> without the rolled days. A bound is null when it is open
    /// (the start of a lifetime period, the end of the last range).
    /// </summary>
    internal static IReadOnlyList<(DateTimeOffset? From, DateTimeOffset? ToExclusive)> TailRanges(DateTimeOffset? since, HashSet<DateOnly> rolled)
    {
        var ranges = new List<(DateTimeOffset?, DateTimeOffset?)>();
        var from = since;
        var ordered = rolled.Order().ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var runStart = ordered[i];
            var runEnd = runStart;
            while (i + 1 < ordered.Length && ordered[i + 1] == runEnd.AddDays(1))
            {
                runEnd = ordered[++i];
            }

            var runStartInstant = UsageRollupBuilder.StartOf(runStart);
            if (from is null || from < runStartInstant) ranges.Add((from, runStartInstant));
            from = UsageRollupBuilder.StartOf(runEnd.AddDays(1));
        }

        ranges.Add((from, null));
        return ranges;
    }

    private sealed record LedgerBucket(
        string? UserId, string? AgentId, string Currency, long Tokens, decimal Cost, long CacheReadTokens = 0, long CacheWriteTokens = 0)
    {
        /// <summary>What the bucket counts against a token budget: input, output and cache writes in full, cache reads at the reduced weight.</summary>
        public long BudgetTokens => Tokens + CacheWriteTokens
            + (long)Math.Min(int.MaxValue, decimal.Ceiling(CacheReadTokens * Lari.AI.Core.Billing.Domain.TokenBudgetWeights.CacheReadWeight));
    }

    private sealed record GenerationBucket(string? UserId, string? AgentId, string? Currency, decimal Cost);

    private sealed record TenantUsageSnapshot(
        IReadOnlyList<LedgerBucket> Ledger,
        IReadOnlyList<GenerationBucket> Generations);

    private sealed record SettledUsage(TenantUsageSnapshot Snapshot, DateTimeOffset Before, DateTimeOffset ExpiresAt);

    private sealed record CachedUsage(TenantUsageSnapshot Snapshot, DateTimeOffset ExpiresAt);
}
