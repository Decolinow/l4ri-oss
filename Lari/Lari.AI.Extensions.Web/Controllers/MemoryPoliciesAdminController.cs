using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// R5.5: tenant-scoped memory policy
/// template CRUD. Policies carry a <see cref="MemoryConfig"/> (active tiers,
/// ranking, reranking, auto-injection) and can be bound to agents (see
/// <c>AdminController</c>, R5.5).
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.KnowledgeManage)]
[RequireTenantClaim]
[Route("api/admin/memory/policies")]
public sealed class MemoryPoliciesAdminController : ControllerBase
{
    private readonly IMemoryPolicyTemplateStore _policies;
    private readonly IChatClientProvider? _chatClients;

    /// <summary>Creates the controller.</summary>
    /// <param name="policies">Store of the tenant's memory policy templates.</param>
    /// <param name="chatClients">Optional registry of chat clients; when present, a <c>RerankModelId</c> must name a registered client.</param>
    public MemoryPoliciesAdminController(IMemoryPolicyTemplateStore policies, IChatClientProvider? chatClients = null)
    {
        _policies = policies;
        _chatClients = chatClients;
    }

    /// <summary>
    /// <c>GET api/admin/memory/policies</c>. Lists the memory policy templates of the caller's tenant. Needs <c>lari.knowledge.manage</c>.
    /// Returns 200 with the policies.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpGet]
    [AgentManagersMayRead]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Ok(await _policies.ListAsync(TenantId, cancellationToken));

    /// <summary>
    /// <c>GET api/admin/memory/policies/{policyId}</c>. One policy template of the tenant. Needs <c>lari.knowledge.manage</c>. Returns 200 with the
    /// policy, or 404 when it does not exist in the tenant.
    /// </summary>
    /// <param name="policyId">The policy id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpGet("{policyId:guid}")]
    [AgentManagersMayRead]
    public async Task<IActionResult> Get(
        Guid policyId,
        CancellationToken cancellationToken)
        => await _policies.GetAsync(policyId, TenantId, cancellationToken) is { } policy
            ? Ok(policy)
            : NotFound();

