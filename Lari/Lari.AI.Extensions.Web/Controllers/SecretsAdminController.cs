using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Tenant-scoped secret store administration at <c>api/admin/secrets</c>. Requires the <c>lari.secrets.manage</c>
/// permission policy and a tenant claim (a principal without one gets <c>401</c>). Secret values are encrypted
/// before they are stored and are never returned; only keys are listed. Keys reserved for OAuth connections of
/// MCP servers are invisible and untouchable here.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.SecretsManage)]
[RequireTenantClaim]
[Route("api/admin/secrets")]
public sealed class SecretsAdminController : ControllerBase
{
    private readonly ISecretStore _secretStore;
    private readonly ISecretEncryptionService _encryptionService;

    /// <summary>Creates the controller.</summary>
    /// <param name="secretStore">Persistence for the encrypted secret records, scoped per tenant.</param>
    /// <param name="encryptionService">Encrypts submitted values before they are stored.</param>
    public SecretsAdminController(
        ISecretStore secretStore,
        ISecretEncryptionService encryptionService)
    {
        _secretStore = secretStore;
        _encryptionService = encryptionService;
    }

    /// <summary>
    /// <c>GET api/admin/secrets</c>. Lists the keys (never the values) of the tenant's secrets, excluding the
    /// reserved MCP OAuth keys.
    /// </summary>
    /// <param name="cancellationToken">Cancels the store call.</param>
    /// <returns><c>200</c> with a JSON array of key strings.</returns>
    [HttpGet]
    public async Task<IActionResult> ListSecrets(CancellationToken cancellationToken)
    {
        var secrets = await _secretStore.ListAsync(TenantId, cancellationToken);
        // The tokens of OAuth-connected MCP servers are not user secrets: they are neither listed nor editable here.
        return Ok(secrets.Where(s => !McpOAuthSecretKeys.IsReserved(s.Key)).Select(s => s.Key));
    }

    /// <summary>
    /// <c>POST api/admin/secrets</c>. Creates or overwrites (upsert) the tenant's secret under <c>Key</c>,
    /// encrypting <c>Value</c> first. The creation and update timestamps are both set to the current UTC time.
    /// </summary>
    /// <param name="request">Body with the required <c>Key</c> and <c>Value</c>.</param>
    /// <param name="cancellationToken">Cancels the store call.</param>
    /// <returns><c>204</c> when stored; <c>400</c> when the key or value is blank, or when the key uses a prefix
    /// reserved for MCP OAuth connections.</returns>
    [HttpPost]
    public async Task<IActionResult> SetSecret(
        [FromBody] SetSecretRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Key) || string.IsNullOrWhiteSpace(request.Value))
        {
            return BadRequest("Key and value are required.");
        }

        if (McpOAuthSecretKeys.IsReserved(request.Key))
        {
            return BadRequest(
                $"The key prefixes '{McpOAuthSecretKeys.TokenPrefix}' and '{McpOAuthSecretKeys.ClientPrefix}' are reserved for OAuth connections of MCP servers.");
        }

        var (encryptedValue, iv) = _encryptionService.Encrypt(request.Value);
        var now = DateTimeOffset.UtcNow;
        var record = new SecretRecord(
            TenantId,
            request.Key,
            encryptedValue,
            iv,
            now,
            now
        );

        await _secretStore.UpsertAsync(record, cancellationToken);
        return NoContent();
    }

    /// <summary><c>DELETE api/admin/secrets/{key}</c>. Deletes the tenant's secret with the given key.</summary>
    /// <param name="key">The secret key from the route.</param>
    /// <param name="cancellationToken">Cancels the store call.</param>
    /// <returns><c>204</c> when deleted; <c>404</c> when no such secret exists or the key is reserved for MCP
    /// OAuth connections.</returns>
    [HttpDelete("{key}")]
    public async Task<IActionResult> DeleteSecret(string key, CancellationToken cancellationToken)
    {
        if (McpOAuthSecretKeys.IsReserved(key))
        {
            return NotFound();
        }

        var deleted = await _secretStore.DeleteAsync(TenantId, key, cancellationToken);
        return deleted ? NoContent() : NotFound();
    }

    private string TenantId => User.FindFirst(LariClaimTypes.TenantId)?.Value ?? "default";
}

/// <summary>Request body of <c>POST api/admin/secrets</c>.</summary>
public sealed class SetSecretRequest
{
    /// <summary>
    /// The secret key. Required (blank is rejected with <c>400</c>); must not start with a prefix reserved for
    /// MCP OAuth connections.
    /// </summary>
    public required string Key { get; init; }
    /// <summary>
    /// The plain-text secret value. Required (blank is rejected with <c>400</c>); encrypted before it is stored
    /// and never returned.
    /// </summary>
    public required string Value { get; init; }
}
