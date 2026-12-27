using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// R5.1: tenant-scoped RAG policy
/// template CRUD. Policies carry a <see cref="HybridSearchConfig"/>, optional
/// <see cref="ChunkingOptions"/>, and the query-log toggle, and can be bound
/// to agents (see <c>AdminController</c>, R5.5). Chunking is an ingestion
/// default selected with <c>policyId</c> on the admin upload, preview and
/// import routes (<c>RagAdminController</c>). <c>PUT</c> keeps the stored
/// value when <c>chunking</c> is omitted; <c>clearChunking: true</c> removes it.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.KnowledgeManage)]
[RequireTenantClaim]
[Route("api/admin/rag/policies")]
public sealed class RagPoliciesAdminController : ControllerBase
{
    private readonly IRagPolicyStore _policies;
    private readonly IChatClientProvider? _chatClients;

    private readonly IAgentRegistry? _agents;

    /// <summary>Creates the controller.</summary>
    /// <param name="policies">Tenant-scoped store of RAG policies.</param>
    /// <param name="chatClients">Chat client provider used to check that a configured rerank model exists; when <see langword="null"/> the rerank model is not checked against a provider.</param>
    /// <param name="agents">Agent registry used to tell which agents use each policy.</param>
    public RagPoliciesAdminController(IRagPolicyStore policies, IChatClientProvider? chatClients = null, IAgentRegistry? agents = null)
    {
        _agents = agents;
        _policies = policies;
        _chatClients = chatClients;
    }

    /// <summary><c>GET api/admin/rag/policies</c>. Requires <c>lari.knowledge.manage</c> and a tenant claim. Lists the caller's tenant policies.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the list of policies; <c>401</c> without a tenant claim; <c>403</c> <c>permission_required</c> without the permission.</returns>
    [HttpGet]
    [AgentManagersMayRead]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Ok(await _policies.ListAsync(TenantId, cancellationToken));

