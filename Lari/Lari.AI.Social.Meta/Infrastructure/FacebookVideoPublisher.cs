using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Ports;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>
/// Publishes a regular (long, any aspect ratio) Facebook Page video through one request to <c>POST /{page-id}/videos</c>, the
/// counterpart of the photo flow: either Facebook fetches a public <c>file_url</c> (<see cref="MetaOptions.VideoUploadViaFileUrl"/>
/// and a storage that can sign one) or the bytes go as <c>multipart/form-data</c> in the file part <c>source</c>, streamed from the
/// storage and never loaded whole. <c>description</c> is the caption, <c>title</c> comes from <c>facebook.title</c>,
/// <c>published</c> and <c>scheduled_publish_time</c> follow the same rules as the other formats, and the response <c>id</c> is the
/// external post id. A video larger than <see cref="MetaOptions.MaxVideoUploadBytes"/> fails with <c>asset_too_large</c> before the
/// stream is opened; the resumable multi-phase upload for larger files is not implemented. None of this has been run against a live
/// Page: the part name, the bearer header for multipart, the size limit, the scheduling fields and the response shape are to be
/// confirmed there.
/// </summary>
internal sealed class FacebookVideoPublisher(HttpClient httpClient, MetaOptions options)
{
    public async Task<PublishResult> PublishAsync(
        PublishableContent content,
        FacebookPublishMetadata metadata,
        FacebookMedia? media,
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
                    ? "A video post requires exactly one video; none was provided."
                    : "The video of a video post must be resolved by the publishing adapter before it reaches the client.");
        }

        var published = !metadata.Unpublished && scheduledAt is null;
        var viaUrl = options.VideoUploadViaFileUrl && !string.IsNullOrWhiteSpace(media.PublicUrl);
        if (viaUrl)
        {
            var body = new Dictionary<string, object?>
            {
                ["file_url"] = media.PublicUrl,
                ["published"] = published,
                ["access_token"] = accessToken,
            };
            AddDescriptive(body, content, metadata, scheduledAt, fields);
            using var urlRequest = new HttpRequestMessage(HttpMethod.Post, $"/{apiVersion}/{pageId}/videos")
            {
                Content = JsonContent.Create(body)
            };

            var urlResponse = await GraphHttp.SendAsync(httpClient, urlRequest, options.RequestTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            return ReadResponse(urlResponse, accessToken);
        }

        if (media.SizeBytes > options.MaxVideoUploadBytes)
        {
            return PublishResult.Failure(
                "asset_too_large",
                $"The video is {media.SizeBytes} bytes; the configured upload cap (MetaOptions.MaxVideoUploadBytes) is {options.MaxVideoUploadBytes} bytes.");
        }

        var stream = await media.OpenRead(cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return PublishResult.Failure("asset_not_found", $"No stored object was found for key '{media.StorageKey}'.");
        }

        try
        {
            using var form = new MultipartFormDataContent();
            var file = new StreamContent(stream);
            if (System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(media.ContentType, out var contentType))
            {
                file.Headers.ContentType = contentType;
            }

            form.Add(file, "source", "video");
            form.Add(new StringContent(published ? "true" : "false"), "published");
            var extra = new Dictionary<string, object?>();
            AddDescriptive(extra, content, metadata, scheduledAt, fields);
            foreach (var (key, value) in extra)
            {
                form.Add(
                    new StringContent(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty),
                    key);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, $"/{apiVersion}/{pageId}/videos") { Content = form };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            var response = await GraphHttp.SendAsync(httpClient, request, options.VideoUploadTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            return ReadResponse(response, accessToken);
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void AddDescriptive(
        Dictionary<string, object?> target,
        PublishableContent content,
        FacebookPublishMetadata metadata,
        DateTimeOffset? scheduledAt,
        IReadOnlyList<KeyValuePair<string, object>> fields)
    {
        if (!string.IsNullOrWhiteSpace(content.Caption))
        {
            target["description"] = content.Caption;
        }

        if (!string.IsNullOrWhiteSpace(metadata.Title))
        {
            target["title"] = metadata.Title;
        }

        if (scheduledAt is { } scheduled)
        {
            target["scheduled_publish_time"] = FacebookSchedule.ToUnixSeconds(scheduled);
        }

        foreach (var field in fields)
        {
            target[field.Key] = field.Value;
        }
    }

    private static PublishResult ReadResponse(GraphResponse response, string accessToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            return FacebookGraphErrors.ToFailure(response.StatusCode, response.Body, response.Headers, accessToken);
        }

        var parsed = System.Text.Json.JsonSerializer.Deserialize<VideoResponse>(response.Body);
        return parsed?.Id is { Length: > 0 } id
            ? PublishResult.Success(id)
            : PublishFailures.OutcomeUnknown("invalid_publish_response", "Facebook did not return a video id.");
    }

    private sealed record VideoResponse([property: JsonPropertyName("id")] string? Id);
}
