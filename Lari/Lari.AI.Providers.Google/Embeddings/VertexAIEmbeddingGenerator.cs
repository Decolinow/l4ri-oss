using Google.Api.Gax.Grpc;
using Google.Cloud.AIPlatform.V1;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using Struct = Google.Protobuf.WellKnownTypes.Struct;
using Value = Google.Protobuf.WellKnownTypes.Value;

namespace Lari.AI.Providers.Google.Embeddings;

/// <summary>
/// Embedding generator over the Vertex AI <c>Predict</c> API of a publisher model (<c>publishers/google/models/{model}</c>), one instance per input.
/// Uses application default credentials through the gRPC prediction client.
/// </summary>
public sealed class VertexAIEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly VertexAIOptions _options;
    private readonly PredictionServiceClient _client;

    /// <summary>Creates the generator. Without a client it builds a prediction client for <see cref="VertexAIOptions.ApiEndpoint"/>, or for <c>{Location}-aiplatform.googleapis.com</c>.</summary>
    /// <param name="options">Project, location and embedding model.</param>
    /// <param name="client">Prediction client to use instead of a freshly built one.</param>
    public VertexAIEmbeddingGenerator(VertexAIOptions options, PredictionServiceClient? client = null)
    {
        _options = options;
        _client = client ?? new PredictionServiceClientBuilder
        {
            Endpoint = options.ApiEndpoint ?? $"{options.Location}-aiplatform.googleapis.com"
        }.Build();
    }

    /// <summary>Provider name <c>vertex-ai</c>, the endpoint (<see cref="VertexAIOptions.ApiEndpoint"/> when set, otherwise the regional host derived from <see cref="VertexAIOptions.Location"/>) and the default embedding model.</summary>
    public EmbeddingGeneratorMetadata Metadata => new(
        providerName: "vertex-ai",
        providerUri: _options.ResolveProviderUri(),
        defaultModelId: _options.EmbedModel);

    /// <inheritdoc/>
    /// <remarks>
    /// Sends the inputs in <c>Predict</c> requests of at most 100 instances (one request for a smaller list), in order, and reads <c>embeddings.values</c> from each prediction. Throws <see cref="InvalidOperationException"/> when the number of
    /// predictions differs from the number of inputs or a prediction has no vector. Usage sums the <c>token_count</c> statistics when the service reports them. gRPC failures are not mapped and surface as <see cref="Grpc.Core.RpcException"/>.
    /// </remarks>
    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        var model = options?.ModelId ?? _options.EmbedModel;

        var endpoint = $"projects/{_options.ProjectId}/locations/{_options.Location}/publishers/google/models/{model}";
        var embeddings = new List<Embedding<float>>(inputs.Count);
        var totalTokens = 0L;

        // A request holds at most MaxInstancesPerRequest inputs, so a larger list is sent in several requests, in order.
        for (var offset = 0; offset < inputs.Count; offset += MaxInstancesPerRequest)
        {
            var count = Math.Min(MaxInstancesPerRequest, inputs.Count - offset);
            var request = new PredictRequest { Endpoint = endpoint };
            for (var index = offset; index < offset + count; index++)
            {
                var instance = new Struct();
                instance.Fields["content"] = Value.ForString(inputs[index]);
                request.Instances.Add(Value.ForStruct(instance));
            }

            var response = await _client.PredictAsync(
                request,
                CallSettings.FromCancellationToken(cancellationToken));

            if (response.Predictions.Count != count)
            {
                throw new InvalidOperationException(
                    $"Vertex AI returned {response.Predictions.Count} predictions for {count} inputs.");
            }

            foreach (var prediction in response.Predictions)
            {
                var vector = ReadEmbeddingValues(prediction)
                    ?? throw new InvalidOperationException("Vertex AI returned a prediction without an embeddings.values array.");
                embeddings.Add(new Embedding<float>(vector) { ModelId = model });
                totalTokens += ReadTokenCount(prediction);
            }
        }

        return new GeneratedEmbeddings<Embedding<float>>(embeddings)
        {
            Usage = totalTokens > 0
                ? new UsageDetails { InputTokenCount = (int)totalTokens, TotalTokenCount = (int)totalTokens }
                : null
        };
    }

    /// <summary>The most inputs sent in one <c>Predict</c> request.</summary>
    private const int MaxInstancesPerRequest = 100;

    private static float[]? ReadEmbeddingValues(Value prediction)
    {
        foreach (var containerName in new[] { "embeddings", "embedding" })
        {
            if (prediction.StructValue is { } predictionStruct
                && predictionStruct.Fields.TryGetValue(containerName, out var container)
                && container.StructValue is { } containerStruct
                && containerStruct.Fields.TryGetValue("values", out var values)
                && values.KindCase == Value.KindOneofCase.ListValue)
            {
                var list = values.ListValue!;
                var vector = new float[list.Values.Count];
                for (var i = 0; i < list.Values.Count; i++)
                {
                    vector[i] = (float)list.Values[i].NumberValue;
                }
                return vector;
            }
        }

        return null;
    }

    private static long ReadTokenCount(Value prediction)
    {
        if (prediction.StructValue is { } predictionStruct
            && predictionStruct.Fields.TryGetValue("embeddings", out var embeddings)
            && embeddings.StructValue is { } embeddingsStruct
            && embeddingsStruct.Fields.TryGetValue("statistics", out var statistics)
            && statistics.StructValue is { } statisticsStruct
            && statisticsStruct.Fields.TryGetValue("token_count", out var tokenCount)
            && tokenCount.KindCase == Value.KindOneofCase.NumberValue)
        {
            return (long)tokenCount.NumberValue;
        }

        return 0;
    }

    /// <summary>Does nothing: the gRPC client is not owned or released by this instance.</summary>
    public void Dispose() { }

    /// <inheritdoc/>
    /// <remarks>Returns <see cref="Metadata"/> for <see cref="EmbeddingGeneratorMetadata"/> and this instance for a type it is assignable to; the key is ignored.</remarks>
    public object? GetService(System.Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(EmbeddingGeneratorMetadata)
            ? Metadata
            : serviceType.IsInstanceOfType(this) ? this : null;
}
