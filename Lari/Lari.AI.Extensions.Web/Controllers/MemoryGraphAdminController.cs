using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Security;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Memory.Graph;
using Microsoft.Extensions.AI;
using Lari.AI.Extensions.Web.MemoryGraph;
using Lari.AI.Extensions.Web.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The memory graph for the Administration, Memory, Graph screen. Every user sees their own graph; the graph of another user needs
/// <c>lari.memories.read_all</c> and every such view writes one security audit entry (who, which user, which mode, which filters were set,
/// never the text). Tenant and user come from the caller, so a node or memory id of another user is 404. There is no re-extraction of
/// existing memories: only memories saved while the extraction is on are extracted, and failed jobs can be retried.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.KnowledgeManage)]
[RequireTenantClaim]
[EnableRateLimiting(LariRateLimitPolicyNames.MemoryGraphPolicy)]
[Route("api/admin/memory/graph")]
public sealed class MemoryGraphAdminController : ControllerBase
{
    /// <summary>Longest text, in characters, the extraction preview accepts.</summary>
    public const int PreviewMaxCharacters = 4000;
    /// <summary>Most jobs one retry call puts back to pending.</summary>
    public const int MaxRetry = 1000;

    private const int MaxOffset = 100_000;

    private readonly MemoryGraphReader _reader;
    private readonly IMemoryGraphStoreResolver? _stores;
    private readonly IMemoryGraphJobStore? _jobs;
    private readonly IMemoryGraphExtractor? _extractor;
    private readonly IMemoryGraphRecall? _recall;
    private readonly IMemoryService? _memory;
    private readonly ISecurityAuditStore? _audit;
    private readonly IMemoryGraphSettingsResolver? _settings;

    /// <summary>Creates the controller; every service is optional and a route answers 404 when the service it needs is missing.</summary>
    /// <param name="memoryAudit">Memory audit store the map view is read from.</param>
    /// <param name="stores">Resolver of the graph store active for the tenant.</param>
    /// <param name="jobs">Store of the graph extraction jobs.</param>
    /// <param name="extractor">Extractor used by the preview; its absence means the extraction is not available on the host.</param>
    /// <param name="recall">Graph recall; only its <c>Enabled</c> flag is reported in the status.</param>
    /// <param name="memory">Memory service used to read the full content of a memory.</param>
    /// <param name="audit">Security audit store for the view and retry entries.</param>
    /// <param name="settings">Resolver of the tenant's effective graph extraction settings.</param>
    public MemoryGraphAdminController(
        IMemoryAuditStore? memoryAudit = null,
        IMemoryGraphStoreResolver? stores = null,
        IMemoryGraphJobStore? jobs = null,
        IMemoryGraphExtractor? extractor = null,
        IMemoryGraphRecall? recall = null,
        IMemoryService? memory = null,
        ISecurityAuditStore? audit = null,
        IMemoryGraphSettingsResolver? settings = null)
    {
        _settings = settings;
        _reader = new MemoryGraphReader(memoryAudit, stores);
        _stores = stores;
        _jobs = jobs;
        _extractor = extractor;
        _recall = recall;
        _memory = memory;
        _audit = audit;
    }

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string CallerId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
    private bool MayReadAll => LariAuthorization.Has(User, LariPermissions.MemoriesReadAll);

    /// <summary>The target user: the caller by default; another user only with <c>lari.memories.read_all</c>.</summary>
    private bool TryResolveTarget(string? requested, out string target, out bool other)
    {
        target = string.IsNullOrWhiteSpace(requested) ? CallerId : requested.Trim();
        other = !string.Equals(target, CallerId, StringComparison.Ordinal);
        return !string.IsNullOrEmpty(target) && (!other || MayReadAll);
    }

    private IActionResult MissingPermission()
        => StatusCode(StatusCodes.Status403Forbidden, new
        {
            code = "permission_required",
            permission = LariPermissions.MemoriesReadAll,
            message = $"Reading the memory graph of another user needs the permission {LariPermissions.MemoriesReadAll}."
        });

