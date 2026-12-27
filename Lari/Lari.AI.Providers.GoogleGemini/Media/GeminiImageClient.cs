using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;
using Lari.AI.Providers.GoogleGemini.Wire;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Providers.GoogleGemini.Media;

/// <summary>
/// Gemini image generation (Nano Banana) with a paid-plan API key. It generates from a prompt and optional reference
/// images (identity references arrive through <see cref="ImageGenerationRequest.References"/>, the anchor first) and edits
/// an image from a prompt (<see cref="IImageEditingClient"/>; the service has no mask, so a mask is refused).
/// <para>
/// Every image is one billed service call: <c>Count</c> greater than one makes that many calls, one after the other, and a
/// failure of a later call fails the whole request (the images already paid for are lost), so ask for one image at a time
/// when cost matters. Results carry the token usage of their own call, a <c>SynthID</c> watermark note and the request id.
/// A safety refusal is the permanent <see cref="GeminiErrorCodes.SafetyBlocked"/> failure: the client never retries it and
/// never alters the prompt or the references to get past it. The service is asked not to store the interaction unless the
/// host allowed <c>StoreInteractions</c>.
/// </para>
/// </summary>
public sealed class GeminiImageClient(GeminiOptions options, HttpClient httpClient, ILogger? logger = null) : IImageGenerationClient, IImageEditingClient
{
    private readonly GeminiRequestSender _sender = new(options, httpClient);

    /// <inheritdoc/>
    /// <remarks>
    /// Validates the prompt, the count (up to <see cref="GeminiOptions.MaxImageCount"/>), the output format, the references and the aspect ratio before any call.
    /// Throws <see cref="ArgumentException"/> for an invalid request and <see cref="GeminiException"/> for a service failure.
    /// </remarks>
    public async Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        GeminiRules.Prompt(request.Prompt);
        var effective = EffectiveOptions(request.ModelId);
        GeminiRules.Count(effective, request.Count);
        GeminiRules.OutputFormat(request.OutputFormat);
        var call = new GeminiImageCall(
            request.Prompt,
            GeminiRules.ImageReferences(effective, request.References),
            GeminiRules.AspectRatio(request.AspectRatio, GeminiRules.ImageAspectRatios, "image"),
            GeminiRules.ImageSize(effective, request.Quality));
        return await RunAsync(effective, call, request.Count, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>A mask is refused with <see cref="ArgumentException"/> because the service has no mask. The image goes inline in the request; the aspect ratio is not sent.</remarks>
    public async Task<ImageGenerationResult> EditAsync(ImageEditRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        GeminiRules.Prompt(request.Prompt);
        if (!string.IsNullOrWhiteSpace(request.Mask))
        {
            throw new ArgumentException(
                "Gemini image editing has no mask: describe the edit in the prompt. A mask is never ignored silently.", nameof(request));
        }

        GeminiRules.Count(options, request.Count);
        GeminiRules.OutputFormat(request.OutputFormat);
        var call = new GeminiImageCall(
            request.Prompt,
            [GeminiRules.Inline(request.Image, request.ContentType)],
            null,
            GeminiRules.ImageSize(options, request.Quality));
        return await RunAsync(options, call, request.Count, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The configured options, or a copy with the model of one request; a model id that is not usable is refused before any call.</summary>
    private GeminiOptions EffectiveOptions(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId) || string.Equals(modelId.Trim(), options.ImageModel, StringComparison.OrdinalIgnoreCase))
        {
            return options;
        }

        return GeminiRules.IsModelId(modelId.Trim())
            ? options.ForImageModel(modelId.Trim())
            : throw new ArgumentException("The image model must be a model id of letters, digits, dot, underscore and hyphen.", nameof(modelId));
    }

    private static string ApiName(GeminiImageApi api) => api == GeminiImageApi.Interactions ? "interactions" : "generate-content";

    private async Task<ImageGenerationResult> RunAsync(GeminiOptions effective, GeminiImageCall call, int count, CancellationToken cancellationToken)
    {
        var sender = ReferenceEquals(effective, options) ? _sender : new GeminiRequestSender(effective, httpClient);
        var body = GeminiImageWire.Build(effective, call);
        if (body.Length > effective.MaxRequestBytes)
        {
            throw new ArgumentException(
                $"The request is {body.Length} bytes, above the {effective.MaxRequestBytes} byte cap; use fewer or smaller references.", nameof(call));
        }

        var path = GeminiImageWire.Path(effective);
        var revision = effective.ImageApi == GeminiImageApi.Interactions;
        var images = new List<GeneratedImage>(count);
        for (var index = 0; index < count; index++)
        {
            GeminiImageOutput output;
            try
            {
                var response = await sender.SendAsync(
                    () => sender.Create(HttpMethod.Post, path, body, revision),
                    effective.ImageTimeoutSeconds,
                    effective.MaxResponseBytes + 4096,
                    cancellationToken).ConfigureAwait(false);
                output = GeminiImageWire.Parse(effective, response.Body);
            }
            catch (GeminiException exception)
            {
                var api = ApiName(effective.ImageApi);
                logger?.LogWarning(
                    "Gemini image call failed: model {Model}, api {Api}, status {Status}, code {Code}, detail: {Detail}",
                    effective.ImageModel, api, exception.StatusCode is { } status ? (int)status : 0, exception.Code, exception.Message);
                var billed = index > 0 ? $" {index} of {count} images were already generated and billed; they are attached as PartialResult." : string.Empty;
                throw new GeminiException(
                    exception.Category,
                    $"Gemini image call failed (model {effective.ImageModel}, api {api}): {exception.Message}{billed}",
                    exception.StatusCode,
                    exception.RetryAfter,
                    exception.IsOutcomeUnknown,
                    exception)
                {
                    PartialResult = index > 0 ? new ImageGenerationResult([.. images], GeminiOptions.ProviderName, effective.ImageModel) : null
                };
            }

            images.Add(new GeneratedImage(
                output.Content,
                output.ContentType,
                RevisedPrompt: null,
                ProviderRequestId: output.RequestId,
                SafetyResult: "not_blocked",
                Watermark: "SynthID",
                Usage: output.Usage).WithDimensionsFromContent());
        }

        return new ImageGenerationResult(images, GeminiOptions.ProviderName, effective.ImageModel);
    }
}
