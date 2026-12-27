using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Default <see cref="IEmbeddingUsageTracker"/>: enforces per-embedding token
/// budgets (when an <see cref="IBudgetService"/> is wired) and writes an
/// <see cref="EmbeddingUsageRecord"/> through the <see cref="IUsageLedgerWriter"/> (retried and parked, never lost to an outage). The cost is frozen on the row when the event happens, from the embedding price in force
/// then (<see cref="IEmbeddingPricingService"/>); no price means the row is unpriced (<c>Cost = null</c>), never zero. The per-embedding limit is checked after the provider call (the tokens are only known
/// then), so the usage row is written before the check can throw. Safe when no store is wired
/// (fails closed by doing nothing, keeping embedding paths unobservable
/// but never breaking execution).
/// </summary>
public sealed class DefaultEmbeddingUsageTracker : IEmbeddingUsageTracker
{
    private readonly IUsageLedgerWriter? _writer;
    private readonly IBudgetService? _budgetService;
    private readonly IEmbeddingPricingService? _pricing;

    private readonly Lari.AI.Runtime.Observability.Application.ModelCallTelemetry _telemetry;

    /// <summary>Creates the tracker; every dependency is optional.</summary>
    public DefaultEmbeddingUsageTracker(
        IUsageLedgerWriter? writer = null,
        IBudgetService? budgetService = null,
        IEmbeddingPricingService? pricing = null,
        Lari.AI.Runtime.Observability.Application.ModelCallTelemetry? telemetry = null)
    {
        _writer = writer;
        _budgetService = budgetService;
        _pricing = pricing;
        _telemetry = telemetry ?? new Lari.AI.Runtime.Observability.Application.ModelCallTelemetry();
    }

    // What the provider says the embedding call being tracked cost; set by the caller around TrackAsync, whose signature has no place for it.
    internal static readonly AsyncLocal<decimal?> CurrentReportedCost = new();

    /// <inheritdoc />
    public async ValueTask TrackAsync(
        EmbeddingUsagePurpose purpose,
        string tenantId,
        int tokens,
        string? moduleName = null,
        string? model = null,
        string? userId = null,
        string? sessionId = null,
        string? runId = null,
        string? agentId = null,
        string? collectionName = null,
        CancellationToken cancellationToken = default,
        bool isEstimated = false)
    {
        if (_writer is null
            || tokens <= 0
            || string.IsNullOrWhiteSpace(tenantId))
        {
            return;
        }

        // Embedding call sites (RAG ingestion and search, the semantic chunker, memory) do not know who asked. The request,
        // tool call or ingestion that opened a ModelCallUsageScope does, so the row is attributed to that user and agent.
        var ambient = ModelCallUsageScope.CurrentFor(tenantId);
        userId ??= ambient?.UserId;
        sessionId ??= ambient?.SessionId;
        runId ??= ambient?.RunId;
        // The ambient agent name goes with the ambient agent only: an explicit other agent gets its name from the ledger writer.
        var agentName = ambient is not null && (agentId is null || agentId == ambient.AgentId) ? ambient.AgentName : null;
        agentId ??= ambient?.AgentId;

        decimal? cost = null;
        var currency = "USD";
        string? pricedModel = null;
        if (_pricing is not null && !string.IsNullOrWhiteSpace(moduleName) && !string.IsNullOrWhiteSpace(model))
        {
            // A price that cannot be read leaves the row unpriced; it never stops the embedding that was already billed.
            try
            {
                if (await _pricing.GetPricingAsync(moduleName, model, cancellationToken) is { } price)
                {
                    cost = price.PricePer1M / 1_000_000m * tokens;
                    currency = price.Currency;
                    pricedModel = price.ModelName;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
            }
        }

        // The same embedding as a metric: tokens and cost per provider and model, with purpose "embedding" (the usage purpose stays on the ledger row).
        _telemetry.RecordSupportingUsage(
            moduleName,
            model,
            new Microsoft.Extensions.AI.UsageDetails { InputTokenCount = tokens },
            cost,
            currency,
            unpriced: cost is null && _pricing is not null,
            Lari.AI.Runtime.Observability.Application.ModelPurpose.From(purpose));

        var record = new EmbeddingUsageRecord(
            Id: Guid.NewGuid(),
            TenantId: tenantId,
            Purpose: purpose,
            Tokens: tokens,
            UserId: userId,
            SessionId: sessionId,
            RunId: runId,
            AgentId: agentId,
            ModuleName: moduleName,
            Model: model,
            Cost: cost,
            Currency: currency,
            Timestamp: DateTimeOffset.UtcNow,
            Collection: collectionName,
            IsEstimated: isEstimated,
            RootRunId: ambient?.RootRunId,
            AgentName: agentName,
            BrandId: ambient?.BrandId,
            PricedModel: pricedModel,
            ReportedCost: CurrentReportedCost.Value);

        // The provider has already been called and billed, so the row is written first; the per-embedding check then stops
        // the ingestion (a spent budget is not retried) without losing the usage that caused it.
        await _writer.WriteAsync(record, cancellationToken);

        if (_budgetService is not null)
        {
            await _budgetService.ValidateEmbeddingUsageAsync(
                tenantId,
                userId,
                agentId,
                tokens,
                cancellationToken);
        }
    }
}