    /// <summary>
    /// Whether the extraction is on for the tenant, whether a graph store is active, the recall switch and the job counts of the tenant
    /// (counts only, no user). <c>extraction</c> and <c>verification</c> report the effective provider and model and where each comes
    /// from (<c>policy</c>: the tenant memory policy, <c>host</c>: <c>Memory:Graph:*</c>, <c>tenant-default</c>: the default chat provider
    /// of the tenant); <c>hostEnabled</c> and <c>policySwitch</c> say why the extraction is on or off.
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken cancellationToken)
    {
        var handle = _stores is null ? null : await _stores.ResolveAsync(TenantId, cancellationToken);
        object? jobs = null;
        if (_jobs is not null)
        {
            var counts = await _jobs.CountAsync(TenantId, null, cancellationToken);
            jobs = counts.ByState.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value);
        }

        var settings = _extractor is null || _settings is null ? null : await _settings.GetAsync(TenantId, cancellationToken);
        var targets = settings is null ? null : await TryResolveTargetsAsync(settings, cancellationToken);
        return Ok(new
        {
            extractionEnabled = _extractor is not null && (settings?.Enabled ?? true),
            hostEnabled = _extractor is not null,
            policySwitch = settings?.PolicySwitch.ToString().ToLowerInvariant(),
            extraction = settings is null ? null : DescribeTarget(settings.Extraction, targets?.Extraction, null),
            verification = settings is null
                ? null
                : new
                {
                    mode = settings.VerificationMode.ToString(),
                    modeSource = settings.VerificationModeSource,
                    inheritsExtraction = settings.VerificationInheritsExtraction,
                    target = settings.VerificationInheritsExtraction
                        ? DescribeTarget(settings.Verification, targets?.Extraction, null)
                        : DescribeTarget(settings.Verification, targets?.Verification, targets?.Extraction)
                },
            minConfidence = settings?.MinConfidence,
            minConfidenceSource = settings?.MinConfidenceSource,
            extractorVersion = _extractor?.Version,
            graphStore = handle?.StoreKind,
            entitiesAvailable = handle is not null,
            recallEnabled = _recall?.Enabled == true,
            canReadOtherUsers = MayReadAll,
            jobs
        });
    }

    /// <summary>The users that have a graph, with their counts (needs <c>lari.memories.read_all</c>). Audited.</summary>
    [HttpGet("users")]
    public async Task<IActionResult> Users(
        [FromQuery] string? q, [FromQuery] int limit = 25, [FromQuery] int offset = 0, CancellationToken cancellationToken = default)
    {
        if (!MayReadAll) return MissingPermission();
        if (limit is < 1 or > 100 || offset is < 0 or > MaxOffset || q is { Length: > 100 })
        {
            return BadRequest(new { code = "invalid_paging", message = $"limit must be 1 to 100, offset 0 to {MaxOffset} and q at most 100 characters." });
        }

        var handle = _stores is null ? null : await _stores.ResolveAsync(TenantId, cancellationToken);
        if (handle is null) return Unavailable();

        var users = await handle.Explorer.ListUsersAsync(TenantId, string.IsNullOrWhiteSpace(q) ? null : q.Trim(), limit, offset, cancellationToken);
        await RecordAsync(SecurityAuditAction.MemoryGraphViewed, "*", new { mode = "users", returned = users.Count }, cancellationToken);
        return Ok(new { limit, offset, items = users });
    }

    /// <summary>The graph of one user: <c>mode=map</c> (default, from the audit store) or <c>mode=entities</c>. A <c>userId</c> other than the caller's needs <c>lari.memories.read_all</c>.</summary>
    [HttpGet]
    public async Task<IActionResult> Graph([FromQuery] MemoryGraphQuery query, CancellationToken cancellationToken)
    {
        if (!TryResolveTarget(query.UserId, out var target, out var other)) return MissingPermission();

        var result = await _reader.ReadAsync(TenantId, target, query, cancellationToken);
        if (result.Error is { } error) return StatusCode(error.Status, new { code = error.Code, message = error.Message });

        Lari.AI.Runtime.LariDiagnostics.MemoryGraphViewRequestsCounter.Add(
            1,
            new KeyValuePair<string, object?>("mode", result.Mode),
            new KeyValuePair<string, object?>("scope", other ? "other" : "own"));

        if (other)
        {
            await RecordAsync(
                SecurityAuditAction.MemoryGraphViewed,
                target,
                new { mode = result.Mode, filters = result.FilterNames, nodes = result.View!.Nodes.Count },
                cancellationToken);
        }

        return Ok(new
        {
            mode = result.Mode,
            userId = target,
            nodes = result.View!.Nodes,
            edges = result.View.Edges,
            totals = result.View.Totals,
            truncated = result.View.Truncated,
            extractorVersion = result.View.ExtractorVersion
        });
    }

    /// <summary>One entity with its neighbours and the quotes behind them; 404 when it is not in the graph of the target user.</summary>
    [HttpGet("nodes/{nodeId}")]
    public async Task<IActionResult> Node(
        string nodeId, [FromQuery] string? userId, [FromQuery] int neighbours = 25, [FromQuery] int evidence = 25, CancellationToken cancellationToken = default)
    {
        if (!TryResolveTarget(userId, out var target, out var other)) return MissingPermission();
        if (string.IsNullOrWhiteSpace(nodeId) || nodeId.Length > 200 || neighbours is < 1 or > 100 || evidence is < 1 or > 100)
        {
            return BadRequest(new { code = "invalid_request", message = "nodeId is required and neighbours and evidence must be 1 to 100." });
        }

        var handle = _stores is null ? null : await _stores.ResolveAsync(TenantId, cancellationToken);
        if (handle is null) return Unavailable();

        var detail = await handle.Explorer.GetNodeAsync(TenantId, target, nodeId.Trim(), neighbours, evidence, cancellationToken);
        if (detail is null) return NotFound();

        if (other)
        {
            await RecordAsync(SecurityAuditAction.MemoryGraphViewed, target, new { mode = "node", nodeId = detail.Node.Id }, cancellationToken);
        }

        return Ok(detail);
    }

    /// <summary>What the graph holds about one memory, and its full content when the memory can be read; 404 when it is not the target user's.</summary>
    [HttpGet("memories/{memoryId}")]
    public async Task<IActionResult> Memory(string memoryId, [FromQuery] string? userId, CancellationToken cancellationToken)
    {
        if (!TryResolveTarget(userId, out var target, out var other)) return MissingPermission();
        if (string.IsNullOrWhiteSpace(memoryId) || memoryId.Length > 200) return NotFound();

        var id = memoryId.Trim();
        var handle = _stores is null ? null : await _stores.ResolveAsync(TenantId, cancellationToken);
        var detail = handle is null ? null : await handle.Explorer.GetMemoryAsync(TenantId, target, id, cancellationToken);
        var memory = _memory is null ? null : await _memory.GetAsync(TenantId, target, id, cancellationToken);
        if (detail is null && memory is null) return NotFound();

        if (other)
        {
            await RecordAsync(SecurityAuditAction.MemoryGraphMemoryRead, id, new { userId = target }, cancellationToken);
        }

        return Ok(new
        {
            memoryId = id,
            userId = target,
            content = memory?.Content,
            category = memory?.Category,
            tags = memory?.Tags,
            createdAt = memory?.CreatedAt,
            graph = detail
        });
    }

    /// <summary>The extraction jobs; <c>state</c> is a comma separated list. Of the caller by default; <c>all</c> or another user needs <c>lari.memories.read_all</c>.</summary>
    [HttpGet("jobs")]
    public async Task<IActionResult> Jobs(
        [FromQuery] string? userId, [FromQuery] string? state, [FromQuery] int limit = 25, [FromQuery] int offset = 0,
        [FromQuery] bool all = false, CancellationToken cancellationToken = default)
    {
        if (_jobs is null) return NotFound();
        if (limit is < 1 or > 100 || offset is < 0 or > MaxOffset) return BadRequest(new { code = "invalid_paging", message = $"limit must be 1 to 100 and offset 0 to {MaxOffset}." });

        string? scope = null;
        if (!all)
        {
            if (!TryResolveTarget(userId, out var target, out _)) return MissingPermission();
            scope = target;
        }
        else if (!MayReadAll)
        {
            return MissingPermission();
        }

        var states = new List<MemoryGraphJobState>();
        foreach (var text in (state ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<MemoryGraphJobState>(text, ignoreCase: true, out var parsed))
            {
                return BadRequest(new { code = "invalid_state", message = $"state must be a list of: {string.Join(", ", Enum.GetNames<MemoryGraphJobState>())}." });
            }

            states.Add(parsed);
        }

        var jobs = await _jobs.ListAsync(TenantId, scope, states.Count == 0 ? null : states, limit, offset, cancellationToken);
        return Ok(new
        {
            limit,
            offset,
            items = jobs.Select(job => new
            {
                job.Id,
                job.UserId,
                job.MemoryId,
                state = job.State.ToString(),
                job.Attempts,
                job.NextAttemptAt,
                job.CreatedAt,
                job.UpdatedAt,
                job.ErrorCode,
                job.ExtractorVersion,
                counts = job.Counts
            })
        });
    }

    /// <summary>Body of the job retry call.</summary>
    /// <param name="JobIds">Ids of the jobs to retry; with none, <paramref name="All"/> must be true.</param>
    /// <param name="UserId">The user whose jobs to retry; another user than the caller needs <c>lari.memories.read_all</c>. With <paramref name="All"/>, no ids and no user, a holder of that permission retries the whole tenant.</param>
    /// <param name="All">True to retry every failed, dead or skipped job in scope instead of listing ids.</param>
    public sealed record RetryRequest(IReadOnlyList<string>? JobIds, string? UserId, bool All = false);

    /// <summary>
    /// Puts failed, dead or skipped jobs back to pending: the listed <c>jobIds</c>, or with <c>all</c> every one of the user (of the
    /// whole tenant when the caller has <c>lari.memories.read_all</c> and names no user), at most 1000. Audited.
    /// </summary>
    [HttpPost("jobs/retry")]
    [EnableRateLimiting(LariRateLimitPolicyNames.MemoryGraphWritePolicy)]
    public async Task<IActionResult> Retry([FromBody] RetryRequest request, CancellationToken cancellationToken)
    {
        if (_jobs is null) return NotFound();
        var ids = (request?.JobIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0 && request?.All != true)
        {
            return BadRequest(new { code = "invalid_request", message = "Give jobIds or set all to true." });
        }

        if (ids.Count > MaxRetry) return BadRequest(new { code = "invalid_request", message = $"At most {MaxRetry} jobs can be retried at once." });

        string? scope;
        if (string.IsNullOrWhiteSpace(request?.UserId) && ids.Count == 0 && MayReadAll)
        {
            scope = null;
        }
        else
        {
            if (!TryResolveTarget(request?.UserId, out var target, out _)) return MissingPermission();
            scope = target;
        }

        // Job ids name the jobs of the caller unless the caller may read every user.
        if (ids.Count > 0 && !MayReadAll) scope = CallerId;

        var queued = await _jobs.RequeueAsync(
            TenantId, scope, ids.Count == 0 ? null : ids, MaxRetry, DateTimeOffset.UtcNow, cancellationToken);
        await RecordAsync(SecurityAuditAction.MemoryGraphJobsRetried, scope ?? "*", new { queued }, cancellationToken);
        return Ok(new { queued });
    }

    /// <summary>Body of the extraction preview call.</summary>
    /// <param name="Content">The text to extract from, at most 4000 characters.</param>
    /// <param name="Language">Optional language hint for the extraction.</param>
    public sealed record PreviewRequest(string? Content, string? Language);

    /// <summary>
    /// A dry run: extracts the text with the configured chat client and returns the entities, relations and counts. Nothing is written
    /// and no job is queued. The call is billed like an extraction. At most 4000 characters; 409 when the extraction is off.
    /// </summary>
    [HttpPost("extraction/preview")]
    [EnableRateLimiting(LariRateLimitPolicyNames.MemoryGraphWritePolicy)]
    public async Task<IActionResult> Preview([FromBody] PreviewRequest request, CancellationToken cancellationToken)
    {
        if (_extractor is null)
        {
            return Conflict(new { code = "extraction_disabled", message = "The memory graph extraction is off (Memory:Graph:Enabled)." });
        }

        var settings = _settings is null ? null : await _settings.GetAsync(TenantId, cancellationToken);
        if (settings is { PolicySwitch: MemoryGraphExtractionSwitch.Off })
        {
            return Conflict(new
            {
                code = "extraction_disabled_by_policy",
                message = "The memory graph extraction is switched off in the memory policy of this tenant."
            });
        }

        var content = request?.Content?.Trim();
        if (string.IsNullOrEmpty(content)) return BadRequest(new { code = "invalid_text", message = "content is required." });
        if (content.Length > PreviewMaxCharacters)
        {
            return BadRequest(new { code = "invalid_text", message = $"content must be at most {PreviewMaxCharacters} characters." });
        }

        try
        {
            // The extractor attributes its model call through the ambient scope: without it the preview would be neither billed nor recorded.
            using var usage = ModelCallUsageScope.Begin(new ModelCallAttribution(TenantId, CallerId));
            var extraction = await _extractor.ExtractAsync(
                new MemoryGraphExtractionRequest(TenantId, CallerId, "preview", content, request?.Language), cancellationToken);
            var labels = extraction.Entities.ToDictionary(entity => entity.Id, entity => entity.Name, StringComparer.Ordinal);
            string Label(string id) => id == MemoryGraphVocabulary.UserSubject ? id : labels.GetValueOrDefault(id, id);
            var targets = settings is null ? null : await TryResolveTargetsAsync(settings, cancellationToken);
            return Ok(new
            {
                extractorVersion = _extractor.Version,
                extraction = settings is null ? null : DescribeTarget(settings.Extraction, targets?.Extraction, null),
                entities = extraction.Entities.Select(entity => new
                {
                    id = entity.Id,
                    name = entity.Name,
                    type = entity.Type,
                    aliases = entity.Aliases,
                    confidence = entity.Confidence,
                    quote = entity.Evidence.Quote,
                    start = entity.Evidence.Start,
                    end = entity.Evidence.End,
                    grounding = entity.Evidence.Grounding.ToString().ToLowerInvariant()
                }),
                relations = extraction.Relations.Select(relation => new
                {
                    id = relation.Id,
                    sourceId = relation.SourceId,
                    sourceLabel = Label(relation.SourceId),
                    type = relation.Type,
                    targetId = relation.TargetId,
                    targetLabel = Label(relation.TargetId),
                    polarity = relation.Polarity.ToString().ToLowerInvariant(),
                    verified = relation.Verified,
                    confidence = relation.Confidence,
                    quote = relation.Evidence.Quote
                }),
                stats = extraction.Stats
            });
        }
        catch (MemoryGraphExtractionException exception)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { code = exception.Code, message = "The extraction could not finish." });
        }
    }

    private async Task<MemoryGraphTargets?> TryResolveTargetsAsync(MemoryGraphTenantSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            return await _settings!.ResolveTargetsAsync(settings, TenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The provider, model and source of one pass. The source is the one of the target that is actually used: a provider chosen by the
    /// policy that is not usable shows the host default. A name that was not chosen anywhere is the one the client reports.
    /// </summary>
    private static object DescribeTarget(MemoryGraphSelection selection, MemoryGraphCallTarget? target, MemoryGraphCallTarget? extraction)
    {
        var usesSelection = target is null || target.Source == selection.Source;
        var client = target?.Client ?? extraction?.Client;
        var metadata = client?.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata;
        var provider = (usesSelection ? selection.Provider : null) ?? metadata?.ProviderName;
        var model = target is null ? selection.Model : target.ModelId;
        return new
        {
            provider,
            model = string.IsNullOrWhiteSpace(model) ? metadata?.DefaultModelId : model,
            source = target?.Source ?? selection.Source
        };
    }

    private IActionResult Unavailable()
        => Conflict(new { code = "graph_store_unavailable", message = "No graph storage module is active." });

    /// <summary>One audit entry; an audit store that fails fails the request, because reading another user's graph must not go unrecorded.</summary>
    private async Task RecordAsync(SecurityAuditAction action, string identifier, object detail, CancellationToken cancellationToken)
    {
        if (_audit is null) return;
        await _audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(), TenantId, CallerId, identifier, action, JsonSerializer.Serialize(detail), DateTimeOffset.UtcNow),
            cancellationToken);
    }
}
