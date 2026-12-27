using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Images;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The caller's own media in the per-user media store: list the metadata, read the content (with <c>Range</c>), get a short access for
/// an element that cannot send a header, and delete. Requires an authenticated caller with a tenant claim (401 without); the owner is
/// the <c>NameIdentifier</c> claim. Another user's media and an unknown id both answer 404, and no role reads another user's content.
/// When the host did not register the store every route answers 404 <c>user_media_not_configured</c>.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/media")]
public sealed class UserMediaController : ControllerBase
{
    private readonly IUserMediaStore? _store;
    private readonly UserMediaOptions _options;
    private readonly IUserImageSanitizer? _sanitizer;

    /// <summary>Builds the controller.</summary>
    /// <param name="store">The media store; <c>null</c> when the host did not register it.</param>
    /// <param name="options">The <c>Lari:UserMedia:*</c> settings (default access lifetime, image size limit); defaults when <c>null</c>.</param>
    /// <param name="sanitizer">Re-encodes an uploaded image; <c>null</c> when the host has no image library, which turns the upload route off.</param>
    public UserMediaController(IUserMediaStore? store = null, UserMediaOptions? options = null, IUserImageSanitizer? sanitizer = null)
    {
        _store = store;
        _options = options ?? new UserMediaOptions();
        _sanitizer = sanitizer;
    }

    /// <summary>The extra room above <c>MaxImageBytes</c> the request body may have for the multipart framing.</summary>
    private const long MultipartOverheadBytes = 64 * 1024;

