// The tests run against in-memory fake handlers that never block, so a cancellation token adds nothing.
#pragma warning disable xUnit1051
using System.Net;
using System.Text.Json;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Embeddings;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Lari.AI.Providers.GoogleGemini.Tests.GeminiChatTestSupport;

namespace Lari.AI.Providers.GoogleGemini.Tests;

public sealed class GeminiEmbeddingTests
{
    private static GeminiEmbeddingGenerator Generator(FakeHttpMessageHandler handler, Action<GeminiOptions>? configure = null)
        => new(GeminiTestSupport.Options(options =>
        {
            // These tests describe gemini-embedding-001 (task type, normalization); the module default is gemini-embedding-2.
            options.EmbeddingModel = "gemini-embedding-001";
            configure?.Invoke(options);
        }), new HttpClient(handler));

    private static string Vectors(int count, int size = 3)
        => "{\"embeddings\":[" + string.Join(",", Enumerable.Range(0, count).Select(i => "{\"values\":[" + string.Join(",", Enumerable.Repeat(i + 1, size)) + "]}")) + "]}";

    [Fact]
    public async Task OneInputUsesEmbedContentWithTheKeyInTheHeaderAndReadsUsage()
    {
        var handler = GeminiTestSupport.Script(_ => Json("{\"embedding\":{\"values\":[0.1,0.2,0.3]},\"usageMetadata\":{\"promptTokenCount\":4}}"));

        var result = await Generator(handler).GenerateAsync(["hello"]);

        var request = Request(handler);
        Assert.Equal("/v1beta/models/gemini-embedding-001:embedContent", request.Uri!.AbsolutePath);
        Assert.Equal(GeminiTestSupport.ApiKey, request.Header("x-goog-api-key"));
        Assert.Empty(request.Uri.Query);
        var body = Body(handler);
        Assert.Equal("models/gemini-embedding-001", body.GetProperty("model").GetString());
        Assert.Equal("hello", body.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.False(body.TryGetProperty("taskType", out _));
        Assert.Equal(3, result[0].Vector.Length);
        Assert.Equal("gemini-embedding-001", result[0].ModelId);
        Assert.Equal(4, result.Usage!.InputTokenCount);
    }

    [Fact]
    public async Task ManyInputsAreSplitIntoBatchesOfAtMost100AndKeepTheirOrder()
    {
        var handler = GeminiTestSupport.Script(
            _ => Json(Vectors(100)), _ => Json(Vectors(100)), _ => Json(Vectors(50)));
        var inputs = Enumerable.Range(0, 250).Select(i => "text " + i).ToList();

        var result = await Generator(handler).GenerateAsync(inputs);

        Assert.Equal(250, result.Count);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(Enumerable.Range(0, 3), i => Assert.EndsWith(":batchEmbedContents", Request(handler, i).Uri!.AbsolutePath));
        Assert.Equal([100, 100, 50], Enumerable.Range(0, 3).Select(i => Body(handler, i).GetProperty("requests").GetArrayLength()));
        Assert.Equal("text 100", Body(handler, 1).GetProperty("requests")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(100f, result[199].Vector.Span[0]);
    }

    [Fact]
    public async Task DimensionsAndTaskTypeAreSentAndATruncatedVectorIsNormalized()
    {
        var handler = GeminiTestSupport.Script(_ => Json("{\"embedding\":{\"values\":[3,4]}}"));
        var options = new EmbeddingGenerationOptions
        {
            Dimensions = 256,
            AdditionalProperties = new() { [GeminiEmbeddingTask.OptionKey] = GeminiEmbeddingTask.RetrievalQuery }
        };

        var result = await Generator(handler).GenerateAsync(["q"], options);

        var body = Body(handler);
        Assert.Equal(256, body.GetProperty("outputDimensionality").GetInt32());
        Assert.Equal("RETRIEVAL_QUERY", body.GetProperty("taskType").GetString());
        Assert.Equal(0.6f, result[0].Vector.Span[0], 4);
        Assert.Equal(0.8f, result[0].Vector.Span[1], 4);
    }

    [Fact]
    public async Task TheModuleDimensionsAndTheDocumentTaskApplyToEveryBatchItem()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Vectors(2, 2)));
        var options = new EmbeddingGenerationOptions { AdditionalProperties = new() { [GeminiEmbeddingTask.OptionKey] = "RETRIEVAL_DOCUMENT" } };