    /// <summary>
    /// <c>POST api/admin/memory/policies</c>. Creates a policy template from a <see cref="SaveMemoryPolicyRequest"/>; fields left out of the
    /// config keep the defaults of <c>MemoryConfig.CreateDefault</c>. Needs <c>lari.knowledge.manage</c>. Returns 201 with the policy and a
    /// <c>Location</c> to <see cref="Get"/>; 400 when the name is blank or over 120 characters, a tier is not FullText, Vector or Graph, or the
    /// retrieval settings fail the shared memory configuration validation; 409 <c>{ message }</c> when another policy of the tenant already
    /// has the name (compared case-insensitively, ignoring surrounding spaces).
    /// </summary>
    /// <param name="request">The policy to create.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] SaveMemoryPolicyRequest request,
        CancellationToken cancellationToken)
    {
        var validation = Validate(request);
        if (validation is not null)
        {
            return BadRequest(new { message = validation });
        }

        var existing = await _policies.ListAsync(TenantId, cancellationToken);
        if (existing.Any(policy =>
                policy.Name.Equals(request.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return Conflict(new
            {
                message = "A policy with this name already exists in the tenant."
            });
        }

        var policy = new MemoryPolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Name = request.Name.Trim(),
            Description = request.Description?.Trim() ?? string.Empty,
            Config = BuildConfig(request.Config),
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
        };
        await _policies.UpsertAsync(policy, cancellationToken);
        return CreatedAtAction(nameof(Get), new { policyId = policy.Id }, policy);
    }

    /// <summary>
    /// <c>PUT api/admin/memory/policies/{policyId}</c>. Replaces the name and description of a policy and, when the request carries a config,
    /// rebuilds its config from the defaults plus the fields sent (fields left out go back to their defaults, they do not keep the stored
    /// value); a request without a config keeps the stored one. Needs <c>lari.knowledge.manage</c>. Returns 200 with the updated policy; 400 for
    /// the validation failures of <see cref="Create"/>; 409 <c>{ message }</c> for a name taken by a different policy; 404 when the policy does not exist in
    /// the tenant.
    /// </summary>
    /// <param name="policyId">The policy id.</param>
    /// <param name="request">The new content.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPut("{policyId:guid}")]
    public async Task<IActionResult> Update(
        Guid policyId,
        [FromBody] SaveMemoryPolicyRequest request,
        CancellationToken cancellationToken)
    {
        var validation = Validate(request);
        if (validation is not null)
        {
            return BadRequest(new { message = validation });
        }

        var existing = await _policies.GetAsync(policyId, TenantId, cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        var duplicate = (await _policies.ListAsync(TenantId, cancellationToken))
            .Any(policy =>
                policy.Id != policyId
                && policy.Name.Equals(request.Name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            return Conflict(new
            {
                message = "A policy with this name already exists in the tenant."
            });
        }

        var updated = existing with
        {
            Name = request.Name.Trim(),
            Description = request.Description?.Trim() ?? string.Empty,
            Config = request.Config is null ? existing.Config : BuildConfig(request.Config),
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
        };
        await _policies.UpsertAsync(updated, cancellationToken);
        return Ok(updated);
    }

    /// <summary>
    /// <c>DELETE api/admin/memory/policies/{policyId}</c>. Deletes a policy template of the tenant. Needs <c>lari.knowledge.manage</c>. Returns 204,
    /// or 404 when it does not exist in the tenant.
    /// </summary>
    /// <param name="policyId">The policy id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpDelete("{policyId:guid}")]
    public async Task<IActionResult> Delete(
        Guid policyId,
        CancellationToken cancellationToken)
        => await _policies.DeleteAsync(policyId, TenantId, cancellationToken)
            ? NoContent()
            : NotFound();

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId)
            ?? throw new InvalidOperationException("The tenant claim is required: [RequireTenantClaim] answers 401 before an action runs.");

    private string? Validate(SaveMemoryPolicyRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "Provide the policy name.";
        }

        if (request.Name.Trim().Length > 120)
        {
            return "The policy name must be at most 120 characters.";
        }

        if (request.Config is not { } dto)
        {
            return null;
        }

        if (dto.ActiveTiers is not null)
        {
            foreach (var tier in dto.ActiveTiers)
            {
                if (!Enum.TryParse<MemoryTierKind>(tier, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                {
                    return $"Unknown memory tier '{tier}'. Valid values: FullText, Vector, Graph.";
                }
            }
        }

        // The same rules as the tenant and agent ranking route: one validation for both.
        return MemoryConfigValidation.Validate(
            BuildConfig(dto),
            _chatClients?.GetRegisteredClientNames(),
            requireTiers: true);
    }

    private static MemoryConfig BuildConfig(MemoryConfigDto? dto)
    {
        if (dto is null)
        {
            return MemoryConfig.CreateDefault();
        }

        var config = MemoryConfig.CreateDefault();
        if (dto.ActiveTiers is not null)
        {
            var tiers = dto.ActiveTiers
                .Select(tier => Enum.Parse<MemoryTierKind>(tier, ignoreCase: true))
                .Distinct()
                .ToArray();
            config = config with { ActiveTiers = tiers };
        }

        config = config with
        {
            Strategy = dto.Strategy ?? config.Strategy,
            TopKPerBackend = dto.TopKPerBackend ?? config.TopKPerBackend,
            FinalTopK = dto.FinalTopK ?? config.FinalTopK,
            MinScore = dto.MinScore ?? config.MinScore,
            RecencyHalfLifeHours = dto.RecencyHalfLifeHours ?? config.RecencyHalfLifeHours,
            ImportanceWeight = dto.ImportanceWeight ?? config.ImportanceWeight,
            EnableCrossEncoderRerank = dto.EnableCrossEncoderRerank ?? config.EnableCrossEncoderRerank,
            RerankModelId = string.IsNullOrWhiteSpace(dto.RerankModelId) ? config.RerankModelId : dto.RerankModelId.Trim(),
            AutoInjectIntoContext = dto.AutoInjectIntoContext ?? config.AutoInjectIntoContext,
            AutoInjectTokenBudget = dto.AutoInjectTokenBudget ?? config.AutoInjectTokenBudget,
            TierWeights = MemoryConfigValidation.NormalizeTierWeights(dto.TierWeights) ?? config.TierWeights,
            RrfK = dto.RrfK ?? config.RrfK,
            RerankCandidates = dto.RerankCandidates ?? config.RerankCandidates,
            AutoInjectUsePreviousMessage = dto.AutoInjectUsePreviousMessage ?? config.AutoInjectUsePreviousMessage,
            AutoInjectMinScore = dto.AutoInjectMinScore ?? config.AutoInjectMinScore
        };
        return config;
    }
}

/// <summary>Body of the create and update calls of a memory policy template.</summary>
/// <param name="Name">The policy name: required, at most 120 characters after trimming, unique in the tenant (case-insensitive).</param>
/// <param name="Description">Optional description; stored trimmed, empty when null.</param>
/// <param name="Config">Optional retrieval settings; see <see cref="MemoryConfigDto"/>.</param>
public sealed record SaveMemoryPolicyRequest(
    string Name,
    string? Description = null,
    MemoryConfigDto? Config = null);

/// <summary>
/// The retrieval settings of a memory policy as sent over HTTP. Every field is optional; a field left null takes the default of
/// <c>MemoryConfig</c>. The ranges below are those of the shared memory configuration validation.
/// </summary>
/// <param name="ActiveTiers">Tiers to search, by name (<c>FullText</c>, <c>Vector</c> or <c>Graph</c>, case-insensitive); at least one when sent. Default: FullText only.</param>
/// <param name="Strategy">How the tiers' results are combined. Default <c>ScoreMerge</c>.</param>
/// <param name="TopKPerBackend">Most candidates per tier, 1 to 50. Default 20.</param>
/// <param name="FinalTopK">Most memories returned, 1 to 20. Default 5.</param>
/// <param name="MinScore">Score floor from 0 to 1; memories below it are dropped. Default none.</param>
/// <param name="RecencyHalfLifeHours">Half-life of the recency boost in hours, not negative; 0 turns the boost off. Default 0.</param>
/// <param name="ImportanceWeight">Share of the recency/importance boost taken from the memory importance, 0 to 1. Default 0.</param>
/// <param name="EnableCrossEncoderRerank">Whether a model reranks the best candidates. Default false.</param>
/// <param name="RerankModelId">Name of the registered chat client that reranks; blank keeps the default chat model.</param>
/// <param name="AutoInjectIntoContext">Whether the best memories are added to the prompt automatically. Default false.</param>
/// <param name="AutoInjectTokenBudget">Token budget of the injected memories, 1 to 4000. Default 1000 when null.</param>
/// <param name="TierWeights">Weight of each tier (keys <c>fulltext</c>, <c>vector</c>, <c>graph</c>; values 0 to 1; at least one active tier above 0) for the fusion strategies.</param>
/// <param name="RrfK">The <c>k</c> of reciprocal rank fusion, 1 to 1000. Default 60 when null.</param>
/// <param name="RerankCandidates">How many candidates the reranker sees, 1 to 50. Default 20 when null.</param>
/// <param name="AutoInjectUsePreviousMessage">Whether a short follow-up is searched together with the previous user message when injecting. Default true.</param>
/// <param name="AutoInjectMinScore">Score from 0 to 1 a memory must reach to be injected automatically. Default none.</param>
public sealed record MemoryConfigDto(
    IReadOnlyList<string>? ActiveTiers = null,
    MemoryRankingStrategyKind? Strategy = null,
    int? TopKPerBackend = null,
    int? FinalTopK = null,
    double? MinScore = null,
    double? RecencyHalfLifeHours = null,
    double? ImportanceWeight = null,
    bool? EnableCrossEncoderRerank = null,
    string? RerankModelId = null,
    bool? AutoInjectIntoContext = null,
    int? AutoInjectTokenBudget = null,
    IReadOnlyDictionary<string, double>? TierWeights = null,
    int? RrfK = null,
    int? RerankCandidates = null,
    bool? AutoInjectUsePreviousMessage = null,
    double? AutoInjectMinScore = null);
