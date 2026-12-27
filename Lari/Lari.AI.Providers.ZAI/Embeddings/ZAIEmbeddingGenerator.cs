using Lari.AI.Core.Shared.Http;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.AI;
using System.Net;
using System.Net.Http.Json;
using Lari.AI.Core.Shared.Errors;
using System.Text.Json.Serialization;

namespace Lari.AI.Providers.ZAI.Embeddings;

/// <summary>
/// <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> implementation for Z.ai.
/// </summary>
public sealed class ZAIEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly HttpClient _httpClient;
    private readonly ZAIOptions _options;
    private readonly bool _ownsHttpClient;

    /// <summary>
    /// Creates a generator and configures its <see cref="HttpClient"/>: the base address from <see cref="ZAIOptions.BaseUrl"/> and
    /// the bearer key, each kept when the supplied client already has one. No request timeout is set here.
    /// </summary>
    /// <param name="options">The settings.</param>
    /// <param name="httpClient">The client to use. When <see langword="null"/> the generator creates and later disposes its own <see cref="HttpClient"/>, which never follows a redirect.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public ZAIEmbeddingGenerator(ZAIOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        // Without a supplied client, use the pooled handler that never follows a redirect, so the bearer key cannot be replayed to another host.
        _httpClient = httpClient ?? new HttpClient(Chat.ZAIChatClient.SharedHandler, disposeHandler: false);
        _ownsHttpClient = httpClient is null;

        if (_httpClient.BaseAddress is null)
        {
            _httpClient.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
        }

        if (_httpClient.DefaultRequestHeaders.Authorization is null)
        {
            _httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
    }

    /// <summary>Provider metadata: provider name <c>zai</c>, the configured base URL and the embedding model (<see cref="ZAIOptions.EmbeddingModel"/>, or <see cref="ZAIOptions.Model"/> when that is empty).</summary>
    public EmbeddingGeneratorMetadata Metadata => new(
        "zai",
        new Uri(_options.BaseUrl),
        EmbeddingModel);

    private string EmbeddingModel => string.IsNullOrWhiteSpace(_options.EmbeddingModel)
        ? _options.Model
        : _options.EmbeddingModel;

    /// <summary>
    /// Posts the inputs to <c>{BaseUrl}/embeddings</c> in one request. The model is <c>ModelId</c> of the options argument, else the
    /// configured embedding model (falling back to the chat model). A non-success status throws
    /// <see cref="LariException"/> (the message carries the status and at most 500 characters of the response text); an empty body throws <see cref="InvalidOperationException"/>. Usage
    /// reports prompt and total token counts.
    /// </summary>
    /// <param name="inputs">The texts to embed.</param>
    /// <param name="options">Optional per-call options; only <c>ModelId</c> is used.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The embeddings in the order of the inputs (by the index of each item of the response), each tagged with the model the service reported (or the requested one).</returns>
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> inputs,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? EmbeddingModel;
        var inputList = inputs.ToList();
        var request = new ZAIEmbeddingRequest(model, inputList);

        using var response = await _httpClient.PostAsJsonAsync("embeddings", request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var error = OutboundHttp.Redact(await response.Content.ReadAsStringAsync(cancellationToken), _options.ApiKey);
            // The body is bounded: it can reach logs, the UI and model context, and a proxy may answer with a large HTML page.
            const int maxErrorLength = 500;
            var detail = error.Length > maxErrorLength ? $"{error[..maxErrorLength]}... [truncated]" : error;
            var category = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => LariErrorCategory.Unauthorized,
                HttpStatusCode.PaymentRequired => LariErrorCategory.ProviderQuotaExceeded,
                HttpStatusCode.TooManyRequests => LariErrorCategory.RateLimited,
                HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => LariErrorCategory.InvalidRequest,
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => LariErrorCategory.ModelUnavailable,
                _ => LariErrorCategory.InternalError
            };
            throw new LariException(category, $"Z.ai embedding request failed with status {(int)response.StatusCode}: {detail}");
        }

        var result = await response.Content.ReadFromJsonAsync<ZAIEmbeddingResponse>(cancellationToken);
        if (result == null || result.Data == null)
        {
            throw new InvalidOperationException("Z.ai returned an empty embedding response.");
        }

        var embeddings = OrderByIndex(result.Data, inputList.Count).Select(d => new Embedding<float>(d.Embedding)
        {
            ModelId = result.Model ?? model
        }).ToList();

        return new GeneratedEmbeddings<Embedding<float>>(embeddings)
        {
            Usage = result.Usage is null ? null : new UsageDetails
            {
                InputTokenCount = result.Usage.PromptTokens,
                TotalTokenCount = result.Usage.TotalTokens
            }
        };
    }

    // The service may answer in any order: the vector of an input is the one whose index names it. A missing index (all zero) keeps
    // the order of the response; a wrong count or a repeated or out-of-range index is an error, not a silent shift of the vectors.
    private static IReadOnlyList<ZAIEmbeddingData> OrderByIndex(List<ZAIEmbeddingData> data, int expected)
    {
        if (data.Count != expected)
        {
            throw new LariException(
                LariErrorCategory.ProviderError,
                $"Z.ai returned {data.Count} embeddings for {expected} inputs.");
        }

        if (data.Count > 1 && data.All(d => d.Index == 0))
        {
            return data;
        }

        var ordered = new ZAIEmbeddingData?[expected];
        foreach (var item in data)
        {
            if (item.Index < 0 || item.Index >= expected || ordered[item.Index] is not null)
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    "Z.ai returned embeddings whose indexes do not match the inputs.");
            }

            ordered[item.Index] = item;
        }

        return ordered!;
    }

    /// <summary>Disposes the <see cref="HttpClient"/> only when this generator created it; a supplied client is left to its owner.</summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    /// <summary>Returns the metadata for <see cref="EmbeddingGeneratorMetadata"/> and the generator itself for any type it is an instance of; the service key is ignored and anything else yields <see langword="null"/>.</summary>
    /// <param name="serviceType">The type of service requested.</param>
    /// <param name="serviceKey">Ignored.</param>
    /// <returns>The service, or <see langword="null"/>.</returns>
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == typeof(EmbeddingGeneratorMetadata))
        {
            return Metadata;
        }

        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    private sealed record ZAIEmbeddingRequest(string Model, List<string> Input);
    private sealed record ZAIEmbeddingResponse(
        string Object,
        List<ZAIEmbeddingData> Data,
        string Model,
        ZAIEmbeddingUsage Usage);
    private sealed record ZAIEmbeddingData(string Object, float[] Embedding, int Index);

    // OpenAI-compatible usage uses snake_case keys ("prompt_tokens",
    // "total_tokens"); without explicit names the Web default camelCase policy
    // silently leaves them at 0.
    private sealed record ZAIEmbeddingUsage(
        [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
        [property: JsonPropertyName("total_tokens")] int TotalTokens);
}