        await Generator(handler, o => o.EmbeddingDimensions = 768).GenerateAsync(["a", "b"], options);

        Assert.All(Body(handler).GetProperty("requests").EnumerateArray(), item =>
        {
            Assert.Equal("RETRIEVAL_DOCUMENT", item.GetProperty("taskType").GetString());
            Assert.Equal(768, item.GetProperty("outputDimensionality").GetInt32());
            Assert.Equal("models/gemini-embedding-001", item.GetProperty("model").GetString());
        });
    }

    [Fact]
    public async Task BatchUsageIsSummedWhenTheServiceReportsItAndAbsentOtherwise()
    {
        var withUsage = GeminiTestSupport.Script(
            _ => Json("{\"embeddings\":[{\"values\":[1]},{\"values\":[2]}],\"usageMetadata\":{\"promptTokenCount\":7}}"));
        var without = GeminiTestSupport.Script(_ => Json(Vectors(2, 1)));

        var counted = await Generator(withUsage).GenerateAsync(["a", "b"]);
        var uncounted = await Generator(without).GenerateAsync(["a", "b"]);

        Assert.Equal(7, counted.Usage!.InputTokenCount);
        Assert.Null(uncounted.Usage);
    }

    [Fact]
    public async Task GeminiEmbedding2GetsTheTaskAsATextPrefixAndNoTaskType()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Vectors(2, 2)));
        var options = new EmbeddingGenerationOptions { AdditionalProperties = new() { [GeminiEmbeddingTask.OptionKey] = "retrieval_query" } };

        await Generator(handler, o => o.EmbeddingModel = "gemini-embedding-2").GenerateAsync(["a", "b"], options);

        var item = Body(handler).GetProperty("requests")[0];
        Assert.False(item.TryGetProperty("taskType", out _));
        Assert.Equal("task: search result | query: a", item.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task AWrongNumberOfEmbeddingsAndBadDimensionsAreRefused()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Vectors(1)));
        var generator = Generator(handler);

        var failure = await Assert.ThrowsAsync<LariException>(() => generator.GenerateAsync(["a", "b"]));
        var range = await Assert.ThrowsAsync<LariException>(() => generator.GenerateAsync(["a"], new EmbeddingGenerationOptions { Dimensions = 5000 }));

        Assert.Equal(LariErrorCategory.ProviderError, failure.Category);
        Assert.Equal(LariErrorCategory.InvalidRequest, range.Category);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AnEmbeddingCallIsRetriedOn429AndReportsTheProviderForBilling()
    {
        var handler = GeminiTestSupport.Script(
            _ => HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.Zero),
            _ => Json("{\"embedding\":{\"values\":[1]}}"));
        var generator = Generator(handler);

        var result = await generator.GenerateAsync(["x"]);

        Assert.Single(result);
        Assert.Equal(2, handler.Requests.Count);
        var metadata = (EmbeddingGeneratorMetadata)generator.GetService(typeof(EmbeddingGeneratorMetadata))!;
        Assert.Equal("google-gemini", metadata.ProviderName);
        Assert.Equal("gemini-embedding-001", metadata.DefaultModelId);
    }
}

public sealed class GeminiModelCatalogTests
{
    private const string Page1 = """
        {"models":[
          {"name":"models/gemini-3.5-flash-lite","baseModelId":"gemini-3.5-flash-lite","displayName":"Gemini 3.5 Flash-Lite","inputTokenLimit":1048576,"supportedGenerationMethods":["generateContent","countTokens"],"thinking":true},
          {"name":"models/gemini-3.1-flash-image","displayName":"Nano Banana 2","supportedGenerationMethods":["generateContent"]},
          {"name":"models/gemini-embedding-001","displayName":"Embedding","supportedGenerationMethods":["embedContent","batchEmbedContents"]}
        ],"nextPageToken":"p2"}
        """;

    private const string Page2 = """
        {"models":[
          {"name":"models/gemini-3.8-flash","displayName":"Gemini 3.8 Flash","supportedGenerationMethods":["generateContent"]},
          {"name":"models/gemini-3.8-live","displayName":"Live","supportedGenerationMethods":["bidiGenerateContent","generateContent"]},
          {"name":"models/gemini-embedding-2","displayName":"Embedding 2","supportedGenerationMethods":["embedContent"]}
        ]}
        """;

