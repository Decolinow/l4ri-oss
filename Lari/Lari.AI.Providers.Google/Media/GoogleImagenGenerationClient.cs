using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Google.Configuration;

namespace Lari.AI.Providers.Google.Media;

/// <summary>
/// Imagen image generation and editing over the Vertex AI REST <c>predict</c> endpoint, authorized with a bearer token from <see cref="IGoogleAccessTokenProvider"/>.
/// Requests are sent once, without retry. A call whose model id is not configured fails before any request with <see cref="GoogleMediaConfigurationException"/>.
/// Non-success answers are thrown as <see cref="Lari.AI.Core.Shared.Errors.LariException"/> (category by status: 401/403 unauthorized, 429 rate limited, 408/502/503/504 model unavailable, 400/404/422 invalid request, otherwise provider error) with the bounded answer.
/// </summary>
/// <param name="options">Endpoint, project and model ids.</param>
/// <param name="httpClient">HTTP client used for the calls.</param>
/// <param name="accessTokenProvider">Source of the bearer token.</param>
public sealed class GoogleImagenGenerationClient(
    GoogleMediaOptions options,
    HttpClient httpClient,
    IGoogleAccessTokenProvider accessTokenProvider) : IImageGenerationClient, IImageEditingClient
{
    /// <inheritdoc/>
    /// <remarks>
    /// Uses <see cref="ImageGenerationRequest.ModelId"/> when the request names one; else <see cref="GoogleMediaOptions.ImagenModel"/>, or <see cref="GoogleMediaOptions.ImagenEditModel"/> when reference images are present (all must be materialized; at most 16 are sent, styled ones by role <c>style</c>).
    /// The count is clamped to 1 to 4 and the output format (default <c>image/png</c>) is sent as the MIME type. The request quality is not sent: Imagen has no such parameter. The result is marked provider-filtered when the service reports filtered media.
    /// </remarks>
    public async Task<ImageGenerationResult> GenerateAsync(
        ImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.References.Any(reference => !reference.IsMaterialized))
        {
            throw new ArgumentException(
                "All Google Imagen references must be materialized before invocation.",
                nameof(request));
        }

        var model = !string.IsNullOrWhiteSpace(request.ModelId)
            ? ImageModelIds.Resolve(request.ModelId, string.Empty)
            : request.References.Count > 0
            ? RequireModel(options.ImagenEditModel, nameof(GoogleMediaOptions.ImagenEditModel), "image generation with reference images")
            : RequireModel(options.ImagenModel, nameof(GoogleMediaOptions.ImagenModel), "image generation");
        using var message = new HttpRequestMessage(HttpMethod.Post, BuildModelUri(model, "predict"));
        await AddAuthorizationAsync(message, cancellationToken);
        var instance = new Dictionary<string, object?>
        {
            ["prompt"] = request.Prompt
        };
        AddReferenceImages(instance, request.References);
        message.Content = JsonContent.Create(new
        {
            instances = new[] { instance },
            parameters = new
            {
                sampleCount = Math.Clamp(request.Count, 1, 4),
                aspectRatio = MapAspectRatio(request.AspectRatio),
                outputOptions = new { mimeType = request.OutputFormat ?? "image/png" }
            }
        });

        using var response = await httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var payload = await GoogleMediaErrors.ReadPayloadAsync(
            response.Content, options.MaxImageResponseBytes, "Google Imagen", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw GoogleMediaErrors.Http("Google Imagen failed", response.StatusCode, payload);
        }

        var requestId = response.Headers.TryGetValues("x-request-id", out var requestIds)
            ? requestIds.FirstOrDefault()
            : null;
        var safetyResult = ExtractScalar(payload, "raiMediaFilteredCount") is "0" or null
            ? "provider-checked"
            : "provider-filtered";
        var images = ExtractBase64Values(payload, "bytesBase64Encoded")
            .Select(value => Image(Convert.FromBase64String(value), request.OutputFormat, requestId, safetyResult))
            .ToArray();
        if (images.Length == 0)
        {
            throw WasFiltered(payload)
                ? GoogleMediaErrors.ContentFiltered(
                    "Google Imagen", ExtractScalar(payload, "raiMediaFilteredCount"), ExtractScalar(payload, "raiMediaFilteredReasons"))
                : new InvalidDataException("Google Imagen returned no inline image bytes.");
        }

        return new ImageGenerationResult(images, "google-imagen", model);
    }

    /// <inheritdoc/>
    /// <remarks>Uses <see cref="GoogleMediaOptions.ImagenEditModel"/>. The image is the raw reference; a mask switches the edit mode to inpainting insertion. The count is clamped to 1 to 4.</remarks>
    public async Task<ImageGenerationResult> EditAsync(
        ImageEditRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.Image is not { Length: > 0 })
        {
            throw new ArgumentException("Image edit input cannot be empty.", nameof(request));
        }

        var editModel = RequireModel(options.ImagenEditModel, nameof(GoogleMediaOptions.ImagenEditModel), "image editing");
        using var message = new HttpRequestMessage(HttpMethod.Post, BuildModelUri(editModel, "predict"));
        await AddAuthorizationAsync(message, cancellationToken);
        var referenceImages = new List<object>
        {
            new
            {
                referenceType = "REFERENCE_TYPE_RAW",
                referenceId = 1,
                referenceImage = new
                {
                    bytesBase64Encoded = Convert.ToBase64String(request.Image),
                    mimeType = string.IsNullOrWhiteSpace(request.ContentType) ? "image/png" : request.ContentType
                }
            }
        };
        if (!string.IsNullOrWhiteSpace(request.Mask))
        {
            referenceImages.Add(new
            {
                referenceType = "REFERENCE_TYPE_MASK",
                referenceId = 2,
                referenceImage = new
                {
                    bytesBase64Encoded = request.Mask,
                    mimeType = "image/png"
                }
            });
        }

        message.Content = JsonContent.Create(new
        {
            instances = new[] { new { prompt = request.Prompt, referenceImages } },
            parameters = new
            {
                editMode = string.IsNullOrWhiteSpace(request.Mask)
                    ? "EDIT_MODE_DEFAULT"
                    : "EDIT_MODE_INPAINT_INSERTION",
                sampleCount = Math.Clamp(request.Count, 1, 4)
            }
        });

        using var response = await httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var payload = await GoogleMediaErrors.ReadPayloadAsync(
            response.Content, options.MaxImageResponseBytes, "Google Imagen", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw GoogleMediaErrors.Http("Google Imagen edit failed", response.StatusCode, payload);
        }

        var requestId = response.Headers.TryGetValues("x-request-id", out var requestIds)
            ? requestIds.FirstOrDefault()
            : null;
        var images = ExtractBase64Values(payload, "bytesBase64Encoded")
            .Select(value => Image(Convert.FromBase64String(value), request.OutputFormat, requestId, "provider-checked"))
            .ToArray();
        if (images.Length == 0)
        {
            throw WasFiltered(payload)
                ? GoogleMediaErrors.ContentFiltered(
                    "Google Imagen", ExtractScalar(payload, "raiMediaFilteredCount"), ExtractScalar(payload, "raiMediaFilteredReasons"))
                : new InvalidDataException("Google Imagen edit returned no inline image bytes.");
        }

        return new ImageGenerationResult(images, "google-imagen", editModel);
    }

    // The type comes from the bytes; the requested format is only the fallback for a file whose signature is not known.
    private static GeneratedImage Image(byte[] bytes, string? requestedFormat, string? requestId, string safetyResult)
        => new GeneratedImage(
            bytes,
            ImageSignature.DetectContentType(bytes) ?? requestedFormat ?? "image/png",
            null,
            requestId,
            safetyResult,
            null).WithDimensionsFromContent();

    private static bool WasFiltered(string payload)
        => GoogleMediaErrors.WasFiltered(ExtractScalar(payload, "raiMediaFilteredCount"));

    private static string RequireModel(string model, string parameterName, string purpose)
        => string.IsNullOrWhiteSpace(model)
            ? throw GoogleMediaConfigurationException.ModelNotConfigured(parameterName, purpose)
            : model.Trim();

    private static void AddReferenceImages(
        IDictionary<string, object?> instance,
        IReadOnlyList<ReferenceAsset> references)
    {
        if (references.Count == 0)
        {
            return;
        }

        instance["referenceImages"] = references.Take(16).Select((reference, index) => new
        {
            referenceType = reference.Role?.Equals("style", StringComparison.OrdinalIgnoreCase) == true
                ? "REFERENCE_TYPE_STYLE"
                : "REFERENCE_TYPE_RAW",
            referenceId = index + 1,
            referenceImage = new
            {
                bytesBase64Encoded = Convert.ToBase64String(reference.Content!),
                mimeType = string.IsNullOrWhiteSpace(reference.ContentType) ? "image/png" : reference.ContentType
            }
        }).ToArray();
    }

    private async Task AddAuthorizationAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        => message.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", await accessTokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false));

    private Uri BuildModelUri(string model, string action)
        => new($"{options.BaseUrl.TrimEnd('/')}/v1/projects/{Uri.EscapeDataString(options.ProjectId)}/locations/{Uri.EscapeDataString(options.Location)}/publishers/google/models/{Uri.EscapeDataString(model)}:{action}");

    private static string? MapAspectRatio(string? ratio)
        => ratio?.Trim() switch
        {
            "1:1" or "3:4" or "4:3" or "16:9" or "9:16" => ratio.Trim(),
            _ => null
        };

    internal static IReadOnlyList<string> ExtractBase64Values(string payload, string propertyName)
    {
        using var document = JsonDocument.Parse(payload);
        var values = new List<string>();
        Visit(document.RootElement, propertyName, values);
        return values;
    }

    private static string? ExtractScalar(string payload, string propertyName)
    {
        using var document = JsonDocument.Parse(payload);
        return FindScalar(document.RootElement, propertyName);
    }

    private static string? FindScalar(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals(propertyName))
                {
                    return property.Value.ToString();
                }

                var nested = FindScalar(property.Value, propertyName);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindScalar(item, propertyName);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static void Visit(JsonElement element, string propertyName, ICollection<string> values)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals(propertyName) && property.Value.ValueKind == JsonValueKind.String)
                {
                    values.Add(property.Value.GetString()!);
                }
                else
                {
                    Visit(property.Value, propertyName, values);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                Visit(item, propertyName, values);
            }
        }
    }

    private static string Bounded(string payload)
        => string.IsNullOrWhiteSpace(payload) ? "provider returned no details" : payload[..Math.Min(payload.Length, 500)];
}
