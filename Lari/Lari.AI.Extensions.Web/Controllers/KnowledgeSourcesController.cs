using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Download of the original files of knowledge base documents under <c>api/lari/knowledge</c>. A file is served only when the
/// tenant allows downloads, the document is not reference only, and the caller may use its collection: they administer
/// knowledge (<c>lari.knowledge.manage</c>), or they can run (<c>lari.runs.execute</c>) an enabled agent that has the
/// collection configured. All of it is checked on every request, and every refusal answers the same <c>404</c>, so the routes
/// do not tell a forbidden document from a missing one. The bytes are streamed through the API: no storage path or signed URL
/// is ever returned.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/knowledge")]
public sealed class KnowledgeSourcesController : ControllerBase
{
    /// <summary>The <c>code</c> of every refusal.</summary>
    public const string NotAvailableCode = "rag_source_not_available";

    internal const int MaxLookupIds = 100;

    private readonly IRagCatalogStore _catalog;
    private readonly IAgentRegistry _agents;
    private readonly IRagSourceSettingsStore? _settings;
    private readonly IRagSourceFileStore? _files;
    private readonly IAgentKnowledgeBaseResolver _knowledgeBases;
    private readonly ISecurityAuditStore _audit;

    /// <summary>Creates the controller. Without a settings store or a file store nothing is downloadable.</summary>
    /// <param name="catalog">Read access to the documents of the tenant.</param>
    /// <param name="agents">The agents of the tenant, used to decide who may use a collection.</param>
    /// <param name="settings">The tenant switch and the reference-only documents.</param>
    /// <param name="files">The stored original files.</param>
    /// <param name="knowledgeBases">The rule that says whether an agent has a collection configured.</param>
    /// <param name="audit">Where each download is recorded.</param>
    public KnowledgeSourcesController(
        IRagCatalogStore catalog,
        IAgentRegistry agents,
        IRagSourceSettingsStore? settings = null,
        IRagSourceFileStore? files = null,
        IAgentKnowledgeBaseResolver? knowledgeBases = null,
        ISecurityAuditStore? audit = null)
    {
        _catalog = catalog;
        _agents = agents;
        _settings = settings;
        _files = files;
        _knowledgeBases = knowledgeBases ?? new DefaultAgentKnowledgeBaseResolver(catalog);
        _audit = audit ?? new InMemorySecurityAuditStore();
    }

    /// <summary>
    /// <c>POST api/lari/knowledge/sources/lookup</c>. Says which of up to 100 documents the caller can download, for example the
    /// sources cited by an answer. Documents that cannot be downloaded, for whatever reason, are left out.
    /// </summary>
    /// <param name="request">Body <c>{ documentIds }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with <c>{ sources: [{ documentId, fileName, sizeBytes }] }</c>; <c>400</c> for more than 100 ids.</returns>
    [HttpPost("sources/lookup")]
    public async Task<IActionResult> Lookup(
        [FromBody] LookupRagSourcesRequest request,
        CancellationToken cancellationToken)
    {
        var ids = (request.DocumentIds ?? []).Distinct().ToArray();
        if (ids.Length > MaxLookupIds)
        {
            return BadRequest(new { message = $"At most {MaxLookupIds} documents can be looked up at once." });
        }

        var tenantId = TenantId;
        var sources = new List<object>();
        if (ids.Length == 0
            || _files is null
            || _settings is null
            || !await _settings.GetAllowDownloadAsync(tenantId, cancellationToken))
        {
            return Ok(new { sources });
        }

        var referenceOnly = await _settings.GetReferenceOnlyAsync(tenantId, ids, cancellationToken);
        var mayUse = new Dictionary<Guid, bool>();
        foreach (var id in ids.Where(id => !referenceOnly.Contains(id)))
        {
            var document = await _catalog.GetDocumentAsync(id, tenantId, cancellationToken);
            if (document?.SourceFile is not { } file || document.Status == RagDocumentStatus.Deleting)
            {
                continue;
            }

            if (!mayUse.TryGetValue(document.CollectionId, out var allowed))
            {
                allowed = await MayUseCollectionAsync(document.CollectionId, tenantId, cancellationToken);
                mayUse[document.CollectionId] = allowed;
            }

            if (allowed)
            {
                sources.Add(new { documentId = document.Id, fileName = RagSourceFileName.Sanitize(file.FileName), sizeBytes = file.SizeBytes });
            }
        }

        return Ok(new { sources });
    }

