using System.Net;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests;

/// <summary>The operator owns the host list of the ZAI endpoint; tenant and host-wide URLs must stay inside it.</summary>
public sealed class ZAIEndpointPolicyTests
{
    private static Dictionary<string, string> Tenant(string? baseUrl = null)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "tenant-key", ["Model"] = "m", ["EmbedModel"] = "e" };
        if (baseUrl is not null)
        {
            config["BaseUrl"] = baseUrl;
        }

        return config;
    }

    private static ServiceProvider Provider(RecordingHandlerFactory? handler = null, params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());
        services.AddZAI();
        if (handler is not null)
        {
            services.AddHttpClient(ZAIChatClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler.Create());
        }

        return services.BuildServiceProvider();
    }

    internal sealed class RecordingHandlerFactory(string json, HttpStatusCode status)
    {
        public ZAICompositionTests.RecordingHandler Handler { get; } = new(json, status);

        public HttpMessageHandler Create() => Handler;
    }

    [Theory]
    [InlineData("http://api.z.ai/api/paas/v4")]
    [InlineData("https://evil.example/v1")]
    [InlineData("https://api.z.ai.evil.example/api/paas/v4")]
    [InlineData("https://notapi.z.ai/api/paas/v4")]
    [InlineData("https://169.254.169.254/v1")]
    [InlineData("https://10.0.0.5/v1")]
    [InlineData("https://localhost/v1")]
    [InlineData("https://user:pw@api.z.ai/api/paas/v4")]
    [InlineData("api.z.ai/api/paas/v4")]
    public void ATenantBaseUrlOutsideTheOperatorList_IsRejectedByChatAndEmbeddingFactories(string baseUrl)
    {
        var recording = new RecordingHandlerFactory("{}", HttpStatusCode.OK);
        using var provider = Provider(recording);
        var chat = Assert.Single(provider.GetServices<IChatClientFactory>());
        var embeddings = Assert.Single(provider.GetServices<IEmbeddingGeneratorFactory>());

        var chatError = Assert.Throws<ArgumentException>(() => chat.CreateClient("zai", Tenant(baseUrl)));
        var embeddingError = Assert.Throws<ArgumentException>(() => embeddings.CreateGenerator("zai", Tenant(baseUrl)));

        Assert.DoesNotContain("tenant-key", chatError.Message);
        Assert.DoesNotContain("tenant-key", embeddingError.Message);
        Assert.Empty(recording.Handler.Requests);
    }

    [Fact]
    public void TheDefaultEndpointWorks()
    {
        using var provider = Provider();
        var chat = Assert.Single(provider.GetServices<IChatClientFactory>());
        var embeddings = Assert.Single(provider.GetServices<IEmbeddingGeneratorFactory>());

        using var chatClient = chat.CreateClient("zai", Tenant());
        using var generator = embeddings.CreateGenerator("zai", Tenant("https://api.z.ai/api/paas/v4"));

        Assert.NotNull(chatClient);
        Assert.NotNull(generator);
    }

    [Fact]
    public void AnOperatorListedGatewayWorks()
    {
        using var provider = Provider(null, ("Lari:Providers:ZAI:AllowedBaseHosts", "gateway.example.com"));
        var chat = Assert.Single(provider.GetServices<IChatClientFactory>());
        var embeddings = Assert.Single(provider.GetServices<IEmbeddingGeneratorFactory>());

        using var chatClient = chat.CreateClient("zai", Tenant("https://gateway.example.com/v1"));
        using var generator = embeddings.CreateGenerator("zai", Tenant("https://gateway.example.com/v1"));

        Assert.NotNull(chatClient);
        Assert.NotNull(generator);
        Assert.Throws<ArgumentException>(() => chat.CreateClient("zai", Tenant("https://api.z.ai/api/paas/v4")));
    }

    [Fact]
    public void TheOperatorListCanBeGivenAsIndexedChildren()
    {
        using var provider = Provider(null, ("Lari:Providers:ZAI:AllowedBaseHosts:0", "one.example"), ("Lari:Providers:ZAI:AllowedBaseHosts:1", "two.example"));

        Assert.Equal(["one.example", "two.example"], provider.GetRequiredService<IOptions<ZAIHostPolicy>>().Value.AllowedBaseHosts);
    }

    [Fact]
    public void TwoTenantsThroughOneFactory_TheUnlistedHostFailsAndTheOtherIsUnaffected()
    {
        using var provider = Provider();
        var chat = Assert.Single(provider.GetServices<IChatClientFactory>());
        var embeddings = Assert.Single(provider.GetServices<IEmbeddingGeneratorFactory>());

        using var a = chat.CreateClient("zai", Tenant());
        Assert.Throws<ArgumentException>(() => chat.CreateClient("zai", Tenant("https://unlisted.example/v1")));
        Assert.Throws<ArgumentException>(() => embeddings.CreateGenerator("zai", Tenant("https://unlisted.example/v1")));
        using var again = chat.CreateClient("zai", Tenant());

        Assert.NotNull(a);
        Assert.NotNull(again);
    }

    [Fact]
    public void AHostWideBaseUrlOutsideTheOperatorList_FailsWhenTheOptionsAreResolved()
    {
        using var provider = Provider(null, ("Modules:zai:BaseUrl", "https://evil.example/v1"));

        var exception = Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<IOptions<ZAIOptions>>().Value);

        Assert.Contains("evil.example", exception.Message);
    }

    [Fact]
    public void AHostWideBaseUrlOnAnOperatorListedHost_IsAccepted()
    {
        using var provider = Provider(
            null,
            ("Modules:zai:BaseUrl", "https://gateway.example.com/v1"),
            ("Lari:Providers:ZAI:AllowedBaseHosts", "gateway.example.com"));

        Assert.Equal("https://gateway.example.com/v1", provider.GetRequiredService<IOptions<ZAIOptions>>().Value.BaseUrl);
    }

    [Fact]
    public async Task ARedirectAnswer_IsAFailureForChatAndEmbeddingsAndNoSecondRequestIsMade()
    {
        var recording = new RecordingHandlerFactory("{}", HttpStatusCode.Redirect);
        using var provider = Provider(recording);
        var chat = Assert.Single(provider.GetServices<IChatClientFactory>());
        var embeddings = Assert.Single(provider.GetServices<IEmbeddingGeneratorFactory>());

        using var chatClient = chat.CreateClient("zai", Tenant());
        using var generator = embeddings.CreateGenerator("zai", Tenant());
        await Assert.ThrowsAnyAsync<Exception>(() => chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<Exception>(() => generator.GenerateAsync(["hello"], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(2, recording.Handler.Requests.Count);
        Assert.All(recording.Handler.Requests, request => Assert.Equal("api.z.ai", request.Uri!.Host));
    }
}
