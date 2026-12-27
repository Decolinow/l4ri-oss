using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Prompts.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Tenant prompt catalogue. Requires <c>lari.agents.manage</c> and a tenant claim (401 without it). Keys are trimmed and lower-cased; an update
/// bumps the version.
/// </summary>
/// <param name="catalog">The prompt catalogue store.</param>
[ApiController]
[Authorize(Policy = LariPermissions.AgentsManage)]
[RequireTenantClaim]
[Route("api/admin/prompts")]
public sealed class PromptsAdminController(IPromptCatalog catalog) : ControllerBase
{
    /// <summary><c>GET api/admin/prompts</c>: the prompts visible to the caller's tenant (its own and shared ones), optionally for one owner module.</summary>
    /// <param name="ownerModule">Optional module filter (query string).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with an array of prompts (<c>key, displayName, description, content, ownerModule, tags, isEnabled, version, tenantId, createdAt, updatedAt, updatedBy, isShared</c>).</returns>
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? ownerModule,
        CancellationToken cancellationToken)
    {
        var prompts = await catalog.ListAsync(TenantId, ownerModule, cancellationToken);
        return Ok(prompts.Select(ToResponse));
    }

    /// <summary><c>GET api/admin/prompts/{key}</c>: one prompt by key (trimmed, case-insensitive).</summary>
    /// <param name="key">Prompt key.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>200 with the prompt; 404 when it does not exist.</returns>
    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key, CancellationToken cancellationToken)
    {
        var prompt = await catalog.GetAsync(NormalizeKey(key), TenantId, cancellationToken);
        return prompt is null ? NotFound() : Ok(ToResponse(prompt));
    }

    /// <summary><c>POST api/admin/prompts</c>: creates a tenant prompt at version 1. Requires <c>lari.agents.manage</c>.</summary>
    /// <param name="request">The prompt; the display name defaults to the key, the owner module to <c>prompts</c>, tags are trimmed, lower-cased and de-duplicated.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>201 with the prompt (Location points at <see cref="Get"/>); 409 when the tenant already has that key; 400 <c>{ message }</c> when the catalogue rejects the definition.</returns>
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] SavePromptRequest request,
        CancellationToken cancellationToken)
    {
        var key = request.Key?.Trim().ToLowerInvariant() ?? string.Empty;
        var existing = await catalog.ListAsync(TenantId, cancellationToken: cancellationToken);
        if (existing.Any(prompt =>
                prompt.TenantId == TenantId
                && prompt.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
        {
            return Conflict(new { message = $"A prompt '{key}' already exists in this tenant." });
        }

        if (SecretBindingGuard.RequiresSecretsPermission(request.Content, existing: null) && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return AccessResponses.PermissionRequired(LariPermissions.SecretsManage, "A prompt that reads a tenant secret also requires it, because the model receives the value and can repeat it.");
        }

        try
        {
            var prompt = ToDefinition(key, request, version: 1);
            await catalog.UpsertAsync(prompt, cancellationToken);
            return CreatedAtAction(nameof(Get), new { key = prompt.Key }, ToResponse(prompt));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>PUT api/admin/prompts/{key}</c>: replaces a tenant prompt and increments its version. Requires <c>lari.agents.manage</c>.</summary>
    /// <param name="key">Prompt key; the key in the body is ignored.</param>
    /// <param name="request">The new content and metadata.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>200 with the prompt; 404 when the tenant has no prompt with that key (a shared prompt cannot be edited here); 409 <c>{ message, currentVersion }</c> when <c>expectedVersion</c> is set and is not the stored version; 400 <c>{ message }</c> when the catalogue rejects the definition.</returns>
    [HttpPut("{key}")]
    public async Task<IActionResult> Update(
        string key,
        [FromBody] SavePromptRequest request,
        CancellationToken cancellationToken)
    {
        key = NormalizeKey(key);
        var existing = (await catalog.ListAsync(TenantId, cancellationToken: cancellationToken))
            .FirstOrDefault(prompt =>
                prompt.TenantId == TenantId
                && prompt.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return NotFound();
        }

        if (request.ExpectedVersion is { } expected && expected != existing.Version)
        {
            return Conflict(new
            {
                message = $"The prompt '{existing.Key}' is at version {existing.Version}, not {expected}: it changed since you read it. Read it again and apply your change to the current text.",
                currentVersion = existing.Version,
            });
        }

        if (SecretBindingGuard.RequiresSecretsPermission(request.Content, existing.Content) && !SecretBindingGuard.MaySeeSecrets(User))
        {
            return AccessResponses.PermissionRequired(LariPermissions.SecretsManage, "A prompt that reads a tenant secret also requires it, because the model receives the value and can repeat it.");
        }

        try
        {
            var prompt = ToDefinition(existing.Key, request, existing.Version + 1, existing.CreatedAt);
            await catalog.UpsertAsync(prompt, cancellationToken);
            return Ok(ToResponse(prompt));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>DELETE api/admin/prompts/{key}</c>: removes a tenant prompt. Requires <c>lari.agents.manage</c>.</summary>
    /// <param name="key">Prompt key.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>204 on success; 404 when there was nothing to remove.</returns>
    [HttpDelete("{key}")]
    public async Task<IActionResult> Delete(string key, CancellationToken cancellationToken)
        => await catalog.RemoveAsync(NormalizeKey(key), TenantId, cancellationToken)
            ? NoContent()
            : NotFound();

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    private static string NormalizeKey(string key)
        => key.Trim().ToLowerInvariant();

    private PromptDefinition ToDefinition(
        string key,
        SavePromptRequest request,
        int version,
        DateTimeOffset? createdAt = null)
        => new()
        {
            Key = key,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? key : request.DisplayName.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            Content = request.Content?.Trim() ?? string.Empty,
            OwnerModule = string.IsNullOrWhiteSpace(request.OwnerModule)
                ? "prompts"
                : request.OwnerModule.Trim().ToLowerInvariant(),
            Tags = request.Tags?
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray() ?? [],
            IsEnabled = request.IsEnabled,
            Version = version,
            TenantId = TenantId,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier)
        };

    private static object ToResponse(PromptDefinition prompt)
        => new
        {
            prompt.Key,
            prompt.DisplayName,
            prompt.Description,
            prompt.Content,
            prompt.OwnerModule,
            prompt.Tags,
            prompt.IsEnabled,
            prompt.Version,
            prompt.TenantId,
            prompt.CreatedAt,
            prompt.UpdatedAt,
            prompt.UpdatedBy,
            isShared = string.IsNullOrWhiteSpace(prompt.TenantId)
        };
}

/// <summary>Body of create and update for a prompt.</summary>
/// <param name="Key">Prompt key (create only); trimmed and lower-cased.</param>
/// <param name="DisplayName">Display name; defaults to the key when blank.</param>
/// <param name="Description">Optional description.</param>
/// <param name="Content">The prompt text, trimmed.</param>
/// <param name="OwnerModule">Owning module, lower-cased; defaults to <c>prompts</c>.</param>
/// <param name="Tags">Tags; blanks are dropped, the rest trimmed, lower-cased and de-duplicated.</param>
/// <param name="IsEnabled">Whether the prompt is active; defaults to <c>true</c>.</param>
/// <param name="ExpectedVersion">Update only: the version the editor read. When set and the stored version differs, the update is refused with 409, so two people editing the same prompt cannot silently overwrite each other. Omit it to skip the check.</param>
public sealed record SavePromptRequest(
    string? Key,
    string? DisplayName,
    string? Description,
    string? Content,
    string? OwnerModule,
    IReadOnlyList<string>? Tags,
    bool IsEnabled = true,
    int? ExpectedVersion = null);
