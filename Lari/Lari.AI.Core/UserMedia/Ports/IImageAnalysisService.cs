namespace Lari.AI.Core.UserMedia.Ports;

/// <summary>Why an image analysis did or did not produce an answer.</summary>
public enum ImageAnalysisStatus
{
    /// <summary>The vision model answered.</summary>
    Ok,

    /// <summary>The question is longer than <see cref="IImageAnalysisService.MaxQuestionCharacters"/>.</summary>
    InvalidQuestion,

    /// <summary>No chat client is available for the analysis.</summary>
    ProviderUnavailable,

    /// <summary>The model that would analyze the image could not be resolved.</summary>
    ModelUnresolved,

    /// <summary>The model does not declare image input.</summary>
    ModelUnsupported,

    /// <summary>The provider call failed; no other provider was tried.</summary>
    Failed,

    /// <summary>The provider answered with no text.</summary>
    Empty,

    /// <summary>A JSON answer was asked for and the model did not return valid JSON, or JSON that does not match the schema or rubric, even after one repair attempt.</summary>
    InvalidJson,

    /// <summary>The response schema is not a JSON schema object the service can validate with, or the rubric is empty or has a duplicate criterion.</summary>
    InvalidSchema,

    /// <summary>The request has no image, too many images or an image without bytes.</summary>
    InvalidImages,

    /// <summary>A budget that applies to the caller is used up, so the vision model was not called.</summary>
    BudgetBlocked
}

/// <summary>How the answer of a vision call comes back.</summary>
public enum ImageAnalysisOutput
{
    /// <summary>Free text.</summary>
    Text = 0,

    /// <summary>One JSON value, validated and returned in <see cref="ImageAnalysisResult.Json"/>.</summary>
    Json = 1
}

/// <summary>One image of a multi-image vision call.</summary>
/// <param name="Data">The image bytes.</param>
/// <param name="ContentType">The media type of the bytes.</param>
/// <param name="Label">A short label the model sees (<c>reference</c>, <c>candidate</c>), or <c>null</c> for none.</param>
public sealed record AnalysisImage(ReadOnlyMemory<byte> Data, string ContentType, string? Label = null);

/// <summary>One criterion of a rubric: the model scores the images against it from 0 (not met) to 1 (fully met).</summary>
/// <param name="Id">A short stable id (lower case letters, digits and <c>_</c>).</param>
/// <param name="Description">What is judged.</param>
public sealed record ImageRubricCriterion(string Id, string Description);

/// <summary>A vision call over one or more labelled images.</summary>
/// <param name="TenantId">The tenant; its image settings can name the vision client and model.</param>
/// <param name="Images">The images, in the order the model is told about them (Image 1, Image 2, ...).</param>
/// <param name="Prompt">What to do with them; <c>null</c> asks for a general description.</param>
public sealed record ImageAnalysisRequest(string TenantId, IReadOnlyList<AnalysisImage> Images, string? Prompt)
{
    /// <summary>The chat client of the run, used when the tenant names no vision client.</summary>
    public string? RunClientName { get; init; }

    /// <summary>The model of the run, used when the tenant names no vision model.</summary>
    public string? RunModelId { get; init; }

    /// <summary>Text or JSON. JSON is validated, with one repair attempt.</summary>
    public ImageAnalysisOutput Output { get; init; }

    /// <summary>A JSON schema (as JSON text) the JSON answer must match; only used with <see cref="ImageAnalysisOutput.Json"/>. Ignored when <see cref="Rubric"/> is set.</summary>
    public string? ResponseSchema { get; init; }

    /// <summary>A rubric: the answer is JSON with one score from 0 to 1 and one reason per criterion. Implies JSON output.</summary>
    public IReadOnlyList<ImageRubricCriterion>? Rubric { get; init; }
}

/// <summary>The outcome of one image analysis.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Analysis">The model's text when <paramref name="Status"/> is <see cref="ImageAnalysisStatus.Ok"/>.</param>
/// <param name="Provider">The provider that answered.</param>
/// <param name="ModelId">The model that answered.</param>
/// <param name="EstimatedCostUsd">The estimated cost in US dollars when the price is known.</param>
/// <param name="Usage">The tokens the vision call used, when the provider reported them. Callers record it against the run.</param>
/// <param name="DurationMs">How long the vision call took, in milliseconds.</param>
/// <param name="Json">The validated JSON text of a JSON answer; <c>null</c> for a text answer.</param>
/// <param name="ImageCount">How many images the call carried.</param>
/// <param name="Truncated">Whether the provider cut the answer off at its output limit, even after one retry without the operator cap, so the text ends early. <see cref="Analysis"/> then ends with a visible marker line.</param>
public sealed record ImageAnalysisResult(
    ImageAnalysisStatus Status,
    string? Analysis = null,
    string? Provider = null,
    string? ModelId = null,
    decimal? EstimatedCostUsd = null,
    Lari.AI.Core.Billing.Domain.TokenUsage? Usage = null,
    long? DurationMs = null,
    string? Json = null,
    int ImageCount = 1,
    bool Truncated = false)
{
    /// <summary>Whether the analysis succeeded.</summary>
    public bool IsOk => Status == ImageAnalysisStatus.Ok;
}

/// <summary>
/// Sends one image to a vision-capable chat model and returns its text. It is the single path used by the <c>analyze_image</c> tool and by
/// the automatic description of attached images, so both apply the same model-capability check, prompt, tenant setting and cost estimate.
/// The caller has already checked who may read the bytes.
/// </summary>
public interface IImageAnalysisService
{
    /// <summary>Longest question accepted.</summary>
    const int MaxQuestionCharacters = 800;

    /// <summary>Longest prompt accepted by <see cref="AnalyzeManyAsync"/>.</summary>
    const int MaxPromptCharacters = 2000;

    /// <summary>Longest response schema accepted by <see cref="AnalyzeManyAsync"/>, in characters.</summary>
    const int MaxSchemaCharacters = 6000;

    /// <summary>Analyzes an image.</summary>
    /// <param name="tenantId">The tenant; its image settings can name the vision client and model.</param>
    /// <param name="image">The image bytes.</param>
    /// <param name="contentType">The media type of the bytes.</param>
    /// <param name="question">What to look for; <c>null</c> asks for a general description.</param>
    /// <param name="runClientName">The chat client of the run, used when the tenant names no vision client.</param>
    /// <param name="runModelId">The model of the run, used when the tenant names no vision model.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<ImageAnalysisResult> AnalyzeAsync(
        string tenantId,
        ReadOnlyMemory<byte> image,
        string contentType,
        string? question,
        string? runClientName,
        string? runModelId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends one or more labelled images and a prompt in ONE vision call, for comparison, identity consistency, ranking or rubric scoring,
    /// and optionally returns validated JSON. The default does not support it, so a host with its own implementation of this interface
    /// keeps working and answers <see cref="ImageAnalysisStatus.Failed"/> until it implements it.
    /// </summary>
    Task<ImageAnalysisResult> AnalyzeManyAsync(ImageAnalysisRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(new ImageAnalysisResult(ImageAnalysisStatus.Failed));
}
