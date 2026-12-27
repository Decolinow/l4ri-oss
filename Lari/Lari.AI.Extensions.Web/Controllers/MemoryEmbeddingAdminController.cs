using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.MemoryGraph;
using Lari.AI.Extensions.Web.RateLimiting;
using Lari.AI.Runtime.Memory.Vector;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The embedding of the memory vector tier for the Administration, Memory screen: what the tenant uses now and what waits for a
/// re-embedding, the re-embedding and backfill runs (start, progress, cancel) and the vector job queue. Everything is scoped to the tenant
/// of the caller and needs <c>lari.knowledge.manage</c>; every change is written to the security audit trail (identifiers, counts and
/// codes only, never memory text). A run embeds the memories in the background (the vector job worker); it can be cancelled at any time.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.KnowledgeManage)]
[RequireTenantClaim]
[EnableRateLimiting(LariRateLimitPolicyNames.MemoryGraphPolicy)]
[Route("api/admin/memory/embedding")]
public sealed class MemoryEmbeddingAdminController : ControllerBase
{
    /// <summary>Most vector jobs one requeue call puts back to pending.</summary>
    public const int MaxRequeue = 1000;

    private const int MaxOffset = 100_000;

    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);

    private readonly IMemoryEmbeddingReindexAdmin? _admin;
    private readonly IMemoryVectorJobStore? _jobs;
    private readonly IModuleRegistry? _modules;
    private readonly IModuleEnablementStore? _enablement;
    private readonly ISecurityAuditStore? _audit;

    /// <summary>Creates the controller; every service is optional and a route answers 404 when the service it needs is missing.</summary>
    /// <param name="admin">Administration of the memory re-embedding runs.</param>
    /// <param name="jobs">Store of the vector jobs.</param>
    /// <param name="modules">Registry of the modules, used to validate the embedding module of a re-embedding run.</param>
    /// <param name="enablement">Per-tenant module enablement, used by the same validation.</param>
    /// <param name="audit">Security audit store for the change entries.</param>
    public MemoryEmbeddingAdminController(
        IMemoryEmbeddingReindexAdmin? admin = null,
        IMemoryVectorJobStore? jobs = null,
        IModuleRegistry? modules = null,
        IModuleEnablementStore? enablement = null,
        ISecurityAuditStore? audit = null)
    {
        _admin = admin;
        _jobs = jobs;
        _modules = modules;
        _enablement = enablement;
        _audit = audit;
    }

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string CallerId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    /// <summary>Whether the caller may see which user a memory belongs to (<c>lari.memories.read_all</c>, like the memory graph administration).</summary>
    private bool MayReadAll => LariAuthorization.Has(User, LariPermissions.MemoriesReadAll);

    /// <summary>
    /// The embedding in use (<c>active</c>, null until the first vector is written), the policy and what it resolves to (<c>effective</c>
    /// with its <c>source</c>), <c>pending</c> (the policy differs from the active profile: a re-embedding is needed),
    /// <c>hostDefaultChanged</c> with a warning, the current or last <c>run</c> with its <c>progress</c> (counts of the jobs of its
    /// generation and the percent), and the <c>queue</c> of the tenant (pending, running, failed and dead jobs; the age of the oldest
    /// pending job is the one of the whole host; dead jobs are kept 7 days).
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken cancellationToken)
    {
        if (_admin is null) return NotFound();

        var status = await _admin.GetStatusAsync(TenantId, cancellationToken);
        var view = status.Policy;
        return Ok(new
        {
            active = view.HasVectorData ? DescribeProfile(view.Effective) : (object?)null,
            policy = new { view.Policy.Module, view.Policy.Model, view.Policy.Dimensions },
            effective = new { view.Effective.Module, view.Effective.Model, view.Effective.Dimensions, view.Effective.Generation, source = view.Source },
            pending = view.Pending is null ? (object?)null : DescribeProfile(view.Pending),
            hostDefault = new { view.HostDefault.Module, view.HostDefault.Dimensions },
            view.HostDefaultChanged,
            hostDefaultWarning = view.HostDefaultChanged
                ? "The host default embedding (Rag:DefaultEmbeddingModule, Memory:EmbeddingDimensions) is no longer the one this tenant's vectors were made with. "
                  + "The recorded embedding stays in use. Restore the host setting, or set the embedding in the memory policy and start a re-embedding to adopt the new one."
                : null,
            view.HasVectorData,
            run = status.Run is null ? (object?)null : DescribeRun(status.Run),
            progress = status.Progress,
            queue = new
            {
                status.Queue.Pending,
                status.Queue.Running,
                status.Queue.Failed,
                status.Queue.Dead,
                oldestPendingAgeSeconds = status.Queue.OldestPendingHostWide is { } oldest
                    ? Math.Max(0, (DateTimeOffset.UtcNow - oldest).TotalSeconds)
                    : (double?)null,
                status.Queue.DeadRetentionDays
            }
        });
    }

    /// <summary>The body of <c>POST reindex</c>: <c>mode</c> is <c>reindex</c> or <c>backfill</c>; <c>embedding</c> (reindex only) is the new embedding, saved into the policy.</summary>
    public sealed record StartRequest(string? Mode, MemoryEmbeddingPolicyRequest? Embedding = null);

    /// <summary>
    /// Starts a run (<c>202</c> with the run). <c>reindex</c> re-embeds every live memory into a new generation with the embedding of the
    /// request (saved into the memory policy once the run is recorded), or of the saved policy when none is sent, then switches; the tenant
    /// keeps searching with the old vectors until then. <c>backfill</c> embeds the memories whose write did not reach the vector tier into
    /// the active generation. 409: a run is already active (<c>reindex_already_running</c>) or no vector tier is active
    /// (<c>vector_tier_inactive</c>); 400: <c>nothing_to_reindex</c> (the embedding is the one in use, or no vector was written yet).
    /// </summary>
    [HttpPost("reindex")]
    [EnableRateLimiting(LariRateLimitPolicyNames.MemoryGraphWritePolicy)]
    public async Task<IActionResult> Reindex([FromBody] StartRequest request, CancellationToken cancellationToken)
    {
        if (_admin is null) return NotFound();

        var modeText = request?.Mode?.Trim();
        MemoryReindexMode mode;
        if (string.Equals(modeText, "reindex", StringComparison.OrdinalIgnoreCase)) mode = MemoryReindexMode.Reindex;
        else if (string.Equals(modeText, "backfill", StringComparison.OrdinalIgnoreCase)) mode = MemoryReindexMode.Backfill;
        else return BadRequest(new { code = "invalid_mode", message = "mode must be reindex or backfill." });

        MemoryEmbeddingPolicy? embedding = null;
        if (request!.Embedding is { } embeddingRequest)
        {
            if (mode == MemoryReindexMode.Backfill)
            {
                return BadRequest(new { code = "embedding_not_allowed", message = "A backfill uses the embedding in use: send the embedding only with mode reindex." });
            }

            var validation = await new MemoryEmbeddingSelectionValidator(
                    _modules ?? throw new InvalidOperationException("No module registry."),
                    _enablement ?? throw new InvalidOperationException("No module enablement store."),
                    HttpContext.RequestServices.GetServices<IEmbeddingGeneratorFactory>())
                .ValidateAsync(TenantId, embeddingRequest, cancellationToken);
            if (!validation.IsValid)
            {
                return BadRequest(new { code = validation.Code, message = validation.Message });
            }

            embedding = validation.Policy;
        }

        var vectorActive = mode != MemoryReindexMode.Backfill || await IsVectorTierActiveAsync(cancellationToken);
        var result = await _admin.StartAsync(
            TenantId, mode, embedding, embeddingProvided: embedding is not null, CallerId, vectorActive, cancellationToken);
        switch (result.Outcome)
        {
            case MemoryReindexStartOutcome.Started:
                await RecordAsync(
                    SecurityAuditAction.MemoryEmbeddingReindexStarted,
                    result.Run!.Id,
                    new { mode = result.Run.Mode.ToString().ToLowerInvariant(), target = DescribeProfile(result.Run.Target) },
                    cancellationToken);
                return Accepted(DescribeRun(result.Run));
            case MemoryReindexStartOutcome.AlreadyRunning:
                return Conflict(new { code = "reindex_already_running", message = result.Message, run = result.Run is null ? (object?)null : DescribeRun(result.Run) });
            case MemoryReindexStartOutcome.NothingToReindex:
                return BadRequest(new { code = "nothing_to_reindex", message = result.Message });
            case MemoryReindexStartOutcome.VectorTierInactive:
                return Conflict(new { code = "vector_tier_inactive", message = result.Message });
            default:
                return Conflict(new { code = "state_conflict", message = result.Message });
        }
    }

    /// <summary>
    /// Asks the active run to stop. The service drops the target generation (its jobs and collections) and ends the run as Cancelled; the
    /// tenant keeps the embedding it has. A run that stopped on dead jobs can be cancelled too. 409 <c>no_active_run</c> when there is none.
    /// </summary>
    [HttpPost("reindex/cancel")]
    [EnableRateLimiting(LariRateLimitPolicyNames.MemoryGraphWritePolicy)]
    public async Task<IActionResult> Cancel(CancellationToken cancellationToken)
    {
        if (_admin is null) return NotFound();

        var run = await _admin.CancelAsync(TenantId, cancellationToken);
        if (run is null)
        {
            return Conflict(new { code = "no_active_run", message = "There is no re-embedding or backfill to cancel." });
        }

        await RecordAsync(SecurityAuditAction.MemoryEmbeddingReindexCancelled, run.Id, new { mode = run.Mode.ToString().ToLowerInvariant() }, cancellationToken);
        return Ok(DescribeRun(run));
    }

    /// <summary>
    /// The vector jobs of the tenant; <c>state</c> is a comma separated list, <c>generation</c> narrows to one generation. Error codes only,
    /// never memory text. The owner (<c>userId</c>) and the memory (<c>memoryId</c>) of a job are returned only to a caller with
    /// <c>lari.memories.read_all</c>, like the memory graph administration shows other users' memories; without it both are null (the job
    /// <c>id</c> stays usable for the requeue).
    /// </summary>
    [HttpGet("jobs")]
    public async Task<IActionResult> Jobs(
        [FromQuery] string? state, [FromQuery] int? generation, [FromQuery] int limit = 25, [FromQuery] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (_jobs is null) return NotFound();
        if (limit is < 1 or > 100 || offset is < 0 or > MaxOffset || generation is < 0)
        {
            return BadRequest(new { code = "invalid_paging", message = $"limit must be 1 to 100, offset 0 to {MaxOffset} and generation at least 0." });
        }

        var states = new List<MemoryVectorJobState>();
        foreach (var text in (state ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<MemoryVectorJobState>(text, ignoreCase: true, out var parsed) || text.All(char.IsDigit))
            {
                return BadRequest(new { code = "invalid_state", message = $"state must be a list of: {string.Join(", ", Enum.GetNames<MemoryVectorJobState>())}." });
            }

            states.Add(parsed);
        }

        var jobs = await _jobs.ListAsync(TenantId, null, states.Count == 0 ? null : states, generation, limit, offset, cancellationToken);
        var mayReadAll = MayReadAll;
        return Ok(new
        {
            limit,
            offset,
            items = jobs.Select(job => new
            {
                job.Id,
                userId = mayReadAll ? job.UserId : null,
                memoryId = mayReadAll ? job.MemoryId : null,
                job.Generation,
                kind = job.Kind.ToString(),
                state = job.State.ToString(),
                job.Attempts,
                job.NextAttemptAt,
                job.CreatedAt,
                job.UpdatedAt,
                job.ErrorCode,
                job.Reason
            })
        });
    }

    /// <summary>The body of <c>POST jobs/requeue</c>: the ids to requeue; no body or no <c>jobIds</c> member means every failed and dead job of the tenant (at most 1000). A list that holds no id is refused.</summary>
    public sealed record RequeueRequest(IReadOnlyList<string>? JobIds = null);

    /// <summary>
    /// Puts the failed and dead vector jobs back to pending: the listed <c>jobIds</c>, or every one of the tenant, at most 1000. A run that
    /// stopped on dead jobs continues. Returns <c>queued</c> and <c>runResumed</c>.
    /// </summary>
    [HttpPost("jobs/requeue")]
    [EnableRateLimiting(LariRateLimitPolicyNames.MemoryGraphWritePolicy)]
    public async Task<IActionResult> Requeue([FromBody] RequeueRequest? request, CancellationToken cancellationToken)
    {
        if (_admin is null) return NotFound();

        if (request?.JobIds is not null && !request.JobIds.Any(id => !string.IsNullOrWhiteSpace(id)))
        {
            // An empty or blank list must not turn into "requeue everything".
            return BadRequest(new { code = "invalid_request", message = "jobIds holds no job id. Omit jobIds to requeue every failed and dead job of the tenant." });
        }

        var ids = (request?.JobIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count > MaxRequeue)
        {
            return BadRequest(new { code = "invalid_request", message = $"At most {MaxRequeue} jobs can be requeued at once." });
        }

        var (queued, resumed) = await _admin.RequeueAsync(TenantId, ids.Count == 0 ? null : ids, MaxRequeue, cancellationToken);
        await RecordAsync(SecurityAuditAction.MemoryVectorJobsRequeued, "memory-vector-jobs", new { queued, runResumed = resumed }, cancellationToken);
        return Ok(new { queued, runResumed = resumed });
    }

    /// <summary>Whether a vector storage module is enabled for the tenant (the vector tier of the memory is active).</summary>
    private async Task<bool> IsVectorTierActiveAsync(CancellationToken cancellationToken)
    {
        if (_modules is null || _enablement is null) return true;

        foreach (var module in _modules.ListRegistered().Where(candidate => candidate.Category == ModuleCategory.VectorStorage))
        {
            if ((await _enablement.GetAsync(TenantId, module.Name, cancellationToken)).IsEnabled) return true;
        }

        return false;
    }

    private static object DescribeProfile(MemoryEmbeddingProfile profile)
        => new { profile.Module, profile.Model, profile.Dimensions, profile.Generation, Description = profile.Describe() };

    private static object DescribeRun(MemoryReindexRun run)
        => new
        {
            run.Id,
            mode = run.Mode.ToString().ToLowerInvariant(),
            state = run.State.ToString(),
            target = DescribeProfile(run.Target),
            run.StartedBy,
            run.CreatedAt,
            run.UpdatedAt,
            run.CompletedAt,
            run.Enqueued,
            run.EnumerationDone,
            run.CatchUpDone,
            run.CancelRequested,
            run.ErrorCode
        };

    /// <summary>One audit entry; an audit store that fails fails the request, so a change never goes unrecorded.</summary>
    private async Task RecordAsync(SecurityAuditAction action, string identifier, object detail, CancellationToken cancellationToken)
    {
        if (_audit is null) return;
        await _audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(), TenantId, CallerId, identifier, action, JsonSerializer.Serialize(detail, AuditJson), DateTimeOffset.UtcNow),
            cancellationToken);
    }
}
