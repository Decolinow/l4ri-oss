using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.UserMedia.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.UserMedia.Application;

/// <summary>
/// <see cref="IOcrFallbackService"/> over <see cref="IImageAnalysisService"/>: the vision client and model the tenant names (else its
/// default), behind the same budget gate and usage ledger as every other image analysis. A document read has no run, so the host names
/// the client and model to use when the tenant names none (<c>DefaultAgent:ChatClientName</c> and <c>DefaultAgent:ModelId</c>).
/// </summary>
public sealed class VisionOcrFallbackService(
    IImageAnalysisService analysis,
    string? defaultClientName = null,
    string? defaultModelId = null,
    ILogger<VisionOcrFallbackService>? logger = null) : IOcrFallbackService
{
    private const string Prompt =
        "Transcribe every readable character of this document image, in reading order, keeping line breaks and table rows. "
        + "Do not translate, summarize or comment. Put the transcription in \"text\"; use an empty string when nothing is readable.";

    private const string Schema = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""";

    /// <inheritdoc />
    public async Task<string?> ReadAsync(string tenantId, byte[] imageBytes, string contentType, CancellationToken cancellationToken = default)
    {
        if (contentType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif"))
        {
            return null;
        }

        // Without a scope nothing is held against a budget or written to the ledger, so a host path that has none gets one here.
        using var scope = ModelCallUsageScope.Current is null
            ? ModelCallUsageScope.Begin(new ModelCallAttribution(tenantId, ModuleName: "documents"))
            : null;
        var result = await analysis.AnalyzeManyAsync(
            new ImageAnalysisRequest(tenantId, [new AnalysisImage(imageBytes, contentType)], Prompt)
            {
                RunClientName = defaultClientName,
                RunModelId = defaultModelId,
                Output = ImageAnalysisOutput.Json,
                ResponseSchema = Schema
            },
            cancellationToken).ConfigureAwait(false);
        if (!result.IsOk || result.Json is null)
        {
            logger?.LogWarning(
                "The vision model did not read a poorly recognized document image: {Status} (provider {Provider}, model {Model}).",
                result.Status, result.Provider, result.ModelId);
            return null;
        }

        using var json = JsonDocument.Parse(result.Json);
        var text = json.RootElement.GetProperty("text").GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
