using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Tenant-scoped administration of the skill catalog at <c>api/admin/skills</c>: list, read, create, update,
/// delete, and import/export of <c>SKILL.md</c> files. Requires the <c>lari.agents.manage</c> permission policy
/// and a tenant claim (<c>401</c> without one). Keys are trimmed and lower-cased in routes and when creating.
/// </summary>
/// <param name="catalog">Skill persistence, read and written per tenant.</param>
/// <param name="markdownCodec">Encodes and decodes the <c>SKILL.md</c> format used by export and import.</param>
[ApiController]
[Authorize(Policy = LariPermissions.AgentsManage)]
[RequireTenantClaim]
[Route("api/admin/skills")]
public sealed class SkillsAdminController(ISkillCatalog catalog, ISkillMarkdownCodec markdownCodec) : ControllerBase
{
    private const long MaxImportBytes = SkillValidation.MaxInstructionsCharacters + 16_384;

    /// <summary>
    /// <c>GET api/admin/skills</c>. Lists the skills visible to the tenant, optionally narrowed to one owner
    /// module. A shared skill (empty tenant id) is flagged <c>isShared</c> in the response.
    /// </summary>
    /// <param name="ownerModule">Optional query filter on the owning module name.</param>
    /// <param name="cancellationToken">Cancels the catalog call.</param>
    /// <returns><c>200</c> with an array of skill objects.</returns>
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? ownerModule,
        CancellationToken cancellationToken)
    {
        var skills = await catalog.ListAsync(TenantId, ownerModule, cancellationToken);
        return Ok(skills.Select(ToResponse));
    }

    /// <summary><c>GET api/admin/skills/{key}</c>. Returns one skill.</summary>
    /// <param name="key">Skill key from the route (trimmed, case-insensitive).</param>
    /// <param name="cancellationToken">Cancels the catalog call.</param>
    /// <returns><c>200</c> with the skill object; <c>404</c> when it does not exist.</returns>
    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key, CancellationToken cancellationToken)
    {
        var skill = await catalog.GetAsync(NormalizeKey(key), TenantId, cancellationToken);
        return skill is null ? NotFound() : Ok(ToResponse(skill));
    }

    /// <summary>
    /// <c>POST api/admin/skills</c>. Creates a native skill (version 1) in the tenant. The key is trimmed and
    /// lower-cased; a blank display name falls back to the key, the owner module defaults to <c>skills</c>, and
    /// tool names and tags are trimmed and de-duplicated (tags are lower-cased).
    /// </summary>
    /// <param name="request">The skill definition; <c>Key</c> is required in practice (domain validation rejects
    /// a blank or malformed key).</param>
    /// <param name="cancellationToken">Cancels the catalog call.</param>
    /// <returns><c>201</c> with the skill and a <c>Location</c> pointing to the get action; <c>409</c> when the
    /// key already exists in the tenant; <c>400</c> with a message when domain validation fails.</returns>
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] SaveSkillRequest request,
        CancellationToken cancellationToken)
    {
        var key = request.Key?.Trim().ToLowerInvariant() ?? string.Empty;
        var existing = await catalog.ListAsync(TenantId, cancellationToken: cancellationToken);
        if (existing.Any(skill =>
                skill.TenantId == TenantId
                && skill.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
        {
            return Conflict(new { message = $"A skill '{key}' already exists in this tenant." });
        }

        try
        {
            var skill = ToDefinition(key, request, version: 1, SkillSourceFormat.Native);
            SkillValidation.EnsureValid(skill);
            await catalog.UpsertAsync(skill, cancellationToken);
            return CreatedAtAction(nameof(Get), new { key = skill.Key }, ToResponse(skill));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>PUT api/admin/skills/{key}</c>. Replaces the tenant's skill with the submitted fields, increments its
    /// version and keeps its key, creation time and source format. <c>Key</c> in the body is ignored. Only the
    /// tenant's own skills can be updated.
    /// </summary>
    /// <param name="key">Skill key from the route (trimmed, case-insensitive).</param>
    /// <param name="request">The new field values.</param>
    /// <param name="cancellationToken">Cancels the catalog call.</param>
    /// <returns><c>200</c> with the updated skill; <c>404</c> when the tenant has no such skill; <c>409</c> with
    /// <c>{ message, currentVersion }</c> when <c>expectedVersion</c> is set and is not the stored version; <c>400</c> with
    /// a message when validation fails.</returns>
    [HttpPut("{key}")]
    public async Task<IActionResult> Update(
        string key,
        [FromBody] SaveSkillRequest request,
        CancellationToken cancellationToken)
    {
        key = NormalizeKey(key);
        var existing = (await catalog.ListAsync(TenantId, cancellationToken: cancellationToken))
            .FirstOrDefault(skill =>
                skill.TenantId == TenantId
                && skill.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return NotFound();
        }

        if (request.ExpectedVersion is { } expected && expected != existing.Version)
        {
            return Conflict(new
            {
                message = $"The skill '{existing.Key}' is at version {existing.Version}, not {expected}: it changed since you read it. Read it again and apply your change to the current text.",
                currentVersion = existing.Version,
            });
        }

        try
        {
            var skill = ToDefinition(
                existing.Key, request, existing.Version + 1, existing.SourceFormat, existing.CreatedAt);
            SkillValidation.EnsureValid(skill);
            await catalog.UpsertAsync(skill, cancellationToken);
            return Ok(ToResponse(skill));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>DELETE api/admin/skills/{key}</c>. Removes the skill from the tenant's catalog.</summary>
    /// <param name="key">Skill key from the route (trimmed, case-insensitive).</param>
    /// <param name="cancellationToken">Cancels the catalog call.</param>
    /// <returns><c>204</c> when removed; <c>404</c> when it did not exist.</returns>
    [HttpDelete("{key}")]
    public async Task<IActionResult> Delete(string key, CancellationToken cancellationToken)
        => await catalog.RemoveAsync(NormalizeKey(key), TenantId, cancellationToken)
            ? NoContent()
            : NotFound();

    /// <summary>
    /// Downloads a single skill as a market-standard <c>SKILL.md</c> file. Round-trips with
    /// <see cref="Import"/>.
    /// </summary>
    [HttpGet("{key}/export")]
    public async Task<IActionResult> Export(string key, CancellationToken cancellationToken)
    {
        var skill = await catalog.GetAsync(NormalizeKey(key), TenantId, cancellationToken);
        if (skill is null)
        {
            return NotFound();
        }

        var markdown = markdownCodec.Encode(skill);
        return File(Encoding.UTF8.GetBytes(markdown), "text/markdown", $"{skill.Key}.md");
    }

    /// <summary>
    /// Imports one or more <c>SKILL.md</c> files. Each file is processed
    /// independently — a parse failure in one does not block the others.
    /// An existing skill with the same key in this tenant is updated
    /// (version incremented); otherwise a new one is created.
    /// </summary>
    [HttpPost("import")]
    public async Task<IActionResult> Import(
        [FromForm] ImportSkillsRequest request,
        CancellationToken cancellationToken)
    {
        var results = new List<object>();
        foreach (var file in request.Files)
        {
            try
            {
                if (file.Length > MaxImportBytes)
                {
                    results.Add(new
                    {
                        fileName = file.FileName,
                        success = false,
                        error = $"The file exceeds the maximum supported size of {MaxImportBytes} bytes."
                    });
                    continue;
                }

                string content;
                using (var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8))
                {
                    content = await reader.ReadToEndAsync(cancellationToken);
                }

                var decoded = markdownCodec.Decode(content);
                var existing = (await catalog.ListAsync(TenantId, cancellationToken: cancellationToken))
                    .FirstOrDefault(skill =>
                        skill.TenantId.Equals(TenantId, StringComparison.OrdinalIgnoreCase)
                        && skill.Key.Equals(decoded.Skill.Key, StringComparison.OrdinalIgnoreCase));
                var skill = decoded.Skill with
                {
                    TenantId = TenantId,
                    Version = (existing?.Version ?? 0) + 1,
                    CreatedAt = existing?.CreatedAt ?? DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier)
                };
                SkillValidation.EnsureValid(skill);
                await catalog.UpsertAsync(skill, cancellationToken);

                results.Add(new
                {
                    fileName = file.FileName,
                    success = true,
                    key = skill.Key,
                    warnings = decoded.Warnings
                });
            }
            catch (Exception exception) when (
                exception is SkillMarkdownFormatException or ArgumentException)
            {
                results.Add(new
                {
                    fileName = file.FileName,
                    success = false,
                    error = exception.Message
                });
            }
        }

        return Ok(results);
    }

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    private static string NormalizeKey(string key)
        => key.Trim().ToLowerInvariant();

    private SkillDefinition ToDefinition(
        string key,
        SaveSkillRequest request,
        int version,
        SkillSourceFormat sourceFormat,
        DateTimeOffset? createdAt = null)
        => new()
        {
            Key = key,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? key : request.DisplayName.Trim(),
            Description = request.Description?.Trim() ?? string.Empty,
            Instructions = request.Instructions ?? string.Empty,
            AllowedTools = request.AllowedTools?
                .Where(tool => !string.IsNullOrWhiteSpace(tool))
                .Select(tool => tool.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray() ?? [],
            OwnerModule = string.IsNullOrWhiteSpace(request.OwnerModule)
                ? "skills"
                : request.OwnerModule.Trim().ToLowerInvariant(),
            Tags = request.Tags?
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray() ?? [],
            IsEnabled = request.IsEnabled,
            Version = version,
            TenantId = TenantId,
            SourceFormat = sourceFormat,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = User.FindFirstValue(ClaimTypes.NameIdentifier)
        };

    private static object ToResponse(SkillDefinition skill)
        => new
        {
            skill.Key,
            skill.DisplayName,
            skill.Description,
            skill.Instructions,
            skill.AllowedTools,
            skill.OwnerModule,
            skill.Tags,
            skill.IsEnabled,
            skill.Version,
            skill.TenantId,
            skill.SourceFormat,
            skill.CreatedAt,
            skill.UpdatedAt,
            skill.UpdatedBy,
            isShared = string.IsNullOrWhiteSpace(skill.TenantId)
        };
}

/// <summary>Request body of <c>POST api/admin/skills</c> and <c>PUT api/admin/skills/{key}</c>.</summary>
/// <param name="Key">Unique key within the tenant; used on create only (trimmed, lower-cased).</param>
/// <param name="DisplayName">Human-readable name; a blank value falls back to the key.</param>
/// <param name="Description">Short description; <see langword="null"/> is stored as an empty string.</param>
/// <param name="Instructions">The skill body; <see langword="null"/> is stored as an empty string. Its length is
/// bounded by the domain validation.</param>
/// <param name="AllowedTools">Names of the tools the skill may use; blanks are dropped and duplicates
/// removed.</param>
/// <param name="OwnerModule">Owning module name (lower-cased); defaults to <c>skills</c> when blank.</param>
/// <param name="Tags">Free-form labels; blanks are dropped, lower-cased and de-duplicated.</param>
/// <param name="IsEnabled">Whether the skill is active. Defaults to <see langword="true"/>.</param>
/// <param name="ExpectedVersion">Update only: the version the editor read. When set and the stored version differs, the update is refused with <c>409</c>, so two people editing the same skill cannot silently overwrite each other. Omit it to skip the check.</param>
public sealed record SaveSkillRequest(
    string? Key,
    string? DisplayName,
    string? Description,
    string? Instructions,
    IReadOnlyList<string>? AllowedTools,
    string? OwnerModule,
    IReadOnlyList<string>? Tags,
    bool IsEnabled = true,
    int? ExpectedVersion = null);

/// <summary>Multipart form of <c>POST api/admin/skills/import</c>.</summary>
public sealed class ImportSkillsRequest
{
    /// <summary>
    /// The <c>SKILL.md</c> files to import. Each file is limited to the maximum instruction length plus 16 KiB;
    /// larger files are reported as failed in the result, not rejected as a whole.
    /// </summary>
    public IReadOnlyList<IFormFile> Files { get; init; } = [];
}
