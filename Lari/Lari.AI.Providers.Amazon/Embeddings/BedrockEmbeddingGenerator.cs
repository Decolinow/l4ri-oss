using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Microsoft.Extensions.AI;
using System.Text;
using System.Text.Json;

namespace Lari.AI.Providers.Amazon.Embeddings;

/// <summary>Embedding generator over Bedrock <c>InvokeModel</c> (Titan-style request <c>{"inputText": ...}</c>), one call per input, a few at a time.</summary>
public sealed class BedrockEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly BedrockOptions _options;
    private readonly AmazonBedrockRuntimeClient _client;
    private readonly bool _ownsClient;

    /// <summary>
    /// Creates the generator. Without a client it builds a runtime client for <see cref="BedrockOptions.Region"/> with the same
    /// credential rules as <see cref="BedrockChatClient"/>: the explicit access key pair, else the shared profile, else a Bedrock API key
    /// (sent as a bearer token), else the default AWS credential chain; <see cref="BedrockOptions.EndpointOverride"/>, retries and timeout apply too.
    /// </summary>
    /// <param name="options">Region, embedding model and credentials.</param>
    /// <param name="client">Runtime client to use instead of a freshly built one.</param>
    public BedrockEmbeddingGenerator(BedrockOptions options, AmazonBedrockRuntimeClient? client = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _ownsClient = client is null;
        if (client != null)
        {
            _client = client;
        }
        else
        {
            var region = RegionEndpoint.GetBySystemName(options.Region);
            var config = BedrockChatClient.BuildClientConfig<AmazonBedrockRuntimeConfig>(options, region);
            _client = BedrockChatClient.ResolveCredentials(options) is { } credentials
                ? new AmazonBedrockRuntimeClient(credentials, config)
                : new AmazonBedrockRuntimeClient(config);
        }
    }

    /// <summary>Provider name <c>amazon-bedrock</c>, the regional <c>bedrock-runtime</c> endpoint and the default embedding model.</summary>
    public EmbeddingGeneratorMetadata Metadata => new(
        providerName: "amazon-bedrock",
        providerUri: new Uri($"https://bedrock-runtime.{_options.Region}.amazonaws.com"),
        defaultModelId: _options.EmbedModel);

    /// <inheritdoc/>
    /// <remarks>
    /// Invokes the model once per input, up to four calls at a time; the embeddings come back in the order of the inputs. The response must hold a non-empty <c>embedding</c> array or an <c>embeddings</c> array of arrays, otherwise <see cref="InvalidOperationException"/> is thrown.
    /// Usage is the <c>inputTextTokenCount</c> the service reports for an input, and an estimate (one token per four characters, at least 1) for an input whose response has none. SDK exceptions are not mapped.
    /// </remarks>
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        var model = options?.ModelId ?? _options.EmbedModel;

        // The model takes one text per call, so the inputs are sent a few at a time; the results keep the order of the inputs.
        var vectors = new float[inputs.Count][];
        var tokenCounts = new long[inputs.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, inputs.Count),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentCalls, CancellationToken = cancellationToken },
            async (index, token) =>
            {
                var input = inputs[index];
                var body = JsonSerializer.SerializeToUtf8Bytes(new { inputText = input });
                var invokeRequest = new InvokeModelRequest
                {
                    ModelId = model,
                    ContentType = "application/json",
                    Accept = "application/json",
                    Body = new MemoryStream(body)
                };

                var invokeResponse = await _client.InvokeModelAsync(invokeRequest, token);
                var (vector, reportedTokens) = ReadEmbedding(invokeResponse.Body);
                if (vector is null || vector.Length == 0)
                {
                    throw new InvalidOperationException("Bedrock returned a response without an embedding array.");
                }

                vectors[index] = vector;
                tokenCounts[index] = reportedTokens ?? EstimateTokenCount(input);
            });

        var embeddings = new List<Embedding<float>>(inputs.Count);
        foreach (var vector in vectors)
        {
            embeddings.Add(new Embedding<float>(vector) { ModelId = model });
        }

        var totalTokens = tokenCounts.Sum();
        return new GeneratedEmbeddings<Embedding<float>>(embeddings)
        {
            Usage = totalTokens > 0
                ? new UsageDetails { InputTokenCount = (int)Math.Min(totalTokens, int.MaxValue), TotalTokenCount = (int)Math.Min(totalTokens, int.MaxValue) }
                : null
        };
    }

    /// <summary>The most calls to the model in flight at once for one request.</summary>
    private const int MaxConcurrentCalls = 4;

    private static (float[]? Vector, long? InputTokens) ReadEmbedding(MemoryStream body)
    {
        if (body is null)
        {
            return (null, null);
        }

        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var json = reader.ReadToEnd();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        long? tokens = root.TryGetProperty("inputTextTokenCount", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out var reported) && reported > 0
            ? reported
            : null;

        if (root.TryGetProperty("embedding", out var embedding) && embedding.ValueKind == JsonValueKind.Array)
        {
            return (ReadFloatArray(embedding), tokens);
        }

        if (root.TryGetProperty("embeddings", out var embeddings) && embeddings.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in embeddings.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Array)
                {
                    return (ReadFloatArray(item), tokens);
                }
            }
        }

        return (null, tokens);
    }

    private static float[] ReadFloatArray(JsonElement array)
    {
        var values = new float[array.GetArrayLength()];
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            values[index++] = (float)item.GetDouble();
        }
        return values;
    }

    private static long EstimateTokenCount(string input)
        => Math.Max(1, input.Length / 4);

    /// <summary>Disposes the runtime client when this instance created it; a client passed to the constructor stays with its owner.</summary>
    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see cref="Metadata"/> for <see cref="EmbeddingGeneratorMetadata"/> and this instance for a type it is assignable to; the key is ignored.</remarks>
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(EmbeddingGeneratorMetadata)
            ? Metadata
            : serviceType.IsInstanceOfType(this) ? this : null;
}
