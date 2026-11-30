using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Providers.HeyGen.Http;

namespace Lari.AI.Providers.HeyGen.Assets;

/// <summary>Uploads image or audio bytes as a HeyGen asset (<c>POST /v3/assets</c>, multipart, part <c>file</c>).</summary>
internal sealed class HeyGenAssetClient(HeyGenOptions options, HttpClient httpClient)
{
    public const long MaxImageBytes = 32L * 1024 * 1024;
    public const long MaxAssetBytes = 50L * 1024 * 1024;

    private readonly HeyGenRequestSender _sender = new(options, httpClient);

    /// <summary>Refuses an oversized file before any request is sent.</summary>
    public static void EnsureWithinLimits(byte[] content, bool isImage, string what)
    {
        var limit = isImage ? MaxImageBytes : MaxAssetBytes;
        if (content.LongLength > limit)
        {
            throw new ArgumentException(
                $"The {what} is {content.LongLength} bytes; HeyGen accepts at most {limit} bytes.", nameof(content));
        }
    }

    public Task<string> UploadAsync(
        byte[] content, string contentType, string fileName, string? idempotencyKey, CancellationToken cancellationToken)
        => _sender.SendAsync(
            () =>
            {
                var file = new ByteArrayContent(content);
                file.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
                var form = new MultipartFormDataContent { { file, "file", fileName } };
                var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{options.BaseUrl.TrimEnd('/')}/v3/assets"))
                {
                    Content = form
                };
                request.Headers.TryAddWithoutValidation("x-api-key", options.ApiKey);
                if (!string.IsNullOrWhiteSpace(idempotencyKey))
                {
                    request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
                }

                return request;
            },
            async (response, token) =>
            {
                var body = await response.Content.ReadFromJsonAsync<UploadResponse>(token).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(body?.Data?.AssetId)
                    ? throw new InvalidDataException("HeyGen did not return an asset id.")
                    : body.Data.AssetId;
            },
            safeToRepeat: false,
            cancellationToken);

    private sealed record UploadResponse([property: JsonPropertyName("data")] UploadData? Data);

    private sealed record UploadData([property: JsonPropertyName("asset_id")] string? AssetId);
}
