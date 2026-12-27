using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Google.Api.Gax.Grpc;
using Google.Cloud.AIPlatform.V1;
using Google.Protobuf;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Embeddings;
using Lari.AI.Providers.Google.Configuration;
using Lari.AI.Providers.Google.Embeddings;
using Moq;
using System.Net;
using System.Text;
using Xunit;
using ListValue = Google.Protobuf.WellKnownTypes.ListValue;
using Struct = Google.Protobuf.WellKnownTypes.Struct;
using Value = Google.Protobuf.WellKnownTypes.Value;

namespace Lari.AI.Integration.Tests.Providers;

/// <summary>
/// Regression tests: the Vertex AI and Bedrock
/// embedding generators were non-functional stubs returning empty results, which
/// made RAG ingest/search crash or silently produce zero vectors whenever those
/// providers were selected. Each test pins real request/response behavior
/// through injected fake clients (no network).
/// </summary>
public class ProviderEmbeddingGeneratorsTests
{
    // ---- Vertex AI ----

    [Fact]
    public async Task VertexAIEmbeddingGenerator_GenerateAsync_PredictsAndParsesEmbeddings()
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.PredictAsync(It.IsAny<PredictRequest>(), It.IsAny<CallSettings>()))
            .ReturnsAsync(new PredictResponse
            {
                Predictions =
                {
                    EmbeddingsPrediction([0.1f, 0.2f, 0.3f], tokenCount: 7),
                    EmbeddingsPrediction([0.4f, 0.5f], tokenCount: 5)
                }
            });

        var generator = new VertexAIEmbeddingGenerator(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "europe-west4",
            EmbedModel = "text-embedding-004"
        }, client.Object);

        var result = await generator.GenerateAsync(
            new[] { "hello world", "second" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.Equal(new float[] { 0.1f, 0.2f, 0.3f }, result[0].Vector.ToArray());
        Assert.Equal(new float[] { 0.4f, 0.5f }, result[1].Vector.ToArray());
        Assert.Equal("text-embedding-004", result[0].ModelId);
        Assert.Equal("text-embedding-004", result[1].ModelId);
        Assert.Equal(12, result.Usage?.TotalTokenCount);
        Assert.Equal(12, result.Usage?.InputTokenCount);
    }

    [Fact]
    public async Task VertexAIEmbeddingGenerator_GenerateAsync_BuildsPredictRequestWithInstances()
    {
        PredictRequest? captured = null;
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.PredictAsync(It.IsAny<PredictRequest>(), It.IsAny<CallSettings>()))
            .ReturnsAsync((PredictRequest request, CallSettings callSettings) =>
            {
                captured = request;
                return new PredictResponse
                {
                    Predictions =
                    {
                        EmbeddingsPrediction([1.0f]),
                        EmbeddingsPrediction([2.0f])
                    }
                };
            });

        var generator = new VertexAIEmbeddingGenerator(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            EmbedModel = "text-embedding-004"
        }, client.Object);

        var result = await generator.GenerateAsync(
            new[] { "alpha", "beta" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(captured);
        Assert.Equal(
            "projects/project-1/locations/us-central1/publishers/google/models/text-embedding-004",
            captured!.Endpoint);
        Assert.Equal(2, captured.Instances.Count);
        Assert.Equal("alpha", captured.Instances[0].StructValue!.Fields["content"].StringValue);
        Assert.Equal("beta", captured.Instances[1].StructValue!.Fields["content"].StringValue);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task VertexAIEmbeddingGenerator_GenerateAsync_SplitsALargeInputIntoBatchesAndKeepsTheOrder()
    {
        var sizes = new List<int>();
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.PredictAsync(It.IsAny<PredictRequest>(), It.IsAny<CallSettings>()))
            .ReturnsAsync((PredictRequest request, CallSettings callSettings) =>
            {
                lock (sizes)
                {
                    sizes.Add(request.Instances.Count);
                }

                var response = new PredictResponse();
                foreach (var instance in request.Instances)
                {
                    // The vector carries the input number, so the order of the result can be checked.
                    response.Predictions.Add(EmbeddingsPrediction([float.Parse(instance.StructValue!.Fields["content"].StringValue)]));
                }

                return response;
            });
        var generator = new VertexAIEmbeddingGenerator(new VertexAIOptions
        {
            ProjectId = "project-1",
            Location = "us-central1",
            EmbedModel = "text-embedding-004"
        }, client.Object);

        var result = await generator.GenerateAsync(
            Enumerable.Range(0, 250).Select(i => i.ToString()).ToList(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([100, 100, 50], sizes);
        Assert.Equal(Enumerable.Range(0, 250).Select(i => (float)i), result.Select(e => e.Vector.Span[0]));
    }

    [Fact]
    public async Task VertexAIEmbeddingGenerator_GenerateAsync_LegacyEmbeddingContainer_IsParsed()
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.PredictAsync(It.IsAny<PredictRequest>(), It.IsAny<CallSettings>()))
            .ReturnsAsync(new PredictResponse
            {
                Predictions = { EmbeddingPrediction([9.0f]) }
            });

        var generator = new VertexAIEmbeddingGenerator(new VertexAIOptions
        {
            ProjectId = "p",
            Location = "us-central1",
            EmbedModel = "text-embedding-004"
        }, client.Object);

        var result = await generator.GenerateAsync(
            new[] { "legacy" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(result);
        Assert.Equal(new float[] { 9.0f }, result[0].Vector.ToArray());
    }

    [Fact]
    public async Task VertexAIEmbeddingGenerator_GenerateAsync_EmptyPredictions_Throws()
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.PredictAsync(It.IsAny<PredictRequest>(), It.IsAny<CallSettings>()))
            .ReturnsAsync(new PredictResponse());

        var generator = new VertexAIEmbeddingGenerator(new VertexAIOptions
        {
            ProjectId = "p",
            Location = "us-central1",
            EmbedModel = "text-embedding-004"
        }, client.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateAsync(new[] { "x" }, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task VertexAIEmbeddingGenerator_GenerateAsync_MissingValuesArray_Throws()
    {
        var client = new Mock<PredictionServiceClient>();
        client
            .Setup(c => c.PredictAsync(It.IsAny<PredictRequest>(), It.IsAny<CallSettings>()))
            .ReturnsAsync(new PredictResponse
            {
                Predictions =
                {
                    JsonParser.Default.Parse<Value>("{\"embeddings\":{\"statistics\":{}}}")
                }
            });

        var generator = new VertexAIEmbeddingGenerator(new VertexAIOptions
        {
            ProjectId = "p",
            Location = "us-central1",
            EmbedModel = "text-embedding-004"
        }, client.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateAsync(new[] { "x" }, cancellationToken: TestContext.Current.CancellationToken));
    }

    // ---- Amazon Bedrock ----

    [Fact]
    public async Task BedrockEmbeddingGenerator_GenerateAsync_InvokesPerInputAndParsesEmbeddings()
    {
        var client = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        client
            .Setup(c => c.InvokeModelAsync(It.IsAny<InvokeModelRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InvokeModelRequest request, CancellationToken cancellationToken) =>
            {
                // The calls run in parallel, so the reply depends on the input, not on the call order.
                using var reader = new StreamReader(request.Body);
                var reply = reader.ReadToEnd().Contains("hello", StringComparison.Ordinal)
                    ? "{\"embedding\":[0.1,0.2,0.3]}"
                    : "{\"embedding\":[0.4,0.5]}";
                return new InvokeModelResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    Body = new MemoryStream(Encoding.UTF8.GetBytes(reply))
                };
            });

        var generator = new BedrockEmbeddingGenerator(new BedrockOptions
        {
            Region = "us-east-1",
            EmbedModel = "amazon.titan-embed-text-v1"
        }, client.Object);

        var result = await generator.GenerateAsync(
            new[] { "hello", "world" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.Equal(new float[] { 0.1f, 0.2f, 0.3f }, result[0].Vector.ToArray());
        Assert.Equal(new float[] { 0.4f, 0.5f }, result[1].Vector.ToArray());
        Assert.Equal("amazon.titan-embed-text-v1", result[0].ModelId);
        Assert.NotNull(result.Usage);
        Assert.True(result.Usage!.TotalTokenCount > 0);
    }

    [Fact]
    public async Task BedrockEmbeddingGenerator_GenerateAsync_SendsInputTextInBody()
    {
        var sentBodies = new List<string>();
        var client = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        client
            .Setup(c => c.InvokeModelAsync(It.IsAny<InvokeModelRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InvokeModelRequest request, CancellationToken cancellationToken) =>
            {
                using var reader = new StreamReader(request.Body);
                sentBodies.Add(reader.ReadToEnd());
                return new InvokeModelResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"embedding\":[1.0]}"))
                };
            });

        var generator = new BedrockEmbeddingGenerator(new BedrockOptions
        {
            Region = "us-east-1",
            EmbedModel = "amazon.titan-embed-text-v1"
        }, client.Object);

        await generator.GenerateAsync(
            new[] { "the quick brown fox" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(sentBodies);
        Assert.Contains("\"inputText\"", sentBodies[0]);
        Assert.Contains("the quick brown fox", sentBodies[0]);
    }

    [Fact]
    public async Task BedrockEmbeddingGenerator_GenerateAsync_MissingEmbeddingArray_Throws()
    {
        var client = new Mock<AmazonBedrockRuntimeClient>(RegionEndpoint.USEast1);
        client
            .Setup(c => c.InvokeModelAsync(It.IsAny<InvokeModelRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvokeModelResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"error\":\"boom\"}"))
            });

        var generator = new BedrockEmbeddingGenerator(new BedrockOptions
        {
            Region = "us-east-1",
            EmbedModel = "amazon.titan-embed-text-v1"
        }, client.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            generator.GenerateAsync(new[] { "x" }, cancellationToken: TestContext.Current.CancellationToken));
    }

    private static Value EmbeddingsPrediction(float[] vector, long tokenCount = 0)
    {
        var statistics = new Struct();
        statistics.Fields["token_count"] = Value.ForNumber(tokenCount);

        var embeddings = new Struct();
        embeddings.Fields["values"] = FloatList(vector);
        embeddings.Fields["statistics"] = Value.ForStruct(statistics);

        var prediction = new Struct();
        prediction.Fields["embeddings"] = Value.ForStruct(embeddings);
        return Value.ForStruct(prediction);
    }

    private static Value EmbeddingPrediction(float[] vector)
    {
        var embedding = new Struct();
        embedding.Fields["values"] = FloatList(vector);

        var prediction = new Struct();
        prediction.Fields["embedding"] = Value.ForStruct(embedding);
        return Value.ForStruct(prediction);
    }

    private static Value FloatList(float[] vector)
    {
        var values = new ListValue();
        foreach (var value in vector)
        {
            values.Values.Add(Value.ForNumber(value));
        }

        var wrapper = new Value();
        wrapper.ListValue = values;
        return wrapper;
    }
}
