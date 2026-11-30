using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Writes supporting model calls to the usage ledger. Cost is priced from the provider and model when a price is known and is
/// otherwise left unknown (never zero); missing token counts mark the row "unavailable". The ledger feeds budget progress and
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

    /// <summary>Creates the recorder; every dependency is optional.</summary>
    public DefaultModelCallUsageRecorder(
        IUsageLedgerWriter? writer = null,
        IPricingService? pricing = null,
        ICostCalculator? costCalculator = null,
        ILogger<DefaultModelCallUsageRecorder>? logger = null,
        Lari.AI.Runtime.Observability.Application.ModelCallTelemetry? telemetry = null,
        IBudgetService? budgets = null)
    {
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
            // The budget machinery failing must not break a search or an ingestion: the call goes ahead, unheld.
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
            var total = reported
                ? (int)Math.Clamp(usage!.TotalTokenCount ?? (long)input + output, 0, int.MaxValue)
                : 0;
            int? cacheWrite = usage?.AdditionalCounts is { } counts
                && counts.TryGetValue("cache_write_input_tokens", out var cacheWriteCount)
                    ? (int)Math.Clamp(cacheWriteCount, 0, int.MaxValue)
                    : null;

            decimal? cost = null;
            var currency = "USD";
            if (reported && _pricing is not null && _costCalculator is not null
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
                            usage!.CachedInputTokenCount is { } cached ? (int)Math.Clamp(cached, 0, int.MaxValue) : null,
                            cacheWrite),
                        pricing);
                    currency = pricing.Currency;
                }
            }

            // The same call as a metric, whether or not it can be attributed to a tenant: tokens and cost per provider and model.
            _telemetry.RecordSupportingUsage(provider, model, usage, cost, currency, unpriced: reported && cost is null && _pricing is not null, Lari.AI.Runtime.Observability.Application.ModelPurpose.From(purpose));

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
                    InputTokens: reported ? input : null,
                    OutputTokens: reported ? output : null,
                    UsageUnavailable: !reported,
                    RootRunId: scope.RootRunId,
                    AgentName: scope.AgentName,
                    ServiceTier: tier),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "Could not record {Purpose} usage for tenant {TenantId}.", purpose, scope.TenantId);
        }
    }
}
