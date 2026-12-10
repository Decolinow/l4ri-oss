using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Pollinations.Chat;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Embeddings;
using Lari.AI.Providers.Pollinations.Media;
using Lari.AI.Providers.Pollinations.Models;
using Lari.AI.Providers.Pollinations.Pricing;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

using LariImageGenerationRequest = Lari.AI.Core.Generation.Domain.ImageGenerationRequest;

namespace Lari.AI.Providers.Pollinations.Tests;

public sealed class PollinationsProviderTests
{
    [Fact]
    public async Task Chat_posts_openai_compatible_request_and_maps_response()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """
            {"id":"chat-1","model":"openai","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}
            """));
        using var client = new PollinationsChatClient(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var result = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "say hello")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("hello", result.Text);
        Assert.Equal("pollinations", client.Metadata.ProviderName);
        Assert.Equal("Bearer", handler.Requests[^1].Header("Authorization")?.Split(' ')[0]);
        Assert.Equal("secret", handler.Requests[^1].Header("Authorization")?.Split(' ')[1]);
        Assert.Contains("v1/chat/completions", handler.Requests[^1].Uri!.AbsolutePath);
        Assert.Contains("\"model\":\"openai/gpt-oss-20b\"", handler.Requests[^1].Body);
        Assert.Equal(3, result.Usage!.TotalTokenCount);
    }

    [Fact]
    public async Task Chat_reports_cached_tokens_separately_from_uncached_input()
    {
        // prompt_tokens includes the cached part; reporting both unchanged charged the cached tokens twice.
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """
            {"id":"chat-1","model":"openai","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":6}}}
            """));
        using var client = new PollinationsChatClient(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var result = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "say hello")],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(4, result.Usage!.InputTokenCount);
        Assert.Equal(6, result.Usage.CachedInputTokenCount);
        Assert.Equal(12, result.Usage.TotalTokenCount);
    }

    [Theory]
    [InlineData("default", "auto", "")]
    [InlineData("none", "none", "")]
    [InlineData("required-any", "required", "")]
    [InlineData("required-specific", "function", "delegate_to_research_assistant")]
    public async Task Chat_maps_tool_mode_to_tool_choice(
        string mode,
        string expectedChoice,
        string requiredFunctionName)
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """
            {"id":"chat-1","model":"openai","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}
            """));
        using var client = new PollinationsChatClient(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Use a tool")],
            new ChatOptions
            {
                Tools = [new StaticSchemaFunction(
                    "delegate_to_research_assistant",
                    "Delegates a task.",
                    JsonDocument.Parse("{\"type\":\"object\"}").RootElement)],
                ToolMode = mode switch
                {
                    "none" => new NoneChatToolMode(),
                    "required-any" => new RequiredChatToolMode(null),
                    "required-specific" => new RequiredChatToolMode(requiredFunctionName),
                    _ => null
                }
            },
            cancellationToken: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(handler.Requests[^1].Body);
        var choice = json.RootElement.GetProperty("tool_choice");
        if (expectedChoice == "function")
        {
            Assert.Equal("function", choice.GetProperty("type").GetString());
            Assert.Equal(requiredFunctionName, choice.GetProperty("function").GetProperty("name").GetString());
        }
        else
        {
            Assert.Equal(expectedChoice, choice.GetString());
        }
    }

    [Fact]
    public async Task Image_generation_maps_base64_response_and_edit_uses_multipart()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """
            {"data":[{"b64_json":"aGVsbG8=","revised_prompt":"revised","output_format":"png"}]}
            """));
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var generated = await client.GenerateAsync(
            new LariImageGenerationRequest("red cube", [], Count: 2),
            TestContext.Current.CancellationToken);
        Assert.Equal("hello"u8.ToArray(), generated.Images[0].Content);
        Assert.Equal("image/png", generated.Images[0].ContentType);
        Assert.Contains("v1/images/generations", handler.Requests[^1].Uri!.AbsolutePath);
        Assert.Contains("\"n\":2", handler.Requests[^1].Body);

        var edited = await ((IImageEditingClient)client).EditAsync(
            new ImageEditRequest("make it blue", "source"u8.ToArray(), "image/png"),
            TestContext.Current.CancellationToken);
        Assert.Equal("hello"u8.ToArray(), edited.Images[0].Content);
        Assert.Contains("v1/images/edits", handler.Requests[^1].Uri!.AbsolutePath);
        Assert.Contains("name=image", handler.Requests[^1].Body);
        Assert.Equal("Bearer", handler.Requests[^1].Header("Authorization")?.Split(' ')[0]);
    }

    [Fact]
    public async Task Image_generation_maps_reported_usage()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """
            {"data":[{"b64_json":"aGVsbG8="}],"usage":{"input_tokens":5,"output_tokens":1290,"total_tokens":1295}}
            """));
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var result = await client.GenerateAsync(new LariImageGenerationRequest("red cube", []), TestContext.Current.CancellationToken);

        Assert.Equal(new GenerationUsage(5, 1290, 1295), result.Images[0].Usage);
    }

    [Fact]
    public async Task Video_generation_uses_encoded_image_reference()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent("video"u8.ToArray())
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4") }
            }
        });
        var client = new PollinationsVideoGenerationClient(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var result = await ((IImageToVideoGenerationClient)client).GenerateFromImageAsync(
            new VideoImageGenerationRequest("animate it", "hello"u8.ToArray(), "image/png", 6, "16:9"),
            TestContext.Current.CancellationToken);

        Assert.Equal("video"u8.ToArray(), result.Video.Content);
        Assert.Equal("video/mp4", result.Video.ContentType);
        Assert.Contains("/video/animate%20it", handler.Requests[^1].Uri!.AbsoluteUri);
        Assert.Contains("image=data%3Aimage%2Fpng%3Bbase64%2CaGVsbG8%3D", handler.Requests[^1].Uri!.AbsoluteUri);
    }

    [Fact]
    public async Task Embeddings_map_vectors_and_usage()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """
            {"data":[{"embedding":[0.1,0.2],"index":0}],"model":"openai-3-small","usage":{"prompt_tokens":4,"total_tokens":4}}
            """));
        using var generator = new PollinationsEmbeddingGenerator(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var result = await generator.GenerateAsync(["hello"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(result);
        Assert.Equal(0.1f, result[0].Vector.Span[0]);
        Assert.Equal(4, result.Usage!.TotalTokenCount);
        Assert.Contains("v1/embeddings", handler.Requests[^1].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task Speech_synthesis_returns_audio_bytes_and_no_storage_key()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent("audio"u8.ToArray())
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg") }
            }
        });
        var client = new PollinationsSpeechSynthesisClient(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var result = await client.SynthesizeAsync(
            new SpeechSynthesisRequest("hello"),
            TestContext.Current.CancellationToken);

        Assert.Equal("audio/mpeg", result.ContentType);
        Assert.Equal("audio"u8.ToArray(), result.Content);
        Assert.Equal(string.Empty, result.StorageKey);
        Assert.Contains("v1/audio/speech", handler.Requests[^1].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task Speech_synthesis_sends_requested_model_and_format()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes("audio"u8.ToArray(), "audio/wav"));
        var client = new PollinationsSpeechSynthesisClient(
            new PollinationsOptions { ApiKey = "secret", BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        await client.SynthesizeAsync(
            new SpeechSynthesisRequest("hello", ModelId: "tts-custom", OutputFormat: "wav"),
            TestContext.Current.CancellationToken);

        Assert.Contains("\"model\":\"tts-custom\"", handler.Requests[0].Body);
        Assert.Contains("\"response_format\":\"wav\"", handler.Requests[0].Body);
    }

    [Fact]
    public async Task Model_catalog_merges_capabilities_from_discovery_endpoints()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => HttpResponses.Json(HttpStatusCode.OK, """
                {"data":[{"id":"openai","name":"OpenAI","supported_endpoints":["/v1/chat/completions"],"tools":true}]}
                """),
            "/image/models" => HttpResponses.Json(HttpStatusCode.OK, """
                [{"id":"zimage","capabilities":["image"],"video_capabilities":["image-to-video"]}]
                """),
            _ => HttpResponses.Json(HttpStatusCode.NotFound, "{}")
        });
        using var catalog = new PollinationsModelCatalog(
            new PollinationsOptions { BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var models = await catalog.GetModelsAsync(TestContext.Current.CancellationToken);

        var chat = Assert.Single(models, model => model.Id == "openai");
        Assert.True(chat.Capabilities.HasFlag(PollinationsModelCapability.Text));
        Assert.True(chat.Capabilities.HasFlag(PollinationsModelCapability.Tools));
        var image = Assert.Single(models, model => model.Id == "zimage");
        Assert.True(image.Capabilities.HasFlag(PollinationsModelCapability.ImageGeneration));
        Assert.True(image.Capabilities.HasFlag(PollinationsModelCapability.VideoGeneration));
    }

    [Fact]
    public async Task Model_catalog_skips_an_optional_endpoint_that_answers_with_invalid_json()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => HttpResponses.Json(HttpStatusCode.OK, """
                {"data":[{"id":"openai","name":"OpenAI"}]}
                """),
            "/image/models" => HttpResponses.Json(HttpStatusCode.OK, "<html>not json</html>"),
            _ => HttpResponses.Json(HttpStatusCode.NotFound, "{}")
        });
        using var catalog = new PollinationsModelCatalog(
            new PollinationsOptions { BaseUrl = "https://pollinations.test" },
            new HttpClient(handler));

        var models = await catalog.GetModelsAsync(TestContext.Current.CancellationToken);

        Assert.Single(models, model => model.Id == "openai");
    }

    [Fact]
    public void AddPollinations_registers_module_clients_factories_and_options()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:pollinations:ApiKey"] = "configured-key",
                ["Modules:pollinations:Model"] = "configured-model"
            })
            .Build());
        services.AddPollinations();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<PollinationsOptions>>().Value;

        Assert.Equal("configured-key", options.ApiKey);
        Assert.Equal("configured-model", options.Model);
        Assert.NotNull(provider.GetRequiredService<PollinationsChatClient>());
        Assert.NotNull(provider.GetRequiredService<PollinationsModelCatalog>());
        Assert.IsType<PollinationsPricingProvider>(provider.GetRequiredService<IPricingProvider>());
        Assert.Contains(provider.GetServices<IChatClientFactory>(), factory => factory.ModuleName == "pollinations");
        Assert.Contains(provider.GetServices<IEmbeddingGeneratorFactory>(), factory => factory.ModuleName == "pollinations");
        Assert.Contains(provider.GetServices<IImageGenerationClientFactory>(), factory => factory.ModuleName == "pollinations");
        Assert.Contains(provider.GetServices<IVideoGenerationClientFactory>(), factory => factory.ModuleName == "pollinations");
        Assert.Contains(provider.GetServices<ISpeechSynthesisClientFactory>(), factory => factory.ModuleName == "pollinations");
        Assert.Equal("pollinations", provider.GetRequiredService<ModuleDescriptor>().Name);
        Assert.NotNull(provider.GetKeyedService<IEmbeddingGenerator<string, Embedding<float>>>("pollinations"));
    }

    private sealed class StaticSchemaFunction : AIFunction
    {
        private readonly JsonElement _schema;

        public StaticSchemaFunction(string name, string description, JsonElement schema)
        {
            Name = name;
            Description = description;
            _schema = schema;
        }

        public override string Name { get; }

        public override string Description { get; }

        public override JsonElement JsonSchema => _schema;

        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<object?>("ok");
    }
}
