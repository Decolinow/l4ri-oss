using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Logging;
using Lari.AI.Runtime.Billing.Application;

namespace Lari.AI.Runtime.Billing.Generation;

/// <summary>One finished, successful generation call, as the cost-recording client decorators report it.</summary>
/// <param name="Kind">The model kind the call is priced as: <c>image</c>, <c>speech</c>, <c>video</c> or <c>avatar</c>.</param>
/// <param name="TenantId">The tenant whose provider handed out the client.</param>
/// <param name="GenerationId">The provider's id of the generation (job id, request id); <c>null</c> makes every call its own generation.</param>
public sealed record GenerationCall(
    string Kind,
    string TenantId,
    string ProviderName,
    string? ModelId,
    MediaUsageMeasure Measure,
    string? GenerationId = null);

/// <summary>
/// What the cost-recording generation clients call: a gate before a call and the recording after a successful one. A host
/// replaces it (or turns it off with <c>Lari:Billing:RecordGenerationUsage=false</c>) to bill generation differently.
/// </summary>
public interface IGenerationUsageCapture
{
    /// <summary>
    /// Refuses a call when a cost budget that applies to its caller is already used up (<c>BudgetExceeded</c>). It never
    /// fails for any other reason.
    /// </summary>
    ValueTask GateAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Costs a successful call with the effective price (override first) and records it with its tenant, user, session,
    /// run, agent, provider, model, kind and units; a call that cannot be priced is recorded as unpriced. It never throws.
    /// </summary>
    Task CaptureAsync(GenerationCall call);
}

/// <summary>
/// <see cref="IGenerationUsageCapture"/> over <see cref="IGenerationUsageRecorder"/>. The attribution comes from the
/// <see cref="GenerationUsageScope"/> the tool invoker opened (or the <see cref="ModelCallUsageScope"/> of a supporting
/// model call) when its tenant is the client's tenant; the agent is resolved from the run when the scope has none. A cost
/// failure is logged and counted and never reaches the caller, and a call is recorded once per generation id.
/// </summary>
public sealed class DefaultGenerationUsageCapture : IGenerationUsageCapture
{
    private const decimal GateProbe = 0.00000001m;

    private readonly IGenerationUsageRecorder _recorder;
    private readonly BillingOptions _options;
    private readonly IRunStore? _runs;
    private readonly IBudgetService? _budgets;
    private readonly ILogger? _logger;
    private readonly Lari.AI.Runtime.Observability.Application.ModelCallTelemetry _telemetry;

    /// <summary>Creates the capture; the options, run store, budget service and telemetry are optional.</summary>
    public DefaultGenerationUsageCapture(
        IGenerationUsageRecorder recorder,
        BillingOptions? options = null,
        IRunStore? runs = null,
        IBudgetService? budgets = null,
        ILogger<DefaultGenerationUsageCapture>? logger = null,
        TimeProvider? time = null,
        Lari.AI.Runtime.Observability.Application.ModelCallTelemetry? telemetry = null)
    {
        _recorder = recorder;
        _options = options ?? new BillingOptions();
        _runs = runs;
        _budgets = budgets;
        _logger = logger;
        _telemetry = telemetry ?? new Lari.AI.Runtime.Observability.Application.ModelCallTelemetry();
    }

    /// <inheritdoc />
    public async ValueTask GateAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        if (!_options.RecordGenerationUsage || _budgets is null || string.IsNullOrWhiteSpace(tenantId))
        {
            return;
        }