    /// <summary><c>GET api/admin/rag/policies/usage</c>. The agents of the tenant that use each policy.</summary>
    [HttpGet("usage")]
    [AgentManagersMayRead]
    public async Task<IActionResult> Usage(CancellationToken cancellationToken)
    {
        IReadOnlyList<Lari.AI.Core.Agents.Domain.AgentDefinition> agents =
            _agents is null ? [] : await _agents.ListAsync(TenantId, cancellationToken);
        return Ok(agents
            .Where(agent => agent.RagPolicyId is not null)
            .GroupBy(agent => agent.RagPolicyId!.Value)
            .Select(group => new RagPolicyUsage(group.Key, group.Select(agent => agent.Name).Order(StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList());
    }

    // One default per tenant: marking a policy takes the mark off the others.
    private async Task UnmarkOtherDefaultsAsync(Guid policyId, CancellationToken cancellationToken)
    {
        foreach (var other in await _policies.ListAsync(TenantId, cancellationToken))
        {
            if (other.Id != policyId && other.IsTenantDefault)
            {
                await _policies.UpsertAsync(other with { IsTenantDefault = false }, cancellationToken);
            }
        }
    }

    /// <summary><c>GET api/admin/rag/policies/{policyId}</c>. Requires <c>lari.knowledge.manage</c> and a tenant claim. Reads one policy of the caller's tenant.</summary>
    /// <param name="policyId">Policy id (a GUID route segment).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the policy; <c>404</c> when it does not exist in the tenant; <c>401</c> / <c>403</c> as for the list.</returns>
    [HttpGet("{policyId:guid}")]
    [AgentManagersMayRead]
    public async Task<IActionResult> Get(
        Guid policyId,
        CancellationToken cancellationToken)
        => await _policies.GetAsync(policyId, TenantId, cancellationToken) is { } policy
            ? Ok(policy)
            : NotFound();

    /// <summary>
    /// <c>POST api/admin/rag/policies</c>. Requires <c>lari.knowledge.manage</c> and a tenant claim. Creates a policy. The name is trimmed,
    /// required, at most 120 characters and unique within the tenant (case-insensitive). Omitted hybrid search defaults to
    /// <see cref="HybridSearchConfig.CreateDefault"/> and the query log defaults to enabled; the hybrid configuration, the rerank model and
    /// the chunking options are validated.
    /// </summary>
    /// <param name="request">The policy to create.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>201</c> with the created policy (location is <see cref="Get"/>); <c>400</c> <c>{ message }</c> for a validation failure; <c>409</c> <c>{ message }</c> for a duplicate name; <c>401</c> / <c>403</c> as for the list.</returns>
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] SaveRagPolicyRequest request,
        CancellationToken cancellationToken)
    {
        try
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

            var policy = new RagPolicy
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                Name = request.Name.Trim(),
                Description = request.Description?.Trim() ?? string.Empty,
                HybridSearch = request.HybridSearch ?? HybridSearchConfig.CreateDefault(),
                Chunking = request.Chunking,
                QueryLogEnabled = request.QueryLogEnabled ?? true,
                IsTenantDefault = request.IsTenantDefault ?? false,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
            };
            await _policies.UpsertAsync(policy, cancellationToken);
            if (policy.IsTenantDefault)
            {
                await UnmarkOtherDefaultsAsync(policy.Id, cancellationToken);
            }

            return CreatedAtAction(nameof(Get), new { policyId = policy.Id }, policy);
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>PUT api/admin/rag/policies/{policyId}</c>. Requires <c>lari.knowledge.manage</c> and a tenant claim. Updates a policy. Omitted
    /// <c>hybridSearch</c>, <c>chunking</c> and <c>queryLogEnabled</c> keep the stored value; <c>clearChunking: true</c> removes the chunking options
    /// (and cannot be combined with <c>chunking</c>). Same name and validation rules as create.
    /// </summary>
    /// <param name="policyId">Policy id (a GUID route segment).</param>
    /// <param name="request">The new values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the updated policy; <c>400</c> <c>{ message }</c> for a validation failure; <c>409</c> <c>{ message }</c> for a duplicate name; <c>404</c> when it does not exist in the tenant; <c>401</c> / <c>403</c> as for the list.</returns>
    [HttpPut("{policyId:guid}")]
    public async Task<IActionResult> Update(
        Guid policyId,
        [FromBody] SaveRagPolicyRequest request,
        CancellationToken cancellationToken)
    {
        try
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
                HybridSearch = request.HybridSearch ?? existing.HybridSearch,
                Chunking = request.ClearChunking == true
                    ? null
                    : request.Chunking ?? existing.Chunking,
                QueryLogEnabled = request.QueryLogEnabled ?? existing.QueryLogEnabled,
                IsTenantDefault = request.IsTenantDefault ?? existing.IsTenantDefault,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown"
            };
            await _policies.UpsertAsync(updated, cancellationToken);
            if (updated.IsTenantDefault)
            {
                await UnmarkOtherDefaultsAsync(updated.Id, cancellationToken);
            }

            return Ok(updated);
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>DELETE api/admin/rag/policies/{policyId}</c>. Requires <c>lari.knowledge.manage</c> and a tenant claim. Deletes a policy of the caller's tenant.</summary>
    /// <param name="policyId">Policy id (a GUID route segment).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>204</c> when deleted; <c>404</c> when it does not exist in the tenant; <c>401</c> / <c>403</c> as for the list.</returns>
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

    private string? Validate(SaveRagPolicyRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "Provide the policy name.";
        }

        if (request.Name.Trim().Length > 120)
        {
            return "The policy name must be at most 120 characters.";
        }

        if (request.HybridSearch is { } hybrid)
        {
            if (HybridSearchConfigValidation.Validate(hybrid) is { } configError)
            {
                return configError;
            }

            if (RerankModelValidation.Validate(hybrid, _chatClients) is { } rerankError)
            {
                return rerankError;
            }
        }

        if (request.Chunking is { } chunking)
        {
            if (request.ClearChunking == true)
            {
                return "Send either Chunking or ClearChunking = true, not both.";
            }

            // One rule for API and Core: ChunkingOptions.Validate() is the source of truth.
            try
            {
                chunking.Validate();
            }
            catch (ArgumentOutOfRangeException exception)
            {
                return exception.Message.Split(" (Parameter", 2)[0];
            }
        }

        return null;
    }
}

/// <summary>Body of the create and update calls of <c>api/admin/rag/policies</c>.</summary>
/// <param name="Name">Policy name; required, at most 120 characters after trimming, unique in the tenant.</param>
/// <param name="Description">Free-text description; trimmed, stored as empty when omitted.</param>
/// <param name="HybridSearch">Hybrid search configuration; on create defaults to <see cref="HybridSearchConfig.CreateDefault"/>, on update omitted keeps the stored value.</param>
/// <param name="Chunking">Default chunking options for ingestion; on update omitted keeps the stored value.</param>
/// <param name="QueryLogEnabled">Whether searches under this policy are query-logged; defaults to <see langword="true"/> on create, omitted keeps the stored value on update.</param>
/// <param name="ClearChunking">On update, <see langword="true"/> removes the stored chunking options; rejected together with <paramref name="Chunking"/>.</param>
/// <param name="IsTenantDefault">Makes this the search rule of the tenant; false when omitted on create, the stored value on update.</param>
public sealed record SaveRagPolicyRequest(
    string Name,
    string? Description = null,
    HybridSearchConfig? HybridSearch = null,
    ChunkingOptions? Chunking = null,
    bool? QueryLogEnabled = null,
    bool? ClearChunking = null,
    bool? IsTenantDefault = null);

/// <summary>The agents that use a RAG policy.</summary>
/// <param name="PolicyId">The policy.</param>
/// <param name="Agents">Names of the agents bound to it.</param>
public sealed record RagPolicyUsage(Guid PolicyId, IReadOnlyList<string> Agents);
