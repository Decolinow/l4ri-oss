using Lari.AI.Core.Guardrails.Ports;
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

/// <summary>What a generation request is expected to consume, in the units its model is priced by, before the call is made.</summary>
/// <param name="Kind">The kind the call is priced as: <c>image</c>, <c>speech</c>, <c>video</c> or <c>avatar</c>.</param>
/// <param name="ProviderName">The provider the client belongs to; <c>null</c> when it is not known before the call.</param>
/// <param name="ModelId">The model the request runs with; <c>null</c> when the request leaves it to the client's configuration.</param>
/// <param name="Measure">The quantities the request asks for (images, seconds, characters); what it does not say is left unknown.</param>
public sealed record GenerationEstimate(string Kind, string? ProviderName, string? ModelId, MediaUsageMeasure Measure);

/// <summary>What <see cref="IGenerationUsageCapture.AdmitAsync"/> let through: the money held for the call, when it held any.</summary>
/// <param name="Reservation">The hold taken against the currency budgets; <c>null</c> when the call was admitted without one.</param>
public sealed record GenerationAdmission(GenerationBudgetReservation? Reservation)
{
    /// <summary>An admission that holds nothing.</summary>
    public static GenerationAdmission None { get; } = new((GenerationBudgetReservation?)null);
}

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
    /// Admits a call before it is sent: with an estimate the model is priced for, the estimated cost is checked against the budgets
    /// and held until <see cref="ReleaseAsync"/>, so a call that would cross a limit is refused (<c>BudgetExceeded</c>) before the provider
    /// is called and two parallel calls cannot both spend the same room. Without a usable estimate it only does what
    /// <see cref="GateAsync"/> does. The default is the gate alone, so a custom capture compiles.
    /// </summary>
    async ValueTask<GenerationAdmission> AdmitAsync(string tenantId, GenerationEstimate? estimate, CancellationToken cancellationToken = default)
    {
        await GateAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return GenerationAdmission.None;
    }

    /// <summary>Gives back what <see cref="AdmitAsync"/> held, whether the call succeeded or failed. The default does nothing.</summary>
    ValueTask ReleaseAsync(GenerationAdmission? admission) => ValueTask.CompletedTask;

    /// <summary>
    /// Costs a successful call with the effective price (override first) and records it with its tenant, user, session,
    /// run, agent, provider, model, kind and units; a call that cannot be priced is recorded as unpriced. It never throws.
    /// </summary>
    Task CaptureAsync(GenerationCall call);

    /// <summary>Records a job that was just sent to a provider. The default does nothing, so a custom capture compiles.</summary>
    ValueTask JobSubmittedAsync(GenerationJobRecord job) => ValueTask.CompletedTask;

    /// <summary>
    /// Records a job that was just sent, with the provider data of its handle. A capture stores that data only encrypted; the default
    /// forwards to <see cref="JobSubmittedAsync(GenerationJobRecord)"/> and drops it.
    /// </summary>
    ValueTask JobSubmittedAsync(GenerationJobRecord job, IReadOnlyDictionary<string, string>? providerData) => JobSubmittedAsync(job);

    /// <summary>The job registered under the provider's request id, or <see langword="null"/> when none is known.</summary>
    ValueTask<GenerationJobRecord?> FindJobAsync(string tenantId, string providerName, string providerRequestId)
        => ValueTask.FromResult<GenerationJobRecord?>(null);

    /// <summary>Closes a job whose result was fetched and recorded. The default does nothing.</summary>
    ValueTask JobFetchedAsync(string tenantId, string providerName, string providerRequestId) => ValueTask.CompletedTask;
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
    private readonly IGenerationJobLedger? _jobs;
    private readonly TimeProvider _time;
    private readonly GenerationJobProviderDataProtector? _protector;
    private readonly GenerationJobOptions _jobOptions;
    private readonly IMediaCostService? _costs;

    /// <summary>
    /// The safety checks that read what is asked of a media provider before it is sent; <c>null</c> for none. Resolved on use.
    /// </summary>
    public Func<IGuardrailEvaluator?>? Guardrails { get; init; }

    /// <summary>Creates the capture; the options, run store, budget service and telemetry are optional.</summary>
    public DefaultGenerationUsageCapture(
        IGenerationUsageRecorder recorder,
        BillingOptions? options = null,
        IRunStore? runs = null,
        IBudgetService? budgets = null,
        ILogger<DefaultGenerationUsageCapture>? logger = null,
        TimeProvider? time = null,
        Lari.AI.Runtime.Observability.Application.ModelCallTelemetry? telemetry = null,
        IGenerationJobLedger? jobs = null,
        Lari.AI.Core.Secrets.Ports.ISecretEncryptionService? encryption = null,
        GenerationJobOptions? jobOptions = null,
        IMediaCostService? costs = null)
    {
        _costs = costs;
        _jobs = jobs;
        _protector = encryption is null ? null : new GenerationJobProviderDataProtector(encryption);
        _jobOptions = jobOptions ?? new GenerationJobOptions();
        _time = time ?? TimeProvider.System;
        _recorder = recorder;
        _options = options ?? new BillingOptions();
        _runs = runs;
        _budgets = budgets;
        _logger = logger;
        _telemetry = telemetry ?? new Lari.AI.Runtime.Observability.Application.ModelCallTelemetry();
    }

    /// <inheritdoc />
    public ValueTask JobSubmittedAsync(GenerationJobRecord job) => JobSubmittedAsync(job, null);

    /// <inheritdoc />
    /// <remarks>
    /// The provider data is stored encrypted and only when the host has an encryption service; it expires with the job
    /// (<see cref="GenerationJobOptions.ProviderDataRetention"/>) and is never logged.
    /// </remarks>
    public async ValueTask JobSubmittedAsync(GenerationJobRecord job, IReadOnlyDictionary<string, string>? providerData)
    {
        if (_jobs is null) return;
        try
        {
            if (_protector?.Protect(providerData) is var (cipher, iv))
            {
                job = job with
                {
                    ProtectedProviderData = cipher,
                    ProviderDataIv = iv,
                    ExpiresAt = job.SubmittedAt + _jobOptions.EffectiveProviderDataRetention
                };
            }

            await _jobs.RegisterAsync(job).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The job was sent; a failure of the ledger must not fail the generation.
            _logger?.LogWarning(exception, "Could not register the generation job {JobId} of tenant {TenantId}.", job.ProviderRequestId, job.TenantId);
        }
    }

    /// <inheritdoc />
    public async ValueTask<GenerationJobRecord?> FindJobAsync(string tenantId, string providerName, string providerRequestId)
    {
        if (_jobs is null) return null;
        try
        {
            return await _jobs.GetAsync(tenantId, providerName, providerRequestId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "Could not read the generation job {JobId} of tenant {TenantId}.", providerRequestId, tenantId);
            return null;
        }
    }

    /// <inheritdoc />
    public async ValueTask JobFetchedAsync(string tenantId, string providerName, string providerRequestId)
    {
        if (_jobs is null) return;
        try
        {
            await _jobs.MarkFetchedAsync(tenantId, providerName, providerRequestId, _time.GetUtcNow()).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "Could not close the generation job {JobId} of tenant {TenantId}.", providerRequestId, tenantId);
        }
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
            (_budgets as BudgetService)?.DropRecentUsage(tenantId);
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
    /// <remarks>
    /// The estimate is priced with <see cref="IMediaCostService"/> (override first, then the catalog). When the request does not say enough to
    /// price it (an unknown model, a price per megapixel, a unit the request does not give) the call is only gated, as before. A budget store
    /// failure never stops a generation, as for the gate.
    /// </remarks>
    public async ValueTask<GenerationAdmission> AdmitAsync(string tenantId, GenerationEstimate? estimate, CancellationToken cancellationToken = default)
    {
        if (!_options.RecordGenerationUsage || _budgets is null || string.IsNullOrWhiteSpace(tenantId))
        {
            return GenerationAdmission.None;
        }

        var projected = await EstimateAsync(estimate, cancellationToken).ConfigureAwait(false);
        if (projected is not { } cost || cost.TotalCost <= 0m)
        {
            await GateAsync(tenantId, cancellationToken).ConfigureAwait(false);
            return GenerationAdmission.None;
        }

        var context = ContextFor(tenantId);
        try
        {
            var agentId = await ResolveAgentAsync(context, tenantId, cancellationToken).ConfigureAwait(false);
            var reservation = await _budgets.ReserveGenerationCostAsync(
                tenantId, context?.UserId, agentId, cost.TotalCost, cost.Currency, cancellationToken).ConfigureAwait(false);
            return new GenerationAdmission(reservation);
        }
        catch (Core.Shared.Errors.LariException exception) when (exception.Category == Core.Shared.Errors.LariErrorCategory.BudgetExceeded)
        {
            LariDiagnostics.RecordBudgetOutcome(LariDiagnostics.BudgetOutcomeExceeded);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "Could not reserve the estimated cost of a generation for tenant {TenantId}; the call proceeds.", tenantId);
            return GenerationAdmission.None;
        }
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(GenerationAdmission? admission)
    {
        if (admission?.Reservation is not { } reservation || _budgets is null) return;
        try
        {
            // The call is recorded in the usage ledger before this runs, so the hold is dropped, not kept until it expires.
            await _budgets.ReleaseGenerationReservationAsync(reservation, BudgetReleaseMode.Committed, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The hold lapses on its own at its expiry.
            _logger?.LogWarning(exception, "Could not release the generation reservation {ReservationId}; it lapses at its expiry.", reservation.Id);
        }
    }

    private async ValueTask<MediaCost?> EstimateAsync(GenerationEstimate? estimate, CancellationToken cancellationToken)
    {
        if (_costs is null || estimate is null || string.IsNullOrWhiteSpace(estimate.ProviderName) || string.IsNullOrWhiteSpace(estimate.ModelId))
        {
            return null;
        }

        try
        {
            return (await _costs.CostAsync(estimate.Kind, estimate.ProviderName, estimate.ModelId, estimate.Measure, cancellationToken).ConfigureAwait(false)).Cost;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogDebug(exception, "Could not price the estimate of a {Kind} generation.", estimate.Kind);
            return null;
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

            // The run trace lists the generation of a tool call; outside one nothing collects it.
            ToolModelSpend.ReportGeneration(new ToolGeneration(
                call.Kind, call.ProviderName, call.ModelId, result.Cost?.TotalCost, result.Cost?.Currency, key));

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
