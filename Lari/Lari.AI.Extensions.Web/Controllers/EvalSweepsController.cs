using Lari.AI.Api.Security;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Evaluation.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>Body of <c>POST api/lari/evals/sweeps</c>.</summary>
/// <param name="Cells">The cells to run: model, effort and prompt variant.</param>
/// <param name="CaseIds">The cases to run; empty or <c>null</c> runs all of the host's.</param>
/// <param name="Rounds">Rounds per cell before the suggested ones.</param>
/// <param name="MaxCostUsd">Cost ceiling of the whole sweep; never above the host's.</param>
/// <param name="MaxMinutes">Time ceiling of the whole sweep; never above the host's.</param>
/// <param name="ResumeRunId">An earlier sweep whose finished runs are kept.</param>
public sealed record EvalSweepRequest(
    IReadOnlyList<EvalMatrixCell> Cells, IReadOnlyList<string>? CaseIds = null, int Rounds = 1, decimal? MaxCostUsd = null,
    double? MaxMinutes = null, string? ResumeRunId = null);

/// <summary>
/// Sweeps of model, effort and prompt over a host's eval cases. The routes exist only for a host that registers
/// <see cref="IEvalSweepHost"/> and <c>AddLariEvaluation()</c> (404 otherwise) and need the permission that host names.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/evals/sweeps")]
[EvalSweepPermission]
public sealed class EvalSweepsController(IEvalSweepHost? host = null, EvalJobService? jobs = null, IEvalStore? store = null) : ControllerBase
{
    private const int MaxCells = 50;
    private const int HistoryRuns = 50;

    private string Tenant => User.FindFirstValue(LariClaimTypes.TenantId)!;

    /// <summary>What the sweep is expected to cost, from earlier runs; nothing starts.</summary>
    [HttpPost("estimate")]
    public async Task<IActionResult> Estimate([FromBody] EvalSweepRequest request, CancellationToken cancellationToken)
    {
        if (Refused() is { } refused) return refused;
        var (setup, options, problem) = await PrepareAsync(request, cancellationToken);
        if (problem is not null) return problem;
        try
        {
            var history = await store!.ListRunsAsync(Tenant, HistoryRuns, cancellationToken);
            return Ok(EvalSweepEstimate.From(setup!.Cases, options!, history));
        }
        finally
        {
            (setup!.Variants as IDisposable)?.Dispose();
        }
    }

    /// <summary>Starts a sweep and returns its id with the estimate; 409 while the tenant has a job running.</summary>
    [HttpPost]
    public async Task<IActionResult> Start([FromBody] EvalSweepRequest request, CancellationToken cancellationToken)
    {
        if (Refused() is { } refused) return refused;
        var (setup, options, problem) = await PrepareAsync(request, cancellationToken);
        if (problem is not null) return problem;
        var history = await store!.ListRunsAsync(Tenant, HistoryRuns, cancellationToken);
        var estimate = EvalSweepEstimate.From(setup!.Cases, options!, history);
        if (estimate.EstimatedCostUsd is { } cost)
        {
            options!.Metadata = new Dictionary<string, string>
            {
                ["estimatedCostUsd"] = cost.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
        }

        EvalJob? job;
        try
        {
            job = jobs!.StartMatrix(
                Tenant, User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "", setup.Cases, setup.Variants, setup.Judge, options!);
        }
        catch (ArgumentException exception)
        {
            (setup.Variants as IDisposable)?.Dispose();
            return BadRequest(new { code = "invalid_sweep", message = exception.Message });
        }

        if (job is null)
        {
            (setup.Variants as IDisposable)?.Dispose();
            return Conflict(new { code = "eval_already_running", message = "An evaluation of this tenant is already running." });
        }

        return Accepted(new { id = job.Id, estimate });
    }

    /// <summary>A sweep of the tenant: its state and, once it ended, the report.</summary>
    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken)
    {
        if (Refused() is { } refused) return refused;
        return await jobs!.GetAsync(Tenant, id, cancellationToken) is { } run ? Ok(run) : NotFound();
    }

    /// <summary>Asks a running sweep to stop.</summary>
    [HttpPost("{id}/cancel")]
    public IActionResult Cancel(string id)
    {
        if (Refused() is { } refused) return refused;
        return jobs!.Cancel(Tenant, id) ? Accepted() : NotFound();
    }

    private IActionResult? Refused()
        => host is null || jobs is null || store is null ? NotFound()
            : LariAuthorization.Has(User, host.Permission) ? null
            : Forbid();

    private async Task<(EvalSweepSetup? Setup, EvalRunOptions? Options, IActionResult? Problem)> PrepareAsync(
        EvalSweepRequest request, CancellationToken cancellationToken)
    {
        if (request.Cells is not { Count: > 0 and <= MaxCells } || request.Cells.Any(cell => string.IsNullOrWhiteSpace(cell?.Model))
            || request.Cells.Distinct().Count() != request.Cells.Count)
        {
            return (null, null, BadRequest(new { code = "invalid_sweep", message = $"A sweep needs 1 to {MaxCells} different cells with a model." }));
        }

        EvalMatrixReport? resume = null;
        if (request.ResumeRunId is { Length: > 0 } earlierId)
        {
            var earlier = await jobs!.GetAsync(Tenant, earlierId, cancellationToken);
            if (earlier?.Matrix is null)
            {
                return (null, null, NotFound(new { code = "sweep_not_found", message = "There is no finished sweep with that id to resume." }));
            }

            resume = earlier.Matrix;
        }

        var setup = await host!.PrepareAsync(User, cancellationToken);
        var options = new EvalRunOptions
        {
            Matrix = request.Cells,
            CaseIds = request.CaseIds ?? [],
            Rounds = request.Rounds,
            MaxCostUsd = Lower(request.MaxCostUsd, setup.MaxCostUsd),
            MaxMinutes = Lower(request.MaxMinutes, setup.MaxMinutes),
            FixtureModelId = setup.FixtureModelId,
            Resume = resume,
            ResumedFromRunId = resume is null ? null : request.ResumeRunId,
        };
        options.MaxMatrixRounds = Math.Max(options.MaxMatrixRounds, options.Rounds);
        try
        {
            options.Validate();
        }
        catch (ArgumentException exception)
        {
            (setup.Variants as IDisposable)?.Dispose();
            return (null, null, BadRequest(new { code = "invalid_sweep", message = exception.Message }));
        }

        return (setup, options, null);
    }

    private static T? Lower<T>(T? asked, T? ceiling) where T : struct, IComparable<T>
        => asked is { } value && ceiling is { } limit ? value.CompareTo(limit) < 0 ? value : limit : asked ?? ceiling;
}

// The permission is named by the host, so no policy can carry it: checked here, before the body is read or validated.
[AttributeUsage(AttributeTargets.Class)]
internal sealed class EvalSweepPermissionAttribute : Attribute, Microsoft.AspNetCore.Mvc.Filters.IAuthorizationFilter
{
    public void OnAuthorization(Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext context)
    {
        if (context.HttpContext.User.Identity?.IsAuthenticated == true
            && context.HttpContext.RequestServices.GetService(typeof(IEvalSweepHost)) is IEvalSweepHost host
            && !LariAuthorization.Has(context.HttpContext.User, host.Permission))
        {
            context.Result = new ForbidResult();
        }
    }
}
