using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;
using Lari.AI.Providers.GoogleGemini.Media;
using Lari.AI.Providers.GoogleGemini.Wire;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.GoogleGemini.Embeddings;

/// <summary>
/// The task a caller embeds for, in the words of the Gemini API. Document ingestion and search set it through
/// <see cref="Lari.AI.Core.Retrieval.Domain.EmbeddingTask"/> (the same key and values); another caller that knows whether it embeds
/// documents or search queries passes it in <see cref="EmbeddingGenerationOptions.AdditionalProperties"/> under
/// <see cref="OptionKey"/>; without it the service picks its general default.
/// </summary>
public static class GeminiEmbeddingTask
{
    /// <summary>Key in <see cref="EmbeddingGenerationOptions.AdditionalProperties"/> that carries the embedding task: <c>lari.embedding.task</c>.</summary>
    public const string OptionKey = Lari.AI.Core.Retrieval.Domain.EmbeddingTask.OptionKey;
    /// <summary>Task value for embedding documents to be searched: <c>retrieval_document</c>.</summary>
    public const string RetrievalDocument = Lari.AI.Core.Retrieval.Domain.EmbeddingTask.Document;
    /// <summary>Task value for embedding a search query: <c>retrieval_query</c>.</summary>
    public const string RetrievalQuery = Lari.AI.Core.Retrieval.Domain.EmbeddingTask.Query;
}

