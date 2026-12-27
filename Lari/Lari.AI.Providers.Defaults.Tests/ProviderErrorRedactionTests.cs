using System.Net;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.MuseTalk.Configuration;
using Lari.AI.Providers.MuseTalk.Media;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Image;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Lari.AI.Providers.Pollinations.Chat;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Runway.Configuration;
using Lari.AI.Providers.Runway.Video;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Speech;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Lari.AI.Providers.ZAI.Embeddings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.Defaults.Tests;

/// <summary>
/// A service (or a gateway in front of it) may answer an error with the credential it received. The provider copies that text
/// into the exception, which reaches logs, the run history and the screen, so the configured key must be removed first.
/// </summary>
public sealed class ProviderErrorRedactionTests
{
    private const string Key = "fake-provider-key-0123456789abcdef";

    [Theory]
    [InlineData("openrouter-chat")]
    [InlineData("openrouter-embeddings")]
    [InlineData("zai-chat")]
    [InlineData("zai-embeddings")]
    [InlineData("pollinations-chat")]
    [InlineData("openai-image")]
    [InlineData("runway-video")]
    [InlineData("musetalk-status")]
    [InlineData("voicestudio-speech")]
    public async Task AnErrorThatEchoesTheKey_DoesNotCarryItInTheException(string provider)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var http = new HttpClient(new EchoingHandler());
        List<ChatMessage> messages = [new(ChatRole.User, "hello")];

        Func<Task> call = provider switch
        {
            "openrouter-chat" => () => new OpenRouterChatClient(new OpenRouterOptions { ApiKey = Key }, http)
                .GetResponseAsync(messages, cancellationToken: cancellation),
            "openrouter-embeddings" => () => new OpenRouterEmbeddingGenerator(new OpenRouterOptions { ApiKey = Key }, http)
                .GenerateAsync(["hello"], cancellationToken: cancellation),
            "zai-chat" => () => new ZAIChatClient(new ZAIOptions { ApiKey = Key }, http)
                .GetResponseAsync(messages, cancellationToken: cancellation),
            "zai-embeddings" => () => new ZAIEmbeddingGenerator(new ZAIOptions { ApiKey = Key }, http)
                .GenerateAsync(["hello"], cancellationToken: cancellation),
            "pollinations-chat" => () => new PollinationsChatClient(new PollinationsOptions { ApiKey = Key }, http)
                .GetResponseAsync(messages, cancellationToken: cancellation),
            "openai-image" => () => new OpenAIImageGenerationClient(new OpenAIOptions { ApiKey = Key }, http)
                .GenerateAsync(new Lari.AI.Core.Generation.Domain.ImageGenerationRequest("a lake", []), cancellation),
            "runway-video" => () => new RunwayVideoGenerationClient(new RunwayOptions { ApiKey = Key }, http)
                .SubmitAsync(new VideoGenerationRequest("a lake", [], 5), cancellationToken: cancellation),
            "musetalk-status" => () => new MuseTalkTalkingAvatarClient(new MuseTalkOptions { ApiKey = Key }, http)
                .GetStatusAsync(new GenerationJobHandle("0f8fad5b-d9cb-469f-a165-70867728950e", "musetalk"), cancellation),
            _ => () => new VoiceStudioSpeechSynthesisClientFactory(new SingleClientFactory(http), VoiceHosts())
                .CreateClient("voicestudio", new Dictionary<string, string> { ["ApiKey"] = Key, ["BaseUrl"] = "https://voices.example.test" })
                .SynthesizeAsync(new SpeechSynthesisRequest("hello", "voice-1"), cancellation),
        };

        var failure = await Assert.ThrowsAnyAsync<Exception>(call);

        var text = failure.ToString();
        Assert.DoesNotContain(Key, text, StringComparison.Ordinal);
        Assert.Contains("[redacted]", text, StringComparison.Ordinal);
    }

    private static IOptions<VoiceStudioHostPolicy> VoiceHosts()
        => Options.Create(new VoiceStudioHostPolicy { AllowedBaseHosts = ["voices.example.test"] });

    private sealed class EchoingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = $"Invalid API key provided: {Key}";
            var body = $$"""{"error":{"message":"{{sent}}"},"detail":"{{sent}}"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
