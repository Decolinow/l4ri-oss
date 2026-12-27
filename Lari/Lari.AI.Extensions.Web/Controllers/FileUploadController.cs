using Lari.AI.Api.Security;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.Localization;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Files;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Uploads a file for the chat: the file is stored for the caller, its text is extracted, and the extracted text is staged so the agent can read
/// it. Requires an authenticated caller with a tenant claim and a user id (401 without); no extra permission. Rate limited by the
/// <see cref="LariRateLimitPolicyNames.FileUploadPolicy"/> policy (429).
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/[controller]")]
public class FileUploadController : ControllerBase
{
    private readonly IDocumentContentExtractor _contentExtractor;
    private readonly IAgentFileStore _fileStore;
    private readonly ILogger<FileUploadController> _logger;

    /// <summary>Builds the controller.</summary>
    /// <param name="contentExtractor">Extracts the text and metadata of the uploaded document.</param>
    /// <param name="fileStore">Per-tenant, per-user store of the uploaded file and its readable copy.</param>
    /// <param name="logger">Logger for unexpected failures and failed cleanups.</param>
    public FileUploadController(
        IDocumentContentExtractor contentExtractor,
        IAgentFileStore fileStore,
        ILogger<FileUploadController> logger)
    {
        _contentExtractor = contentExtractor;
        _fileStore = fileStore;
        _logger = logger;
    }

    // A warning travels in a successful answer, so the error translation filter never sees it.
    private string NoTextWarning()
    {
        const string english = "No text could be extracted from this file, so the agent cannot read it. A scanned or image-only document has no text layer.";
        return PortugueseErrorCatalog.PrefersPortuguese(HttpContext.Request) ? PortugueseErrorCatalog.Translate(english) ?? english : english;
    }

    /// <summary>
    /// <c>POST api/FileUpload/parse</c> (multipart form, field <c>file</c>, at most 25 MiB): stores the file, extracts its text and stages it for the agent.
    /// If any step fails the stored file is deleted again.
    /// </summary>
    /// <param name="file">The uploaded file.</param>
    /// <param name="cancellationToken">Cancels the upload and the parsing.</param>
    /// <returns>
    /// 200 <c>{ fileId, fileName, contentType, relativePath, readablePath, sizeBytes, lineCount, content, contentPreview, contentOmitted, attachmentCount, warning, metadata }</c>:
    /// the text is inline in <c>content</c> up to 64,000 characters, above that only the first 64,000 are in <c>contentPreview</c> and
    /// <c>contentOmitted</c> is true. <c>warning</c> is set when no text could be extracted (no OCR is performed by default), else null. 400 for no or an empty file, <c>document_malformed</c> for an unreadable document, or a plain message for
    /// unsupported or invalid input; 429 when rate limited; 500 for an unexpected failure.
    /// </returns>
    [RequestSizeLimit(25 * 1024 * 1024)]
    [TypeFilter(typeof(RequestTooLargeExceptionFilter))]
    [HttpPost("parse")]
    [EnableRateLimiting(LariRateLimitPolicyNames.FileUploadPolicy)]
    public async Task<IActionResult> UploadAndParse(
        IFormFile file,
        CancellationToken cancellationToken)
    {
        if (file == null || file.Length == 0)
            return BadRequest("No file uploaded.");

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        // Without a user there is no folder of their own to write to.
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();
        AgentFileReference? storedFile = null;
        var uploadCompleted = false;

        try
        {
            await using (var stream = file.OpenReadStream())
            {
                storedFile = await _fileStore.SaveAsync(
                    stream,
                    file.FileName,
                    file.ContentType,
                    tenantId,
                    userId,
                    cancellationToken);
            }

            await using var streamToParse = await _fileStore.OpenReadAsync(
                storedFile.FileId,
                tenantId,
                userId,
                cancellationToken)
                ?? throw new InvalidOperationException(
                    "The uploaded file could not be reopened for parsing.");
            var result = await _contentExtractor.ExtractAsync(
                tenantId,
                streamToParse,
                storedFile.FileName,
                storedFile.ContentType,
                cancellationToken);
            // The staged copy is wrapped like a saved chat message, so read_file returns every character of a long paragraph.
            var readableText = Lari.AI.Runtime.Conversations.LargeInput.LargeInputText.Normalize(
                result.Text,
                Lari.AI.Runtime.Conversations.LargeInput.ChatInputOptions.DefaultMaxLineCharacters).Text;
            var lineCount = ToolResponseLimits.CountLogicalLines(readableText);
            storedFile = await _fileStore.UpdateLineCountAsync(
                storedFile.FileId,
                tenantId,
                userId,
                lineCount,
                cancellationToken)
                ?? throw new InvalidOperationException(
                    "The uploaded file metadata could not be updated.");
            storedFile = await _fileStore.SaveReadableContentAsync(
                storedFile.FileId,
                tenantId,
                userId,
                readableText,
                cancellationToken)
                ?? throw new InvalidOperationException(
                    "The extracted file content could not be staged for the agent.");
            uploadCompleted = true;

            // Keep the old inline response for small files. Large content is
            // deliberately omitted so the agent can search/read the staged
            // file instead of receiving a second, unbounded copy in JSON.
            const int maxInlineCharacters = 64_000;
            return Ok(new
            {
                FileId = storedFile.FileId,
                FileName = storedFile.FileName,
                ContentType = storedFile.ContentType,
                RelativePath = storedFile.RelativePath,
                ReadablePath = storedFile.ReadablePath ?? storedFile.RelativePath,
                SizeBytes = storedFile.SizeBytes,
                LineCount = storedFile.LineCount,
                Content = result.Text.Length <= maxInlineCharacters ? result.Text : null,
                ContentPreview = result.Text.Length <= maxInlineCharacters
                    ? null
                    : result.Text[..maxInlineCharacters],
                ContentOmitted = result.Text.Length > maxInlineCharacters,
                AttachmentCount = result.Attachments?.Count ?? 0,
                Warning = string.IsNullOrWhiteSpace(result.Text) ? NoTextWarning() : null,
                Metadata = result.Metadata
            });
        }
        catch (InvalidDataException exception)
        {
            return BadRequest(new { code = "document_malformed", message = exception.Message });
        }
        catch (Lari.AI.Core.Documents.Domain.UnsupportedDocumentTypeException exception)
        {
            return BadRequest(new { code = "document_type_unsupported", message = exception.Message });
        }
        catch (Exception exception)
            when (exception is ArgumentException
                or InvalidOperationException
                or NotSupportedException)
        {
            return BadRequest(new { message = exception.Message });
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Unexpected error parsing uploaded file {FileName}.",
                file.FileName);
            return StatusCode(
                500,
                new { message = "Internal server error while parsing the file." });
        }
        finally
        {
            if (storedFile is not null && !uploadCompleted)
            {
                try
                {
                    await _fileStore.DeleteAsync(
                        storedFile.FileId,
                        tenantId,
                        userId,
                        CancellationToken.None);
                }
                catch (Exception cleanupException)
                {
                    _logger.LogWarning(
                        cleanupException,
                        "Could not remove failed agent upload {FileId}.",
                        storedFile.FileId);
                }
            }
        }
    }
}
