using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.Threads.Configuration;
using Lari.AI.Social.Threads.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Threads.Infrastructure;

/// <summary>
/// Publishes through the two-step flow of the Threads API: <c>POST /v1.0/{user-id}/threads</c> creates a media container and
/// <c>POST /v1.0/{user-id}/threads_publish</c> publishes it, after the container status is <c>FINISHED</c>. Failures are returned, not thrown.
/// </summary>
/// <remarks>
/// Only the publish call can publish: a timeout, an unclear transport failure or an unreadable success there is <c>outcome_unknown</c>
/// and not retryable, and a 5xx there is not retryable. Failures of the earlier calls are retryable where the cause is temporary.
/// </remarks>
/// <param name="httpClient">Client pointed at the Threads API base address.</param>
/// <param name="options">Source of the host token, user id and limits.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token and user id.</param>
/// <param name="containerStore">Optional memory of containers by idempotency key.</param>
public sealed class ThreadsApiClient(
    HttpClient httpClient,
    IOptions<ThreadsOptions> options,
    ISocialAccountCredentialResolver? credentialResolver = null,
    IThreadsContainerStore? containerStore = null) : IThreadsClient
{
    /// <summary>A container lives 24 hours at Threads; it is remembered for slightly less.</summary>
    private static readonly TimeSpan ContainerLifetime = TimeSpan.FromHours(23);

    private readonly ThreadsOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<PublishResult> PublishAsync(
        PublishableContent content, string? imageUrl, string idempotencyKey, CancellationToken cancellationToken)
    {
        var accessToken = _options.AccessToken;
        var userId = _options.UserId;
        if (PublishingAccountMetadata.TryGetSelectedAccount(content, out _))
        {
            var credential = await PublishingAccountMetadata.ResolveSelectedCredentialAsync(
                credentialResolver, content.TenantId, content.Network, content.PlatformMetadata, cancellationToken).ConfigureAwait(false);
            if (credential is null)
            {
                return PublishResult.Failure(
                    "channel_account_not_authorized", "The selected Threads account could not provide an active publishing credential.");
            }

            accessToken = credential.AccessToken;
            userId = PublishingAccountMetadata.GetExternalAccountId(content) ?? credential.Account.ExternalAccountId;
        }

        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(userId))
        {
            return PublishResult.Failure("provider_not_configured", "The Threads adapter requires an access token and a user id.");
        }

        if (!ThreadsId.IsValid(userId))
        {
            return PublishResult.Failure(ThreadsErrorCodes.InvalidAccountId, "The Threads user id must contain only digits.");
        }

        var tenantKey = content.TenantId ?? string.Empty;
        var containerId = containerStore is null
            ? null
            : await containerStore.GetAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
        if (!ThreadsId.IsValid(containerId))
        {
            var fields = new Dictionary<string, string> { ["media_type"] = imageUrl is null ? "TEXT" : "IMAGE", ["text"] = content.Caption };
            if (imageUrl is not null)
            {
                fields["image_url"] = imageUrl;
                if (content.PlatformMetadata is not null
                    && content.PlatformMetadata.TryGetValue(PlatformMetadataKeys.Threads.AltText, out var altText)
                    && !string.IsNullOrWhiteSpace(altText))
                {
                    fields["alt_text"] = altText.Trim();
                }
            }

            try
            {
                var created = await SendAsync(HttpMethod.Post, $"/v1.0/{userId}/threads", accessToken, fields, cancellationToken).ConfigureAwait(false);
                if (!created.IsSuccessStatusCode)
                {
                    // Creating a container publishes nothing, so a repeat is safe even after a 5xx.
                    return PublishFailures.FromHttp(
                        created.StatusCode, OutboundHttp.SafeText(created.Body, accessToken), created.Headers, serverErrorRetryable: true);
                }

                containerId = ReadString(created.Body, "id");
            }
            catch (HttpRequestException exception)
            {
                return PublishFailures.Transport(OutboundHttp.SafeText(exception.Message, accessToken), retryable: true);
            }

            if (!ThreadsId.IsValid(containerId))
            {
                return PublishResult.Failure("invalid_create_response", "Threads did not return a valid media container id.");
            }

            if (containerStore is not null)
            {
                await containerStore.SetAsync(
                    tenantKey, idempotencyKey, containerId!, DateTimeOffset.UtcNow.Add(ContainerLifetime), cancellationToken).ConfigureAwait(false);
            }
        }

        var containerFailure = await WaitForContainerAsync(containerId!, accessToken, cancellationToken).ConfigureAwait(false);
        if (containerFailure is not null)
        {
            if (containerStore is not null && containerFailure.ErrorCode == "container_error")
            {
                await containerStore.RemoveAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
            }

            return containerFailure;
        }

        try
        {
            var published = await SendAsync(
                HttpMethod.Post, $"/v1.0/{userId}/threads_publish", accessToken,
                new Dictionary<string, string> { ["creation_id"] = containerId! }, cancellationToken).ConfigureAwait(false);
            if (!published.IsSuccessStatusCode)
            {
                return PublishFailures.FromHttp(
                    published.StatusCode, OutboundHttp.SafeText(published.Body, accessToken), published.Headers);
            }

            var postId = ReadString(published.Body, "id");
            if (!ThreadsId.IsValid(postId))
            {
                return PublishFailures.OutcomeUnknown(
                    "invalid_publish_response",
                    "Threads did not return a published post id; the post may have been published. Check the account before publishing again.");
            }

            if (containerStore is not null)
            {
                await containerStore.RemoveAsync(tenantKey, idempotencyKey, cancellationToken).ConfigureAwait(false);
            }

            return PublishResult.Success(postId!);
        }
        catch (HttpRequestException exception) when (!OutboundHttp.IsDefinitelyNotSent(exception))
        {
            return PublishFailures.OutcomeUnknown(
                ThreadsErrorCodes.OutcomeUnknown,
                "The Threads publish request did not complete; the post may or may not have been published. Check the account before publishing again.");
        }
        catch (HttpRequestException exception)
        {
            return PublishFailures.Transport(OutboundHttp.SafeText(exception.Message, accessToken), retryable: true);
        }
    }

    private async Task<PublishResult?> WaitForContainerAsync(string containerId, string accessToken, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < Math.Max(1, _options.ContainerPollAttempts); attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, _options.ContainerPollIntervalSeconds)), cancellationToken).ConfigureAwait(false);
            }

            string? status;
            try
            {
                var response = await SendAsync(HttpMethod.Get, $"/v1.0/{containerId}?fields=status", accessToken, fields: null, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return PublishFailures.FromHttp(
                        response.StatusCode, OutboundHttp.SafeText(response.Body, accessToken), response.Headers, serverErrorRetryable: true);
                }

                status = ReadString(response.Body, "status");
            }
            catch (HttpRequestException exception)
            {
                return PublishFailures.Transport(OutboundHttp.SafeText(exception.Message, accessToken), retryable: true);
            }

            switch (status)
            {
                case "FINISHED":
                    return null;
                case "PUBLISHED":
                    return PublishResult.Failure(
                        ThreadsErrorCodes.ContainerAlreadyPublished,
                        "Threads reports the media container as already published; the post is on the account. Do not publish again.");
                case "ERROR":
                case "EXPIRED":
                    return PublishResult.Failure("container_error", $"Threads reported the media container as {status}; it cannot be published.");
            }
        }

        return PublishResult.Failure("container_not_ready", "Threads has not finished processing the post yet; retry the publish later.", retryable: true);
    }

    private async Task<OutboundHttpResponse> SendAsync(
        HttpMethod method, string path, string accessToken, Dictionary<string, string>? fields, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (fields is not null)
        {
            request.Content = new FormUrlEncodedContent(fields);
        }

        return await OutboundHttp.SendAsync(httpClient, request, _options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
    }

    private static string? ReadString(string body, string name)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