    private static GeminiChatClient Client(FakeHttpMessageHandler handler, GeminiModelCatalogCache? cache = null)
        => new(GeminiTestSupport.Options(), new HttpClient(handler), cache);

    [Fact]
    public async Task ListsPagedModelsFilteredToChatCapableOnes()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Page1), _ => Json(Page2));

        var models = await Client(handler).ListModelsAsync();

        Assert.Equal(["gemini-3.5-flash-lite", "gemini-3.8-flash"], models.Select(m => m.Id));
        Assert.Equal(1048576, models[0].ContextLength);
        Assert.Equal("Gemini 3.5 Flash-Lite", models[0].Name);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("pageSize=1000", Request(handler, 0).Uri!.Query);
        Assert.Contains("pageToken=p2", Request(handler, 1).Uri!.Query);
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal(GeminiTestSupport.ApiKey, r.Header("x-goog-api-key"));
            Assert.DoesNotContain(GeminiTestSupport.ApiKey, r.Uri!.ToString());
        });
    }

    [Fact]
    public async Task TheEmbeddingCatalogIsFilteredToEmbedContent()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Page1), _ => Json(Page2));
        var catalog = new GeminiModelCatalog(
            GeminiTestSupport.Options(), new Lari.AI.Providers.GoogleGemini.Http.GeminiRequestSender(GeminiTestSupport.Options(), new HttpClient(handler)));

        var models = await catalog.ListEmbeddingModelsAsync(CancellationToken.None);

        Assert.Equal(["gemini-embedding-001", "gemini-embedding-2"], models.Select(m => m.Id));
    }

    [Fact]
    public async Task TheListIsCachedPerCredential()
    {
        var handler = GeminiTestSupport.Script(_ => Json(Page2));
        var cache = new GeminiModelCatalogCache();
        var client = Client(handler, cache);

        await client.ListModelsAsync();
        await client.ListModelsAsync();

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AFailureFallsBackToTheStaticListAndIsRememberedForAMinute()
    {
        var handler = GeminiTestSupport.Script(_ => HttpResponses.Status(HttpStatusCode.InternalServerError));
        var client = Client(handler, new GeminiModelCatalogCache());

        var first = await client.ListModelsAsync();
        var second = await client.ListModelsAsync();

        Assert.Equal(GeminiModelCatalog.FallbackChatModels, first.Select(m => m.Id));
        Assert.Equal(first.Select(m => m.Id), second.Select(m => m.Id));
        Assert.Contains(GeminiOptions.DefaultChatModel, first.Select(m => m.Id));
        Assert.True(handler.Requests.Count <= 3, "The failed call was repeated for the second listing.");
    }

    [Fact]
    public async Task ABadKeyIsReportedNotHiddenBehindTheFallback()
    {
        var handler = GeminiTestSupport.Script(_ => Json("{\"error\":{\"code\":403,\"message\":\"denied\",\"status\":\"PERMISSION_DENIED\"}}", HttpStatusCode.Forbidden));

        var failure = await Assert.ThrowsAsync<LariException>(() => Client(handler).ListModelsAsync());

        Assert.Equal(LariErrorCategory.Unauthorized, failure.Category);
    }

    [Fact]
    public async Task ABadKeyKeepsFailingWhileTheFailureIsRemembered_NeverTheFallback()
    {
        var handler = GeminiTestSupport.Script(_ => Json("{\"error\":{\"code\":403,\"message\":\"denied\",\"status\":\"PERMISSION_DENIED\"}}", HttpStatusCode.Forbidden));
        var client = Client(handler, new GeminiModelCatalogCache());

        var first = await Assert.ThrowsAsync<LariException>(() => client.ListModelsAsync());
        var requestsAfterFirst = handler.Requests.Count;
        var second = await Assert.ThrowsAsync<LariException>(() => client.ListModelsAsync());

        Assert.Equal(LariErrorCategory.Unauthorized, first.Category);
        Assert.Equal(LariErrorCategory.Unauthorized, second.Category);
        Assert.Equal(requestsAfterFirst, handler.Requests.Count);
    }
}