        var context = ContextFor(tenantId);
        string? agentId = null;
        try
        {
            agentId = await ResolveAgentAsync(context, tenantId, cancellationToken).ConfigureAwait(false);
            // Read usage fresh, as a reservation does: a cached snapshot can miss the generation that finished moments ago.
            (_budgets as BudgetService)?.InvalidateUsage(tenantId);
            await _budgets.ValidateGenerationUsageAsync(tenantId, context?.UserId, agentId, GateProbe, cancellationToken).ConfigureAwait(false);
        }
        catch (Core.Shared.Errors.LariException exception) when (exception.Category == Core.Shared.Errors.LariErrorCategory.BudgetExceeded)
        {
            LariDiagnostics.RecordBudgetOutcome(LariDiagnostics.BudgetOutcomeExceeded);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A budget store failure must not stop a generation: the call is allowed and the failure is visible in the log.
            _logger?.LogWarning(exception, "Could not check the generation budget of tenant {TenantId}; the call proceeds.", tenantId);
        }
    }

    /// <inheritdoc />
    public async Task CaptureAsync(GenerationCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!_options.RecordGenerationUsage || string.IsNullOrWhiteSpace(call.TenantId))
        {
            return;
        }

        try
        {
            // The call already succeeded and was paid for: a cancellation that arrives now must not lose its cost.
            var cancellationToken = CancellationToken.None;
            var context = ContextFor(call.TenantId);
            var agentId = await ResolveAgentAsync(context, call.TenantId, cancellationToken).ConfigureAwait(false);
            var generationId = string.IsNullOrWhiteSpace(call.GenerationId) ? Guid.NewGuid().ToString("N") : call.GenerationId.Trim();
            var key = $"{call.ProviderName}:{call.Kind}:{generationId}".ToLowerInvariant();
            var result = await _recorder.RecordAsync(
                call.Kind,
                call.ProviderName,
                call.ModelId,
                call.Measure,
                new GenerationUsageAttribution(
                    call.TenantId,
                    context?.UserId,
                    context?.SessionId,
                    agentId,
                    context?.RunId,
                    key),
                cancellationToken).ConfigureAwait(false);

            if (result.IsPriced)
            {
                LariDiagnostics.RecordGenerationUsage(call.Kind, LariDiagnostics.GenerationOutcomeRecorded);
                if (result.Cost is { } priced)
                {
                    _telemetry.RecordGenerationCost(call.Kind, call.ProviderName, call.ModelId, priced.TotalCost, priced.Currency);
                }

                return;
            }

            // The recorder kept the call as an unpriced generation row (unknown cost); here it is counted and logged.
            LariDiagnostics.RecordGenerationUsage(call.Kind, LariDiagnostics.GenerationOutcomeUnpriced);
            _logger?.LogWarning(
                "The {Kind} call of {Provider}/{Model} for tenant {TenantId} is recorded as unpriced: {Reason}",
                call.Kind, call.ProviderName, call.ModelId, call.TenantId, result.UnpricedReason);
        }
        catch (Exception exception)
        {
            LariDiagnostics.RecordGenerationUsage(call.Kind, LariDiagnostics.GenerationOutcomeFailed);
            _logger?.LogWarning(
                exception,
                "Could not record the {Kind} usage of {Provider}/{Model} for tenant {TenantId}; the generation itself succeeded.",
                call.Kind, call.ProviderName, call.ModelId, call.TenantId);
        }
    }

    /// <summary>The scope of the operation in progress, when it belongs to the client's tenant (never another tenant's).</summary>
    private static GenerationUsageContext? ContextFor(string tenantId)
    {
        var scope = GenerationUsageScope.Current;
        if (scope is not null && string.Equals(scope.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
        {
            return scope;
        }

        var model = ModelCallUsageScope.Current;
        return model is not null && string.Equals(model.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
            ? new GenerationUsageContext(model.TenantId, model.UserId, model.SessionId, model.RunId, model.AgentId)
            : null;
    }

    private async ValueTask<string?> ResolveAgentAsync(
        GenerationUsageContext? context,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (context is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(context.AgentId))
        {
            return context.AgentId;
        }

        if (_runs is null || !Guid.TryParse(context.RunId, out var runGuid))
        {
            return null;
        }

        try
        {
            var run = await _runs.GetAsync(new AgentRunId(runGuid), tenantId, cancellationToken).ConfigureAwait(false);
            return run?.AgentId.Value.ToString();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogDebug(exception, "Could not resolve the agent of run {RunId}.", context.RunId);
            return null;
        }
    }
}
