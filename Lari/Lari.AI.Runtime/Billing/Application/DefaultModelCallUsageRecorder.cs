using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Writes supporting model calls to the usage ledger. Cost is priced from the provider and model when a price is known and is
/// otherwise left unknown (never zero); missing token counts mark the row "unavailable", or, when the caller gave the size of the call, are estimated from the characters (about four per token) and the row is flagged estimated, so the call counts toward budgets. The ledger feeds budget progress and
/// analytics, so these calls count there like any other usage. The row goes through the <see cref="IUsageLedgerWriter"/> (retried and
/// parked, never lost to an outage); a failure to price or build it is logged and swallowed: accounting must not break a search.
/// </summary>
public sealed class DefaultModelCallUsageRecorder : IModelCallUsageRecorder
{
    private readonly IUsageLedgerWriter? _writer;
    private readonly IPricingService? _pricing;
    private readonly ICostCalculator? _costCalculator;
    private readonly ILogger<DefaultModelCallUsageRecorder>? _logger;
    private readonly Lari.AI.Runtime.Observability.Application.ModelCallTelemetry _telemetry;
    private readonly IBudgetService? _budgets;
    private readonly bool _blockWhenBudgetCheckFails;

    /// <summary>Creates the recorder; every dependency is optional.</summary>
    public DefaultModelCallUsageRecorder(
        IUsageLedgerWriter? writer = null,
        IPricingService? pricing = null,
        ICostCalculator? costCalculator = null,
        ILogger<DefaultModelCallUsageRecorder>? logger = null,
        Lari.AI.Runtime.Observability.Application.ModelCallTelemetry? telemetry = null,
        IBudgetService? budgets = null,
        BillingOptions? billingOptions = null)
    {
        _blockWhenBudgetCheckFails = billingOptions?.BlockSupportingCallsWhenBudgetCheckFails ?? false;
        _budgets = budgets;
        _writer = writer;
        _pricing = pricing;
        _costCalculator = costCalculator;
        _logger = logger;
        _telemetry = telemetry ?? new Lari.AI.Runtime.Observability.Application.ModelCallTelemetry();
    }

    /// <inheritdoc />
    public async ValueTask<IAsyncDisposable> BeginCallAsync(
        EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
    {
        var scope = ModelCallUsageScope.Current;
        if (_budgets is null || scope is null || string.IsNullOrWhiteSpace(scope.TenantId))
        {
            return IModelCallUsageRecorder.NoHold.Instance;
        }

        var user = string.IsNullOrWhiteSpace(scope.UserId) ? null : scope.UserId;
        try
        {
            // A budget that is already used up (tokens or cost) blocks the call; otherwise the estimate is held until the usage is recorded.
            await _budgets.ValidateAccessAsync(scope.TenantId, user, scope.AgentId, cancellationToken).ConfigureAwait(false);
            var reservation = await _budgets.ReserveTokensAsync(
                scope.TenantId, user, scope.AgentId, Math.Max(1, estimatedTokens), cancellationToken).ConfigureAwait(false);
            return new Hold(_budgets, reservation);
        }
        catch (Lari.AI.Core.Shared.Errors.LariException exception)
            when (exception.Category == Lari.AI.Core.Shared.Errors.LariErrorCategory.BudgetExceeded)
        {
            LariDiagnostics.RecordSupportingCallBlocked(purpose);
            _logger?.LogWarning(
                "A {Purpose} model call of tenant {TenantId} was skipped before it was made because a budget is used up: {Reason}",
                purpose, scope.TenantId, exception.Message);
            throw new SupportingCallBlockedException(purpose, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // By default the budget machinery failing must not break a search or an ingestion: the call goes ahead, unheld.
            // With BlockSupportingCallsWhenBudgetCheckFails the call is skipped instead.
            LariDiagnostics.RecordBudgetCheckFailure(purpose, _blockWhenBudgetCheckFails);
            if (_blockWhenBudgetCheckFails)
            {
                _logger?.LogWarning(exception, "The budget check of a {Purpose} model call failed; the call is skipped.", purpose);
                throw new SupportingCallBlockedException(purpose, "The budget check failed: " + exception.Message);
            }

            _logger?.LogWarning(exception, "The budget check of a {Purpose} model call failed; the call goes ahead without a hold.", purpose);
            return IModelCallUsageRecorder.NoHold.Instance;
        }
    }

    private sealed class Hold(IBudgetService budgets, BudgetReservation reservation) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await budgets.ReleaseReservationAsync(reservation, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A release that fails leaves a hold that lapses by itself at its expiry.
            }
        }
    }