public sealed class GeminiChatModuleTests
{
    private static ServiceProvider Provider(bool media = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        if (media)
        {
            services.AddGoogleGeminiMedia();
        }

        services.AddGoogleGeminiChat();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void TheModuleDeclaresTypedMetadataWithASecretKeyAndTheModelCatalogSource()
    {
        var descriptor = Provider().GetServices<ModuleDescriptor>().Single(d => d.Name == "google-gemini");
        var parameters = descriptor.Parameters.ToDictionary(p => p.Name);

        Assert.Equal(ModuleCategory.ModelProvider, descriptor.Category);
        Assert.True(parameters["ApiKey"].IsSecret);
        Assert.True(parameters["ApiKey"].IsRequired);
        Assert.Equal(ModuleParameterOptionsSources.ModelCatalog, parameters["ModelId"].OptionsSource);
        Assert.True(parameters["ModelId"].AllowCustomValue);
        Assert.Equal(GeminiOptions.DefaultChatModel, parameters["ModelId"].DefaultValue);
        Assert.Equal(GeminiOptions.DefaultEmbeddingModel, parameters["EmbedModel"].DefaultValue);
        Assert.Equal(ModuleParameterType.Url, parameters["BaseUrl"].Type);
        Assert.All(parameters.Values.Where(p => p.Name != "ApiKey"), p => Assert.False(p.IsSecret));
        foreach (var parameter in descriptor.Parameters.Where(p => !p.IsSecret && !string.IsNullOrEmpty(p.DefaultValue)))
        {
            Assert.True(ModuleParameterTypes.Validate(parameter, parameter.DefaultValue) is null, $"{parameter.Name}: the default is rejected");
        }

        foreach (var parameter in descriptor.Parameters.Where(p => p.Type == ModuleParameterType.Int))
        {
            Assert.NotNull(parameter.Min);
        }
    }

    [Fact]
    public void ChatAndEmbeddingFactoriesAreRegisteredUnderTheModuleName()
    {
        using var provider = Provider();

        Assert.Equal("google-gemini", provider.GetServices<IChatClientFactory>().Single().ModuleName);
        Assert.Equal("google-gemini", provider.GetServices<IEmbeddingGeneratorFactory>().Single().ModuleName);
        var client = provider.GetServices<IChatClientFactory>().Single()
            .CreateClient("google-gemini", new Dictionary<string, string> { ["ApiKey"] = GeminiTestSupport.ApiKey });
        Assert.Equal(GeminiOptions.DefaultChatModel, ((ChatClientMetadata)client.GetService(typeof(ChatClientMetadata))!).DefaultModelId);
        Assert.IsAssignableFrom<ILariModelProvider>(client);
    }

    [Fact]
    public void TheMediaModuleIsUntouchedAndBothCanBeRegisteredInAnyOrder()
    {
        using var provider = Provider(media: true);

        Assert.Equal(
            ["google-gemini", "google-gemini-media"],
            provider.GetServices<ModuleDescriptor>().Select(d => d.Name).Order());
        var media = provider.GetServices<ModuleDescriptor>().Single(d => d.Name == "google-gemini-media");
        Assert.DoesNotContain(media.Parameters, p => p.Name is "ModelId" or "EmbedModel");

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddGoogleGemini().AddGoogleGeminiChat();
        using var both = services.BuildServiceProvider();
        Assert.Single(both.GetServices<IChatClientFactory>());
    }

    [Fact]
    public void TheDefaultModelHasAVerifiedPriceInTheBundledCatalogForTheProviderName()
    {
        var chat = Lari.AI.Core.Billing.Catalog.PricingCatalog.Embedded.Find("google-gemini", GeminiOptions.DefaultChatModel);
        var embedding = Lari.AI.Core.Billing.Catalog.PricingCatalog.Embedded.Find("google-gemini", GeminiOptions.DefaultEmbeddingModel);

        Assert.True(chat is { IsVerified: true, Kind: "chat" });
        Assert.True(chat.Prices["per_1m_input_tokens"] > 0);
        Assert.True(embedding is { IsVerified: true, Kind: "embedding" });
    }

    [Fact]
    public void ModelIdsAndBaseUrlsAreValidatedWhenTheClientIsBuilt()
    {
        var factory = new GeminiChatClientFactory(new GeminiChatClientTests.TestHttpClientFactory());

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("google-gemini", new Dictionary<string, string> { ["ApiKey"] = "k", ["ModelId"] = "a/b" }));
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("google-gemini", new Dictionary<string, string> { ["ModelId"] = "gemini-3.5-flash-lite" }));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("other", new Dictionary<string, string> { ["ApiKey"] = "k" }));
    }
}