/// <summary>
/// Embedding generator for the Gemini API over <c>models/{model}:embedContent</c> (one input) and
/// <c>:batchEmbedContents</c> (several, at most <see cref="MaxBatchSize"/> per call). <c>gemini-embedding-001</c> takes a
/// <c>taskType</c>; <c>gemini-embedding-2</c> does not and expects the task as a text prefix, which this class writes.
/// </summary>
public sealed class GeminiEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>Largest number of inputs of one <c>batchEmbedContents</c> call (the documented limit, unverified live).</summary>
    public const int MaxBatchSize = 100;

    /// <summary>The full output size of the embedding models; a smaller <c>outputDimensionality</c> is not normalized by <c>gemini-embedding-001</c>.</summary>
    private const int FullDimensions = 3072;

    private readonly GeminiOptions _options;
    private readonly GeminiRequestSender _sender;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    /// <summary>Creates the generator over the given options.</summary>
    /// <param name="options">Resolved options; the API key and a valid embedding model id are required.</param>
    /// <param name="httpClient">HTTP client to use. When <see langword="null"/> the instance creates its own client (redirects disabled, no client timeout) and disposes it in <see cref="Dispose"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The API key is empty or the embedding model id contains characters other than letters, digits, dot, underscore and hyphen.</exception>
    public GeminiEmbeddingGenerator(GeminiOptions options, HttpClient? httpClient = null)
        : this(options, httpClient, ownsClient: httpClient is null)
    {
    }

    internal GeminiEmbeddingGenerator(GeminiOptions options, HttpClient? httpClient, bool ownsClient)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Gemini API key is required.", nameof(options));
        }

        if (!GeminiRules.IsModelId(options.EmbeddingModel))
        {
            throw new ArgumentException("The Gemini embedding model must be letters, digits, dot, underscore and hyphen.", nameof(options));
        }

        _options = options;
        _ownsClient = ownsClient;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        _sender = new GeminiRequestSender(options, _http);
    }

    /// <summary>Provider <c>google-gemini</c>, the base URL, the embedding model and the configured output dimensions (<see langword="null"/> for the model default).</summary>
    public EmbeddingGeneratorMetadata Metadata => new(
        GeminiOptions.ChatModuleName, new Uri(_options.BaseUrl), _options.EmbeddingModel, _options.EmbeddingDimensions);

    /// <inheritdoc/>
    /// <remarks>
    /// One input uses <c>embedContent</c>, several use <c>batchEmbedContents</c> in chunks of <see cref="MaxBatchSize"/>. The model is
    /// <see cref="EmbeddingGenerationOptions.ModelId"/> or <see cref="GeminiOptions.EmbeddingModel"/>; dimensions come from the options or
    /// <see cref="GeminiOptions.EmbeddingDimensions"/> and must be 128 to 3072 (otherwise <see cref="LariException"/> invalid request). Each call is
    /// bounded by <see cref="GeminiOptions.ChatTimeoutSeconds"/>. Usage is reported only when the service returns <c>promptTokenCount</c>; a batch whose
    /// answer has a different number of vectors than inputs fails as an invalid response. Service failures are thrown as <see cref="LariException"/>.
    /// </remarks>
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var inputs = values.ToList();
        var model = GeminiChatRequestBuilder.ResolveModel(options?.ModelId, _options.EmbeddingModel);
        var dimensions = options?.Dimensions ?? _options.EmbeddingDimensions;
        if (dimensions is < 128 or > FullDimensions)
        {
            throw new LariException(LariErrorCategory.InvalidRequest, "Gemini embedding dimensions must be between 128 and 3072.");
        }

        var task = ReadTask(options);
        var embeddings = new List<Embedding<float>>(inputs.Count);
        long? promptTokens = null;
        try
        {
            if (inputs.Count == 1)
            {
                var response = await SendAsync($"/v1beta/models/{model}:embedContent", Single(model, inputs[0], dimensions, task), cancellationToken).ConfigureAwait(false);
                using var document = GeminiJson.Parse(response.Body);
                embeddings.Add(ReadVector(GeminiJson.Prop(document.RootElement, "embedding"), model, dimensions));
                if (GeminiJson.Prop(document.RootElement, "usageMetadata") is { } usage
                    && GeminiJson.Long(usage, "promptTokenCount") is { } count)
                {
                    promptTokens = count;
                }
            }
            else
            {
                foreach (var batch in inputs.Chunk(MaxBatchSize))
                {
                    var response = await SendAsync(
                        $"/v1beta/models/{model}:batchEmbedContents", Batch(model, batch, dimensions, task), cancellationToken).ConfigureAwait(false);
                    using var document = GeminiJson.Parse(response.Body);
                    var items = GeminiJson.Items(document.RootElement, "embeddings").ToList();
                    if (items.Count != batch.Length)
                    {
                        throw new GeminiException(
                            GeminiErrorCategory.InvalidResponse,
                            $"Gemini returned {items.Count} embeddings for {batch.Length} inputs.");
                    }

                    embeddings.AddRange(items.Select(item => ReadVector(item, model, dimensions)));
                    // The batch answer is not documented to carry usage; it is read when present and summed over the batches.
                    if (GeminiJson.Prop(document.RootElement, "usageMetadata") is { } batchUsage
                        && GeminiJson.Long(batchUsage, "promptTokenCount") is { } batchTokens)
                    {
                        promptTokens = (promptTokens ?? 0) + batchTokens;
                    }
                }
            }
        }
        catch (GeminiException error)
        {
            throw GeminiChatErrors.ToLari(error);
        }

        return new GeneratedEmbeddings<Embedding<float>>(embeddings)
        {
            Usage = promptTokens is { } tokens
                ? new UsageDetails { InputTokenCount = tokens, TotalTokenCount = tokens }
                : null
        };
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see cref="EmbeddingGeneratorMetadata"/> and, when no service key is given, this instance for a type it is assignable to.</remarks>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(EmbeddingGeneratorMetadata)
            ? Metadata
            : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>Disposes the HTTP client only when this instance created it.</summary>
    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }

    private Task<GeminiHttpResponse> SendAsync(string path, byte[] body, CancellationToken cancellationToken)
        => _sender.SendAsync(
            () => _sender.Create(HttpMethod.Post, path, body), _options.ChatTimeoutSeconds, _options.MaxResponseBytes, cancellationToken);

    private static string? ReadTask(EmbeddingGenerationOptions? options)
    {
        if (options?.AdditionalProperties is not { } properties || !properties.TryGetValue(GeminiEmbeddingTask.OptionKey, out var value))
        {
            return null;
        }

        return value?.ToString()?.Trim().ToLowerInvariant() switch
        {
            "retrieval_query" => "RETRIEVAL_QUERY",
            "retrieval_document" => "RETRIEVAL_DOCUMENT",
            _ => null
        };
    }

    private static bool TakesTaskType(string model) => !model.StartsWith("gemini-embedding-2", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, object?> Item(string model, string text, int? dimensions, string? task)
    {
        var item = new Dictionary<string, object?> { ["model"] = "models/" + model };
        if (!TakesTaskType(model))
        {
            // gemini-embedding-2 has no taskType: the task is part of the text.
            text = task switch
            {
                "RETRIEVAL_QUERY" => "task: search result | query: " + text,
                "RETRIEVAL_DOCUMENT" => "title: none | text: " + text,
                _ => text
            };
        }
        else if (task is not null)
        {
            item["taskType"] = task;
        }

        item["content"] = new Dictionary<string, object?> { ["parts"] = new[] { new Dictionary<string, object?> { ["text"] = text } } };
        if (dimensions is { } size)
        {
            item["outputDimensionality"] = size;
        }

        return item;
    }

    private static byte[] Single(string model, string text, int? dimensions, string? task)
        => JsonSerializer.SerializeToUtf8Bytes(Item(model, text, dimensions, task));

    private static byte[] Batch(string model, IEnumerable<string> texts, int? dimensions, string? task)
        => JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["requests"] = texts.Select(text => Item(model, text, dimensions, task)).ToList()
        });

    private static Embedding<float> ReadVector(JsonElement? holder, string model, int? dimensions)
    {
        if (holder is not { } element || GeminiJson.Prop(element, "values") is not { ValueKind: JsonValueKind.Array } array)
        {
            throw new GeminiException(GeminiErrorCategory.InvalidResponse, "Gemini returned an embedding without values.");
        }

        var vector = new float[array.GetArrayLength()];
        var index = 0;
        foreach (var number in array.EnumerateArray())
        {
            vector[index++] = number.ValueKind == JsonValueKind.Number ? (float)number.GetDouble() : 0f;
        }

        // gemini-embedding-001 returns an unnormalized vector when it is cut to fewer than 3072 dimensions.
        if (TakesTaskType(model) && vector.Length < FullDimensions && dimensions is not null)
        {
            Normalize(vector);
        }

        return new Embedding<float>(vector) { ModelId = model };
    }

    private static void Normalize(float[] vector)
    {
        double sum = 0;
        foreach (var value in vector)
        {
            sum += (double)value * value;
        }

        var norm = Math.Sqrt(sum);
        if (norm <= 0)
        {
            return;
        }

        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = (float)(vector[i] / norm);
        }
    }
}
