using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Ports;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// Publishes a Facebook Page Reel through <c>POST /{page-id}/video_reels</c>:
/// <list type="number">
/// <item><c>upload_phase=start</c> returns a <c>video_id</c> (and an <c>upload_url</c>);</item>
/// <item>the video is uploaded to <c>rupload.facebook.com</c>, either as binary (<c>offset</c>, <c>file_size</c>,
/// <c>Authorization: OAuth</c>) or by asking Facebook to fetch a public <c>file_url</c>;</item>
/// <item><c>GET /{video_id}?fields=status</c> is polled until the upload is complete;</item>
/// <item><c>upload_phase=finish</c> sends <c>video_state</c> (<c>PUBLISHED</c> or <c>DRAFT</c>), <c>description</c>,
/// <c>title</c> and <c>is_ai_generated</c>.</item>
/// </list>
/// The <c>video_id</c> is the external post id. The session is remembered per tenant and idempotency key in
/// <see cref="IFacebookReelSessionStore"/>, so a retry reuses the <c>video_id</c> (and skips an upload that was
/// already accepted) instead of opening a second session. A Reel still processing when the polling attempts run out is a
/// retryable <c>facebook_reel_not_ready</c> failure. None of this has been run against a live Page.
/// </summary>
internal sealed class FacebookReelPublisher(
    HttpClient httpClient,
    MetaOptions options,
    IFacebookReelSessionStore? sessionStore)
{
    public async Task<PublishResult> PublishAsync(
        PublishableContent content,
        FacebookPublishMetadata metadata,
        FacebookMedia? media,
        string idempotencyKey,
        string apiVersion,
        string pageId,
        string accessToken,
        DateTimeOffset? scheduledAt,
        IReadOnlyList<KeyValuePair<string, object>> fields,
        CancellationToken cancellationToken)
    {
        if (media is null)
        {
            return PublishResult.Failure(
                "media_required",
                content.MediaStorageKeys.Count == 0
                    ? "A Reel requires exactly one video; none was provided."
                    : "The video of a Reel must be resolved by the publishing adapter before it reaches the client.");
        }

        if (!GraphPageId.IsValid(pageId))
        {
            return PublishResult.Failure(GraphPageId.InvalidCode, GraphPageId.InvalidMessage);
        }

        var tenantKey = content.TenantId ?? string.Empty;

        // The session belongs to the tenant, the Page and the idempotency key: the same key on another Page is another Reel.
        idempotencyKey = $"{pageId}:{idempotencyKey}";
        var reservationHeld = false;
        try
        {
            FacebookReelSession? session = null;
            if (sessionStore is not null)
            {
                var reservation = await sessionStore.TryReserveAsync(
                    tenantKey, idempotencyKey, DateTimeOffset.UtcNow.Add(ReservationLifetime(options)), cancellationToken).ConfigureAwait(false);
                if (reservation.Acquired)
                {
                    reservationHeld = true;
                }
                else if (reservation.Session.IsReservation)
                {
                    return PublishResult.Failure(
                        FacebookErrorCodes.ReelInProgress,
                        "Another attempt with the same idempotency key is opening the Reel upload; retry the publish later.",
                        retryable: true);
                }
                else
                {
                    session = reservation.Session;
                }
            }

            if (session is null)
            {
                var (started, startFailure) = await StartAsync(apiVersion, pageId, accessToken, cancellationToken).ConfigureAwait(false);
                if (startFailure is not null)
                {
                    return startFailure;
                }

                session = started!;
                reservationHeld = false;
                await SaveAsync(tenantKey, idempotencyKey, session, cancellationToken).ConfigureAwait(false);
            }

            if (!session.Uploaded)
            {
                var uploadFailure = await UploadAsync(media, session, apiVersion, accessToken, cancellationToken).ConfigureAwait(false);
                if (uploadFailure is not null)
                {
                    return uploadFailure;
                }

                session = session with { Uploaded = true };
                await SaveAsync(tenantKey, idempotencyKey, session, cancellationToken).ConfigureAwait(false);
            }

            var statusFailure = await WaitForUploadAsync(session.VideoId, apiVersion, accessToken, cancellationToken).ConfigureAwait(false);
            if (statusFailure is not null)
            {
                if (statusFailure.ErrorCode is FacebookErrorCodes.ProcessingFailed or FacebookErrorCodes.UploadFailed && sessionStore is not null)
                {
                    // error / expired: the session cannot be finished, so the next attempt must open a new one.
                    await sessionStore.RemoveAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
                }

                return statusFailure;
            }

            PublishResult finish;
            try
            {
                finish = await FinishAsync(content, metadata, session.VideoId, apiVersion, pageId, accessToken, scheduledAt, fields, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception) when (!GraphHttp.IsDefinitelyNotSent(exception))
            {
                // The finish may have been applied (timeout, reset, truncated response): a retry could publish a second
                // Reel, so it is not retryable. The session is kept for diagnosis and a deliberate manual retry.
                // The video id came back from the start phase, and the status adapter reads it (facebook.format = reel).
                return PublishFailures.OutcomeUnknown(
                    FacebookErrorCodes.OutcomeUnknown,
                    "The Facebook request to finish the Reel did not complete; the Reel may or may not have been published. Check the Page before publishing again.",
                    session.VideoId);
            }

            if (finish.IsSuccess && sessionStore is not null)
            {
                await sessionStore.RemoveAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
            }

            return finish;
        }
        catch (HttpRequestException exception)
        {
            // The session is kept: the retry reuses the video_id.
            return PublishFailures.Transport(FacebookGraphErrors.ExceptionText(exception, accessToken), retryable: true);
        }
        catch (JsonException)
        {
            return PublishResult.Failure("invalid_publish_response", "Facebook returned a response that is not valid JSON.");
        }
        finally
        {
            if (reservationHeld && sessionStore is not null)
            {
                // The start phase did not produce a session; release the key so the next attempt can open one.
                await sessionStore.RemoveAsync(tenantKey, idempotencyKey, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static TimeSpan ReservationLifetime(MetaOptions options)
        => TimeSpan.FromSeconds(Math.Max(1, options.RequestTimeoutSeconds) * 2 + 30);

    private async Task SaveAsync(
        string tenantKey, string idempotencyKey, FacebookReelSession session, CancellationToken cancellationToken)
    {
        if (sessionStore is not null)
        {
            var lifetime = TimeSpan.FromHours(Math.Max(1, options.ReelSessionLifetimeHours));
            await sessionStore.SetAsync(tenantKey, idempotencyKey, session, DateTimeOffset.UtcNow.Add(lifetime), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<(FacebookReelSession? Session, PublishResult? Failure)> StartAsync(
        string apiVersion, string pageId, string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{apiVersion}/{pageId}/video_reels")
        {
            Content = JsonContent.Create(new Dictionary<string, object?>
            {
                ["upload_phase"] = "start",
                ["access_token"] = accessToken,
            })
        };

        var response = await SendAsync(request, options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        var body = response.Body;
        if (!response.IsSuccessStatusCode)
        {
            return (null, Failure(response, body, accessToken));
        }

        var parsed = JsonSerializer.Deserialize<StartResponse>(body);
        return parsed?.VideoId is { Length: > 0 } videoId
            ? (new FacebookReelSession(videoId, parsed.UploadUrl, false), null)
            : (null, PublishResult.Failure("invalid_start_response", "Facebook did not return a video id for the Reel."));
    }

    private async Task<PublishResult?> UploadAsync(
        FacebookMedia media,
        FacebookReelSession session,
        string apiVersion,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var uploadUrl = ResolveUploadUrl(session, apiVersion);
        using var request = new HttpRequestMessage(HttpMethod.Post, uploadUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", accessToken);

        Stream? stream = null;
        try
        {
            if (options.ReelUploadViaFileUrl && !string.IsNullOrWhiteSpace(media.PublicUrl))
            {
                request.Headers.TryAddWithoutValidation("file_url", media.PublicUrl);
            }
            else
            {
                stream = await media.OpenRead(cancellationToken).ConfigureAwait(false);
                if (stream is null)
                {
                    return PublishResult.Failure("asset_not_found", $"No stored object was found for key '{media.StorageKey}'.");
                }

                var size = stream.CanSeek ? stream.Length : media.SizeBytes;
                request.Headers.TryAddWithoutValidation("offset", "0");
                request.Headers.TryAddWithoutValidation("file_size", size.ToString(System.Globalization.CultureInfo.InvariantCulture));
                request.Content = new StreamContent(stream);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                request.Content.Headers.ContentLength = size;
            }

            var response = await SendAsync(request, options.ReelUploadTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            var body = response.Body;
            if (!response.IsSuccessStatusCode)
            {
                return Failure(response, body, accessToken);
            }

            return JsonSerializer.Deserialize<SuccessResponse>(body)?.Success == true
                ? null
                : PublishResult.Failure(
                    FacebookErrorCodes.UploadFailed, "Facebook did not confirm the Reel upload.", retryable: true);
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>
    /// The <c>upload_url</c> of <c>start</c> is used only when it is an https URL on facebook.com, because the page
    /// token is sent to it; any other value falls back to the configured upload host.
    /// </summary>
    private Uri ResolveUploadUrl(FacebookReelSession session, string apiVersion)
    {
        if (Uri.TryCreate(session.UploadUrl, UriKind.Absolute, out var returned)
            && returned.Scheme == Uri.UriSchemeHttps
            && (returned.Host == "facebook.com" || returned.Host.EndsWith(".facebook.com", StringComparison.OrdinalIgnoreCase)))
        {
            return returned;
        }

        var baseUrl = options.ReelUploadBaseUrl.TrimEnd('/');
        return new Uri($"{baseUrl}/video-upload/{apiVersion}/{Uri.EscapeDataString(session.VideoId)}");
    }

    /// <summary>
    /// Reads <c>status</c> until the upload is complete. Returns null to continue, a permanent failure for
    /// <c>error</c> and <c>expired</c>, and a retryable one when the attempts run out.
    /// </summary>
    private async Task<PublishResult?> WaitForUploadAsync(
        string videoId, string apiVersion, string accessToken, CancellationToken cancellationToken)
    {
        var attempts = Math.Max(1, options.ReelPollAttempts);
        var interval = TimeSpan.FromSeconds(Math.Max(0, options.ReelPollIntervalSeconds));
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"/{apiVersion}/{Uri.EscapeDataString(videoId)}?fields=status");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var response = await SendAsync(request, options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            var body = response.Body;
            if (!response.IsSuccessStatusCode)
            {
                return Failure(response, body, accessToken);
            }

            var status = JsonSerializer.Deserialize<VideoStatusResponse>(body)?.Status;
            switch (status?.State)
            {
                case "error":
                    return PublishResult.Failure(
                        FacebookErrorCodes.ProcessingFailed, "Facebook reported the Reel as error; it cannot be published.");
                case "expired":
                    return PublishResult.Failure(
                        FacebookErrorCodes.UploadFailed, "The Reel upload session expired before the Reel was finished.");
                case "upload_complete" or "ready":
                    return null;
            }

            if (status?.UploadingPhase?.Status == "complete")
            {
                return null;
            }
        }

        return PublishResult.Failure(
            FacebookErrorCodes.ReelNotReady,
            "Facebook has not finished receiving the Reel yet; retry the publish later.",
            retryable: true);
    }

    private async Task<PublishResult> FinishAsync(
        PublishableContent content,
        FacebookPublishMetadata metadata,
        string videoId,
        string apiVersion,
        string pageId,
        string accessToken,
        DateTimeOffset? scheduledAt,
        IReadOnlyList<KeyValuePair<string, object>> fields,
        CancellationToken cancellationToken)
    {
        // video_state=SCHEDULED with scheduled_publish_time on finish is to be confirmed in the live run.
        var body = new Dictionary<string, object?>
        {
            ["upload_phase"] = "finish",
            ["video_id"] = videoId,
            ["video_state"] = scheduledAt is not null ? "SCHEDULED" : metadata.Unpublished ? "DRAFT" : "PUBLISHED",
        };
        if (scheduledAt is { } scheduled)
        {
            body["scheduled_publish_time"] = FacebookSchedule.ToUnixSeconds(scheduled);
        }

        if (!string.IsNullOrWhiteSpace(content.Caption))
        {
            body["description"] = content.Caption;
        }

        if (metadata.Title is not null)
        {
            body["title"] = metadata.Title;
        }

        // The AI label (is_ai_generated) comes from the per-format table.
        foreach (var field in fields)
        {
            body[field.Key] = field.Value;
        }

        body["access_token"] = accessToken;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{apiVersion}/{pageId}/video_reels")
        {
            Content = JsonContent.Create(body)
        };

        var response = await SendAsync(request, options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        var responseBody = response.Body;
        if (!response.IsSuccessStatusCode)
        {
            // A 5xx on the finish may follow an applied finish: the video id lets the status adapter tell.
            var failure = Failure(response, responseBody, accessToken);
            return failure.ErrorKind == PublishErrorKinds.ServerError ? failure with { ReconciliationId = videoId } : failure;
        }

        return JsonSerializer.Deserialize<SuccessResponse>(responseBody)?.Success == true
            ? PublishResult.Success(videoId)
            : PublishFailures.OutcomeUnknown(
                "invalid_finish_response", "Facebook did not confirm that the Reel was finished.", videoId);
    }

    /// <summary>Sends the request with its own time limit; a timeout surfaces as an <see cref="HttpRequestException"/>.</summary>
    private Task<GraphResponse> SendAsync(HttpRequestMessage request, int timeoutSeconds, CancellationToken cancellationToken)
        => GraphHttp.SendAsync(httpClient, request, timeoutSeconds, cancellationToken);

    private static PublishResult Failure(GraphResponse response, string body, string accessToken)
        => FacebookGraphErrors.ToFailure(response.StatusCode, body, response.Headers, accessToken);

    private sealed record StartResponse(
        [property: JsonPropertyName("video_id")] string? VideoId,
        [property: JsonPropertyName("upload_url")] string? UploadUrl);

    private sealed record SuccessResponse([property: JsonPropertyName("success")] bool? Success);

    private sealed record VideoStatusResponse([property: JsonPropertyName("status")] VideoStatusBody? Status);

    private sealed record VideoStatusBody(
        [property: JsonPropertyName("video_status")] string? State,
        [property: JsonPropertyName("uploading_phase")] PhaseStatus? UploadingPhase);

    private sealed record PhaseStatus([property: JsonPropertyName("status")] string? Status);
}