    /// <summary>
    /// <c>GET api/lari/knowledge/documents/{documentId}/source</c>. Downloads the original file of a document as an attachment
    /// (<c>application/octet-stream</c>, <c>nosniff</c>, not cached). Each download is recorded in the security audit before the
    /// first byte is sent; a download that cannot be recorded fails.
    /// </summary>
    /// <param name="documentId">Document id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the file; <c>404</c> <c>{ code: "rag_source_not_available", message }</c> when the document does not exist, has
    /// no stored file, may not be downloaded or the caller may not use its collection.
    /// </returns>
    [HttpGet("documents/{documentId}/source")]
    public async Task<IActionResult> Download(string documentId, CancellationToken cancellationToken)
    {
        var tenantId = TenantId;
        if (!Guid.TryParse(documentId, out var id)
            || _files is null
            || _settings is null
            || !await _settings.GetAllowDownloadAsync(tenantId, cancellationToken)
            || (await _settings.GetReferenceOnlyAsync(tenantId, [id], cancellationToken)).Contains(id))
        {
            return NotAvailable();
        }

        var document = await _catalog.GetDocumentAsync(id, tenantId, cancellationToken);
        if (document?.SourceFile is not { } file
            || document.Status == RagDocumentStatus.Deleting
            || !await MayUseCollectionAsync(document.CollectionId, tenantId, cancellationToken))
        {
            return NotAvailable();
        }

        var content = await _files.OpenReadAsync(
            new RagSourceFileKey(document.TenantId, document.CollectionId, document.Id, file.Revision),
            cancellationToken);
        if (content is null)
        {
            return NotAvailable();
        }

        var fileName = RagSourceFileName.Sanitize(file.FileName);
        try
        {
            await _audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(),
                    tenantId,
                    User.FindFirstValue(ClaimTypes.NameIdentifier),
                    document.Id.ToString(),
                    SecurityAuditAction.KnowledgeSourceDownloaded,
                    JsonSerializer.Serialize(new { collectionId = document.CollectionId, fileName, sizeBytes = file.SizeBytes }),
                    DateTimeOffset.UtcNow),
                cancellationToken);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        // Never the declared type of the upload: an HTML or SVG source must not render in the application's origin.
        return File(content, "application/octet-stream", fileName);
    }

    private async Task<bool> MayUseCollectionAsync(Guid collectionId, string tenantId, CancellationToken cancellationToken)
    {
        if (LariAuthorization.Has(User, LariPermissions.KnowledgeManage))
        {
            return true;
        }

        if (!LariAuthorization.Has(User, LariPermissions.RunsExecute))
        {
            return false;
        }

        foreach (var agent in await _agents.ListAsync(tenantId, cancellationToken))
        {
            if (agent.IsEnabled
                && AgentAccessPolicy.CanRun(User, agent)
                && await _knowledgeBases.CanAccessCollectionAsync(agent, collectionId, tenantId, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private NotFoundObjectResult NotAvailable()
        => NotFound(new { code = NotAvailableCode, message = "The source file is not available." });

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId)
            ?? throw new InvalidOperationException("The tenant claim is required: [RequireTenantClaim] answers 401 before an action runs.");
}

/// <summary>Body of <c>POST api/lari/knowledge/sources/lookup</c>.</summary>
/// <param name="DocumentIds">The documents to ask about; at most 100.</param>
public sealed record LookupRagSourcesRequest(IReadOnlyList<Guid>? DocumentIds = null);

/// <summary>Makes the stored name of an uploaded file safe to offer as a download name.</summary>
internal static class RagSourceFileName
{
    private const int MaxLength = 150;
    private const string Fallback = "document";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string Sanitize(string? name)
    {
        // Only the last segment: a name never carries a folder, whatever separator the uploader used.
        var last = (name ?? string.Empty).Split('/', '\\')[^1];
        var cleaned = new string(last
            .Where(character => !char.IsControl(character) && !IsFormatting(character))
            .Select(character => character is '<' or '>' or ':' or '"' or '|' or '?' or '*' ? '_' : character)
            .ToArray())
            .Trim()
            .Trim('.')
            .Trim();
        if (cleaned.Length > MaxLength)
        {
            var extension = Path.GetExtension(cleaned);
            if (extension.Length > 20)
            {
                extension = string.Empty;
            }

            var stem = cleaned[..(MaxLength - extension.Length)];
            if (char.IsHighSurrogate(stem[^1]))
            {
                stem = stem[..^1];
            }

            cleaned = stem + extension;
        }

        if (cleaned.Length == 0)
        {
            return Fallback;
        }

        return ReservedNames.Contains(cleaned.Split('.')[0].TrimEnd()) ? "_" + cleaned : cleaned;
    }

    // Invisible format characters, among them the bidirectional overrides that can disguise an extension.
    private static bool IsFormatting(char character)
        => char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format;
}
