using System.Globalization;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The delivery of user media bytes shared by the authenticated route and the token route: one optional byte range, the headers that
/// keep the bytes inert (<c>nosniff</c>, a sandbox content security policy, no caching) and the status codes of every refusal.
/// </summary>
internal static class UserMediaDelivery
{
    public const string NotFoundCode = "user_media_not_found";
    public const string ExpiredCode = "user_media_expired";
    public const string DeletedCode = "user_media_deleted";

    public static async Task<IActionResult> ServeAsync(
        IUserMediaStore store,
        HttpRequest request,
        string tenantId,
        string ownerUserId,
        string mediaId,
        UserMediaDisposition disposition,
        CancellationToken cancellationToken)
    {
        var read = await store.OpenReadAsync(tenantId, ownerUserId, mediaId, RequestedRange(request), cancellationToken);
        switch (read.Status)
        {
            case UserMediaReadStatus.Ok:
                return new UserMediaContentResult(read, disposition);
            case UserMediaReadStatus.Expired:
                return new ObjectResult(new { code = ExpiredCode, message = "This media has expired." }) { StatusCode = StatusCodes.Status410Gone };
            case UserMediaReadStatus.Deleted:
                return new ObjectResult(new { code = DeletedCode, message = "This media was deleted." }) { StatusCode = StatusCodes.Status410Gone };
            case UserMediaReadStatus.RangeNotSatisfiable:
                return new UnsatisfiableRangeResult(read.TotalLength);
            default:
                return NotFound();
        }
    }

    public static IActionResult NotFound()
        => new ObjectResult(new { code = NotFoundCode, message = "Media not found." }) { StatusCode = StatusCodes.Status404NotFound };

    public static IActionResult Gone(UserMediaState state)
        => new ObjectResult(state == UserMediaState.Deleted
            ? new { code = DeletedCode, message = "This media was deleted." }
            : new { code = ExpiredCode, message = "This media has expired." }) { StatusCode = StatusCodes.Status410Gone };

    public static bool TryParseDisposition(string? value, out UserMediaDisposition disposition)
    {
        disposition = UserMediaDisposition.Inline;
        if (string.IsNullOrWhiteSpace(value) || value.Equals("inline", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value.Equals("attachment", StringComparison.OrdinalIgnoreCase))
        {
            disposition = UserMediaDisposition.Attachment;
            return true;
        }

        return false;
    }

    /// <summary>
    /// The single <c>bytes</c> range of the request, or <c>null</c> to serve everything. A header with another unit, several ranges or
    /// a malformed value is ignored, as RFC 9110 allows.
    /// </summary>
    private static UserMediaByteRange? RequestedRange(HttpRequest request)
    {
        RangeHeaderValue? header;
        try
        {
            header = request.GetTypedHeaders().Range;
        }
        catch (Exception)
        {
            return null;
        }

        if (header is null || !string.Equals(header.Unit.Value, "bytes", StringComparison.OrdinalIgnoreCase) || header.Ranges.Count != 1)
        {
            return null;
        }

        var range = header.Ranges.Single();
        return range.From is null && range.To is null ? null : new UserMediaByteRange(range.From, range.To);
    }

    public static string FileNameFor(UserMediaRecord record)
    {
        var extension = record.ContentType.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "image/png" => "png",
            "image/jpeg" => "jpg",
            "image/webp" => "webp",
            "image/gif" => "gif",
            "video/mp4" => "mp4",
            "video/webm" => "webm",
            "audio/mpeg" => "mp3",
            "audio/wav" or "audio/x-wav" => "wav",
            "audio/mp4" => "m4a",
            "audio/ogg" => "ogg",
            "application/pdf" => "pdf",
            _ => "bin",
        };
        var kind = record.ContentType.Split('/')[0].Trim().ToLowerInvariant() switch
        {
            "image" => "image",
            "video" => "video",
            "audio" => "audio",
            _ => "file",
        };
        return $"lari-{kind}-{record.CreatedAt.UtcDateTime:yyyyMMdd-HHmmss}.{extension}";
    }

    private sealed class UnsatisfiableRangeResult(long total) : IActionResult
    {
        public Task ExecuteResultAsync(ActionContext context)
        {
            var response = context.HttpContext.Response;
            response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            response.Headers[HeaderNames.ContentRange] = $"bytes */{total.ToString(CultureInfo.InvariantCulture)}";
            ApplySafetyHeaders(response);
            return Task.CompletedTask;
        }
    }

    internal static void ApplySafetyHeaders(HttpResponse response)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers[HeaderNames.CacheControl] = "private, no-store";
        response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers[HeaderNames.AcceptRanges] = "bytes";
    }

    private sealed class UserMediaContentResult(UserMediaReadResult read, UserMediaDisposition disposition) : IActionResult
    {
        public async Task ExecuteResultAsync(ActionContext context)
        {
            var response = context.HttpContext.Response;
            var record = read.Record!;
            await using (read)
            {
                response.StatusCode = read.IsPartial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
                response.ContentType = record.ContentType;
                response.ContentLength = read.RangeLength;
                ApplySafetyHeaders(response);
                if (read.IsPartial)
                {
                    response.Headers[HeaderNames.ContentRange] = string.Create(
                        CultureInfo.InvariantCulture,
                        $"bytes {read.RangeStart}-{read.RangeStart + read.RangeLength - 1}/{read.TotalLength}");
                }

                response.Headers[HeaderNames.ContentDisposition] = new ContentDispositionHeaderValue(
                    disposition == UserMediaDisposition.Attachment ? "attachment" : "inline") { FileName = FileNameFor(record) }.ToString();
                await read.Content!.CopyToAsync(response.Body, context.HttpContext.RequestAborted);
            }
        }
    }
}
