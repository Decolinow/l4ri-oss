using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Transport;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Pollinations.Embeddings;

/// <summary>
/// Embedding generator over the OpenAI-compatible Pollinations endpoint <c>POST v1/embeddings</c>. Sends one request per call, without retry,
/// and returns the vectors ordered by their reported index.
/// </summary>
public sealed class PollinationsEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly HttpClient _httpClient;
    private readonly PollinationsOptions _options;
    private readonly bool _ownsHttpClient;

    /// <summary>Creates the generator and configures the HTTP client with the base address and the optional bearer key.</summary>
    /// <param name="options">Endpoint, embedding model and timeout. Must not be <see langword="null"/>.</param>
    /// <param name="httpClient">Client to use. When <see langword="null"/> the instance creates its own client and disposes it in <see cref="Dispose"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public PollinationsEmbeddingGenerator(PollinationsOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? PollinationsTransport.CreateFallbackClient();
        PollinationsTransport.ConfigureHttpClient(_httpClient, options);
    }

    /// <summary>Provider name <c>pollinations</c>, the configured base URL and the default embedding model.</summary>
    public EmbeddingGeneratorMetadata Metadata => new(
        "pollinations",
        new Uri(_options.BaseUrl),
        _options.EmbedModel);

    /// <inheritdoc/>
    /// <remarks>
    /// An empty input list returns an empty result without a request. The model is <see cref="EmbeddingGenerationOptions.ModelId"/> when set,
    /// otherwise <see cref="PollinationsOptions.EmbedModel"/>. A non-success response throws <see cref="Exceptions.PollinationsException"/>;
    /// an empty or data-less body throws <see cref="InvalidDataException"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="inputs"/> is <see langword="null"/>.</exception>
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> inputs,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputList = inputs?.ToList() ?? throw new ArgumentNullException(nameof(inputs));
        if (inputList.Count == 0)
        {
            return new GeneratedEmbeddings<Embedding<float>>([]);
        }

        var model = options?.ModelId ?? _options.EmbedModel;
        var body = JsonSerializer.Serialize(new
        {
            model,
            input = inputList
        });
        using var timeout = PollinationsTransport.CreateTimeoutToken(cancellationToken, _options.TextTimeoutSeconds);
        using var response = await PollinationsTransport.SendWithRetryAsync(
            _httpClient,
            () => new HttpRequestMessage(HttpMethod.Post, "v1/embeddings")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            },
            _options,
            timeout.Token).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var exception = await PollinationsTransport.CreateExceptionAsync(response, "embedding", timeout.Token).ConfigureAwait(false);
            throw exception;
        }

        var result = await response.Content.ReadFromJsonAsync<EmbeddingResponse>(cancellationToken: timeout.Token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Pollinations returned an empty embedding response.");
        if (result.Data is null)
        {
            throw new InvalidDataException("Pollinations returned no embeddings.");
        }

        var embeddings = result.Data
            .OrderBy(item => item.Index)
            .Select(item => new Embedding<float>(item.Embedding)
            {
                ModelId = result.Model ?? model
            })
            .ToList();

        return new GeneratedEmbeddings<Embedding<float>>(embeddings)
        {
            Usage = result.Usage is null
                ? null
                : new UsageDetails
                {
                    InputTokenCount = result.Usage.PromptTokens,
                    TotalTokenCount = result.Usage.TotalTokens
                }
        };
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see cref="Metadata"/> for <see cref="EmbeddingGeneratorMetadata"/> and this instance when it is assignable to the requested type; the key is ignored.</remarks>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(EmbeddingGeneratorMetadata)
            ? Metadata
            : serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>Disposes the underlying <see cref="HttpClient"/> only when the generator created it.</summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private sealed record EmbeddingResponse(
        [property: JsonPropertyName("data")] IReadOnlyList<EmbeddingData>? Data,
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("usage")] EmbeddingUsage? Usage);

    private sealed record EmbeddingData(
        [property: JsonPropertyName("embedding")] float[] Embedding,
        [property: JsonPropertyName("index")] int Index);

    private sealed record EmbeddingUsage(
        [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
        [property: JsonPropertyName("total_tokens")] int TotalTokens);
}