    /// <inheritdoc />
    public ValueTask RecordAsync(
        EmbeddingUsagePurpose purpose,
        string? provider,
        string? model,
        UsageDetails? usage,
        CancellationToken cancellationToken = default)
        => RecordAsync(purpose, provider, model, usage, null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask RecordAsync(
        EmbeddingUsagePurpose purpose,
        string? provider,
        string? model,
        UsageDetails? usage,
        string? serviceTier,
        CancellationToken cancellationToken = default)
        => await RecordAsync(purpose, provider, model, usage, serviceTier, null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask RecordAsync(
        EmbeddingUsagePurpose purpose,
        string? provider,
        string? model,
        UsageDetails? usage,
        string? serviceTier,
        UsageSizeHint? sizeHint,
        CancellationToken cancellationToken = default)
    {
        var tier = serviceTier is null ? null : PricingServiceTiers.Normalize(serviceTier);
        var scope = ModelCallUsageScope.Current;
        if (_writer is null || scope is null || string.IsNullOrWhiteSpace(scope.TenantId))
        {
            _telemetry.RecordSupportingUsage(provider, model, usage, null, null, unpriced: false, Lari.AI.Runtime.Observability.Application.ModelPurpose.From(purpose));
            return;
        }

        try
        {
            var reported = usage is not null
                && (usage.InputTokenCount is not null || usage.OutputTokenCount is not null || usage.TotalTokenCount is not null);
            var input = (int)Math.Clamp(usage?.InputTokenCount ?? 0, 0, int.MaxValue);
            var output = (int)Math.Clamp(usage?.OutputTokenCount ?? 0, 0, int.MaxValue);
            // The provider reported nothing: when the caller gave the size of the call, the tokens are estimated from the characters
            // (the call counts toward budgets, flagged estimated); without a size the row stays "unavailable" with zero tokens.
            var estimated = !reported
                && sizeHint is { } size
                && size.InputCharacters + size.OutputCharacters > 0;
            if (!reported)
            {
                UnreportedUsageSignal.Record(_logger, provider, model);
            }

            if (estimated)
            {
                input = UsageEstimation.TokensFor(sizeHint!.Value.InputCharacters);
                output = UsageEstimation.TokensFor(sizeHint.Value.OutputCharacters);
            }

            var counted = reported || estimated;
            var total = reported
                ? (int)Math.Clamp(usage!.TotalTokenCount ?? (long)input + output, 0, int.MaxValue)
                : estimated ? (int)Math.Min(int.MaxValue, (long)input + output) : 0;
            var cacheWrite = usage is null ? null : ProviderUsage.CacheWriteTokens(usage);
            var cacheWrite1h = usage is null ? null : ProviderUsage.CacheWrite1hTokens(usage);

            decimal? cost = null;
            var currency = "USD";
            string? pricedModel = null;
            if (counted && _pricing is not null && _costCalculator is not null
                && !string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(model))
            {
                // The price of the tier the provider served the call in; a tier without a price leaves the cost unknown.
                var pricing = (await _pricing.GetPricingAsync(provider, model, cancellationToken))?.ForServiceTier(tier);
                if (pricing is not null)
                {
                    cost = _costCalculator.Calculate(
                        new TokenUsage(
                            input,
                            output,
                            usage?.CachedInputTokenCount is { } cached ? (int)Math.Clamp(cached, 0, int.MaxValue) : null,
                            cacheWrite,
                            CacheWrite1hTokens: cacheWrite1h),
                        pricing);
                    currency = pricing.Currency;
                    pricedModel = pricing.ModelName;
                }
            }

            // The same call as a metric, whether or not it can be attributed to a tenant: tokens and cost per provider and model.
            _telemetry.RecordSupportingUsage(provider, model, usage, cost, currency, unpriced: counted && cost is null && _pricing is not null, Lari.AI.Runtime.Observability.Application.ModelPurpose.From(purpose));

            await _writer.WriteAsync(
                new EmbeddingUsageRecord(
                    Id: Guid.NewGuid(),
                    TenantId: scope.TenantId,
                    Purpose: purpose,
                    Tokens: total,
                    UserId: scope.UserId,
                    SessionId: scope.SessionId,
                    RunId: scope.RunId,
                    AgentId: scope.AgentId,
                    ModuleName: provider ?? scope.ModuleName,
                    Model: model,
                    Cost: cost,
                    Currency: currency,
                    Timestamp: DateTimeOffset.UtcNow,
                    Collection: scope.Collection,
                    InputTokens: counted ? input : null,
                    OutputTokens: counted ? output : null,
                    UsageUnavailable: !counted,
                    IsEstimated: estimated,
                    RootRunId: scope.RootRunId,
                    AgentName: scope.AgentName,
                    ServiceTier: tier,
                    BrandId: scope.BrandId,
                    PricedModel: pricedModel,
                    ReportedCost: usage is null ? null : ProviderUsage.ReportedCost(usage)),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "Could not record {Purpose} usage for tenant {TenantId}.", purpose, scope.TenantId);
        }
    }
}
