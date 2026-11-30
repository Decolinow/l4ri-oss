using System.Net;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Pollinations.Chat;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.Pollinations.Tests;

/// <summary>The operator owns the host list of the Pollinations endpoint; a tenant BaseUrl must stay inside it.</summary>
public sealed class PollinationsEndpointPolicyTests
{
    private static Dictionary<string, string> Tenant(string? baseUrl = null)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "tenant-key" };
        if (baseUrl is not null)
        {
            config["BaseUrl"] = baseUrl;
        }

        return config;
    }

    private static ServiceProvider Provider(params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());
        services.AddPollinations();
        return services.BuildServiceProvider();
    }

    private static void CreateEverything(ServiceProvider provider, Dictionary<string, string> config)
    {
        provider.GetServices<IChatClientFactory>().Single().CreateClient("pollinations", config).Dispose();
        provider.GetServices<IEmbeddingGeneratorFactory>().Single().CreateGenerator("pollinations", config).Dispose();
        Assert.NotNull(provider.GetServices<IImageGenerationClientFactory>().Single().CreateClient("pollinations", config));
        Assert.NotNull(provider.GetServices<IVideoGenerationClientFactory>().Single().CreateClient("pollinations", config));
        Assert.NotNull(provider.GetServices<ISpeechSynthesisClientFactory>().Single().CreateClient("pollinations", config));
    }

    [Theory]
    [InlineData("http://gen.pollinations.ai")]
    [InlineData("https://evil.example")]
    [InlineData("https://gen.pollinations.ai.evil.example")]
    [InlineData("https://evilgen.pollinations.ai")]
    [InlineData("https://pollinations.ai")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://localhost")]
    [InlineData("https://user:pw@gen.pollinations.ai")]
    [InlineData("gen.pollinations.ai")]
    public void ATenantBaseUrlOutsideTheOperatorList_IsRejectedByEveryFactory(string baseUrl)
    {
        using var provider = Provider();
        var config = Tenant(baseUrl);

        var errors = new List<ArgumentException>
        {
            Assert.Throws<ArgumentException>(() => provider.GetServices<IChatClientFactory>().Single().CreateClient("pollinations", config)),
            Assert.Throws<ArgumentException>(() => provider.GetServices<IEmbeddingGeneratorFactory>().Single().CreateGenerator("pollinations", config)),
            Assert.Throws<ArgumentException>(() => provider.GetServices<IImageGenerationClientFactory>().Single().CreateClient("pollinations", config)),
            Assert.Throws<ArgumentException>(() => provider.GetServices<IVideoGenerationClientFactory>().Single().CreateClient("pollinations", config)),
            Assert.Throws<ArgumentException>(() => provider.GetServices<ISpeechSynthesisClientFactory>().Single().CreateClient("pollinations", config))
        };

        Assert.All(errors, error => Assert.DoesNotContain("tenant-key", error.Message));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://gen.pollinations.ai")]
    public void TheDefaultEndpoint_WorksForEveryFactory(string? baseUrl)
    {
        using var provider = Provider();

        CreateEverything(provider, Tenant(baseUrl));
    }

    [Fact]
    public void AnOperatorListedGatewayWorks_AndReplacesTheDefaultList()
    {
        using var provider = Provider(("Lari:Providers:Pollinations:AllowedBaseHosts", "gateway.example.com"));

        CreateEverything(provider, Tenant("https://gateway.example.com"));
        Assert.Throws<ArgumentException>(() => provider.GetServices<IChatClientFactory>().Single()
            .CreateClient("pollinations", Tenant("https://gen.pollinations.ai")));
        Assert.Equal(["gateway.example.com"], provider.GetRequiredService<IOptions<PollinationsHostPolicy>>().Value.AllowedBaseHosts);
    }

    [Fact]
    public void TwoTenantsThroughOneFactory_TheUnlistedHostFailsAndTheOtherIsUnaffected()
    {
        using var provider = Provider();
        var factory = provider.GetServices<IChatClientFactory>().Single();

        factory.CreateClient("pollinations", Tenant()).Dispose();
        Assert.Throws<ArgumentException>(() => factory.CreateClient("pollinations", Tenant("https://unlisted.example")));
        factory.CreateClient("pollinations", Tenant()).Dispose();
    }

    [Fact]
    public void TheNamedClientDoesNotFollowRedirects()
    {
        using var provider = Provider();

        using var handler = PrimaryHandler(provider, "lari-pollinations");

        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task ARedirectAnswer_IsAFailureAndNoSecondRequestIsMade()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return response;
        });
        using var client = new PollinationsChatClient(
            new PollinationsOptions { ApiKey = "tenant-key", BaseUrl = "https://gen.pollinations.ai", MaxRetries = 1 }, new HttpClient(handler));

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.All(handler.Requests, request => Assert.Equal("gen.pollinations.ai", request.Uri!.Host));
    }

    private static SocketsHttpHandler PrimaryHandler(IServiceProvider provider, string name)
    {
        var factoryOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name);
        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        return Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
    }
}