    /// <summary>
    /// <c>POST api/lari/media/uploads</c> (multipart form, one file): attaches an image for a chat message. The type is decided by the
    /// bytes (PNG, JPEG or WebP; never the name or the client content type), the size by <c>Lari:UserMedia:MaxImageBytes</c>, the picture
    /// by its headers (no animation, nothing after the image, shorter side at least 256 px, longer side at most 4096 px), and the stored
    /// copy is a re-encoding without metadata. Rate limited by <see cref="LariRateLimitPolicyNames.MediaUploadPolicy"/> (429).
    /// </summary>
    /// <returns>
    /// 200 <c>{ mediaId, kind, contentType, sizeBytes, width, height, expiresAt }</c> for the stored image. 400 for no file, more than one
    /// file, or a refused image (<c>image_malformed</c>, <c>image_trailing_data</c>, <c>image_animated</c>, <c>image_dimensions</c>); 413
    /// <c>image_too_large</c> or <c>user_media_quota_exceeded</c>; 415 <c>image_type_not_supported</c> (also for a body that is not multipart); 404
    /// <c>user_media_not_configured</c>; 501 <c>image_upload_not_configured</c> without an image sanitizer.
    /// </returns>
    [HttpPost("uploads")]
    [EnableRateLimiting(LariRateLimitPolicyNames.MediaUploadPolicy)]
    public async Task<IActionResult> Upload(CancellationToken cancellationToken)
    {
        if (Unavailable() is { } missing)
        {
            return missing;
        }

        if (_sanitizer is null)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { code = "image_upload_not_configured", message = "This host does not accept image uploads." });
        }

        var (tenantId, ownerUserId) = Caller();
        if (ownerUserId.Length == 0)
        {
            return Unauthorized();
        }

        if (!Request.HasFormContentType)
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType, new { code = UserImageRejectedException.TypeNotSupported, message = "Send the image as a multipart form with one file." });
        }

        // The body limit follows the configured image limit, so a larger request stops while it is read instead of after.
        var sizeFeature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = _options.MaxImageBytes + MultipartOverheadBytes;
        }

        IFormCollection form;
        try
        {
            form = await Request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge();
        }
        catch (InvalidDataException exception) when (IsMultipartSizeLimitExceeded(exception))
        {
            return TooLarge();
        }
        catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException or IOException)
        {
            return BadRequest(new { code = UserImageRejectedException.Malformed, message = "The multipart upload could not be read." });
        }

        if (form.Files.Count != 1)
        {
            return BadRequest(new { code = "image_one_file", message = "Send exactly one image file." });
        }

        var file = form.Files[0];
        if (file.Length == 0)
        {
            return BadRequest(new { code = UserImageRejectedException.Malformed, message = "The file is empty." });
        }

        // A file that is not a picture is told that, not that "the image" is too large.
        if (file.ContentType is { Length: > 0 } declared && !declared.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !declared.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType, new { code = UserImageRejectedException.TypeNotSupported, message = "The file is not a PNG, JPEG or WebP image." });
        }

        if (file.Length > _options.MaxImageBytes)
        {
            return TooLarge();
        }

        try
        {
            await using var content = file.OpenReadStream();
            var record = await new UserImageIntake(_store!, _sanitizer, _options).UploadAsync(tenantId, ownerUserId, content, cancellationToken);
            return Ok(new
            {
                mediaId = record.MediaId,
                kind = MediaReference.ImageKind,
                contentType = record.ContentType,
                sizeBytes = record.SizeBytes,
                width = record.Width,
                height = record.Height,
                expiresAt = record.ExpiresAt,
            });
        }
        catch (UserImageRejectedException rejected)
        {
            if (rejected.Code == UserImageRejectedException.TooLarge)
            {
                return TooLarge();
            }

            return rejected.Code == UserImageRejectedException.Dimensions
                ? StatusCode(rejected.StatusCode, new
                {
                    code = rejected.Code,
                    message = rejected.Message,
                    minShortSide = UserImageInspector.MinShortSide,
                    maxLongSide = UserImageInspector.MaxLongSide,
                })
                : StatusCode(rejected.StatusCode, new { code = rejected.Code, message = rejected.Message });
        }
    }

    private ObjectResult TooLarge()
        => StatusCode(StatusCodes.Status413PayloadTooLarge, new
        {
            code = UserImageRejectedException.TooLarge,
            title = "File too large",
            message = $"The image is larger than {_options.MaxImageBytes / (1024.0 * 1024.0):0.#} MB.",
            maxBytes = _options.MaxImageBytes,
        });

    /// <summary>The body of <c>POST {mediaId}/access</c>; both fields are optional.</summary>
    /// <param name="Disposition"><c>inline</c> (default) or <c>attachment</c>.</param>
    /// <param name="TtlSeconds">How long the access lasts; defaults to <c>Lari:UserMedia:AccessTtlSeconds</c>, never longer than the media.</param>
    public sealed record AccessRequest(string? Disposition = null, int? TtlSeconds = null);

    /// <summary><c>GET api/lari/media</c>: the caller's media metadata, newest first. Never the bytes and never the storage key.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        if (Unavailable() is { } missing)
        {
            return missing;
        }

        var (tenantId, ownerUserId) = Caller();
        if (ownerUserId.Length == 0)
        {
            return Unauthorized();
        }

        var items = await _store!.ListAsync(tenantId, ownerUserId, cancellationToken);
        return Ok(items.Select(Describe));
    }

    /// <summary>
    /// <c>GET api/lari/media/{mediaId}/content?disposition=inline|attachment</c>: the bytes. A single <c>Range: bytes=...</c> gives 206 with
    /// <c>Content-Range</c>, one that does not fit gives 416. 404 for media that is not the caller's, 410 once expired or deleted, 400 for
    /// an unknown disposition.
    /// </summary>
    [HttpGet("{mediaId}/content")]
    public async Task<IActionResult> Content(string mediaId, [FromQuery] string? disposition, CancellationToken cancellationToken)
    {
        if (Unavailable() is { } missing)
        {
            return missing;
        }

        var (tenantId, ownerUserId) = Caller();
        if (ownerUserId.Length == 0)
        {
            return Unauthorized();
        }

        if (!UserMediaDelivery.TryParseDisposition(disposition, out var parsed))
        {
            return BadRequest(new { code = "invalid_disposition", message = "disposition must be 'inline' or 'attachment'." });
        }

        return await UserMediaDelivery.ServeAsync(_store!, Request, tenantId, ownerUserId, mediaId, parsed, cancellationToken);
    }

    /// <summary>
    /// <c>POST api/lari/media/{mediaId}/access</c>: a short access for a <c>&lt;video src&gt;</c> or <c>&lt;img src&gt;</c>. Answers
    /// <c>{ mode, url, expiresAt, disposition }</c> where <c>mode</c> is <c>signed-url</c> (the provider's URL) or <c>host-token</c> (a relative URL
    /// of <c>GET api/lari/media/{mediaId}/shared</c>). Issued only after the owner check: 404 for another user's media, 410 once expired or deleted.
    /// </summary>
    [HttpPost("{mediaId}/access")]
    public async Task<IActionResult> Access(string mediaId, [FromBody] AccessRequest? body, CancellationToken cancellationToken)
    {
        if (Unavailable() is { } missing)
        {
            return missing;
        }

        var (tenantId, ownerUserId) = Caller();
        if (ownerUserId.Length == 0)
        {
            return Unauthorized();
        }

        if (!UserMediaDelivery.TryParseDisposition(body?.Disposition, out var disposition))
        {
            return BadRequest(new { code = "invalid_disposition", message = "disposition must be 'inline' or 'attachment'." });
        }

        if (body?.TtlSeconds is <= 0)
        {
            return BadRequest(new { code = "invalid_ttl", message = "ttlSeconds must be positive." });
        }

        var record = await _store!.GetRecordAsync(tenantId, ownerUserId, mediaId, cancellationToken);
        if (record is null)
        {
            return UserMediaDelivery.NotFound();
        }

        if (record.State != UserMediaState.Available)
        {
            return UserMediaDelivery.Gone(record.State);
        }

        var ttl = TimeSpan.FromSeconds(body?.TtlSeconds ?? _options.AccessTtlSeconds);
        UserMediaAccessGrant? grant;
        try
        {
            grant = await _store.CreateAccessAsync(tenantId, ownerUserId, mediaId, disposition, ttl, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = "user_media_access_unavailable", message = "A short access cannot be issued by this host." });
        }

        if (grant is null)
        {
            return UserMediaDelivery.NotFound();
        }

        var url = grant.Mode == UserMediaAccessMode.SignedUrl
            ? grant.Url
            : $"{Request.PathBase}/api/lari/media/{Uri.EscapeDataString(mediaId)}/shared?token={Uri.EscapeDataString(grant.Token!)}";
        return Ok(new
        {
            mode = grant.Mode == UserMediaAccessMode.SignedUrl ? "signed-url" : "host-token",
            url,
            expiresAt = grant.ExpiresAt,
            disposition = disposition == UserMediaDisposition.Attachment ? "attachment" : "inline",
        });
    }

    /// <summary><c>DELETE api/lari/media/{mediaId}</c>: deletes the bytes at once (the owner only). 204, or 404 for media that is not the caller's or is already gone.</summary>
    [HttpDelete("{mediaId}")]
    public async Task<IActionResult> Delete(string mediaId, CancellationToken cancellationToken)
    {
        if (Unavailable() is { } missing)
        {
            return missing;
        }

        var (tenantId, ownerUserId) = Caller();
        if (ownerUserId.Length == 0)
        {
            return Unauthorized();
        }

        return await _store!.DeleteAsync(tenantId, ownerUserId, mediaId, cancellationToken)
            ? NoContent()
            : UserMediaDelivery.NotFound();
    }

    private static object Describe(UserMediaRecord record) => new
    {
        mediaId = record.MediaId,
        contentType = record.ContentType,
        sizeBytes = record.SizeBytes,
        width = record.Width,
        height = record.Height,
        sha256 = record.Sha256,
        source = record.Source,
        createdAt = record.CreatedAt,
        expiresAt = record.ExpiresAt,
        state = record.State.ToString().ToLowerInvariant(),
        sessionId = record.SessionId,
        correlationId = record.CorrelationId,
    };

    private IActionResult? Unavailable()
        => _store is null
            ? NotFound(new { code = "user_media_not_configured", message = "The user media store is not configured on this host." })
            : null;

    private static bool IsMultipartSizeLimitExceeded(InvalidDataException exception)
        => exception.Message.Contains("limit", StringComparison.OrdinalIgnoreCase)
            && exception.Message.Contains("exceeded", StringComparison.OrdinalIgnoreCase);

    private (string TenantId, string OwnerUserId) Caller()
        => (User.FindFirstValue(LariClaimTypes.TenantId) ?? "default", User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty);
}
