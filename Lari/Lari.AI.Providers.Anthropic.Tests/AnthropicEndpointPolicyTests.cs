using System.Net;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicEndpointPolicyTests
{
    private static IChatClientFactory BuildFactory(Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
        services.AddAnthropic();
        return services.BuildServiceProvider().GetServices<IChatClientFactory>().OfType<AnthropicChatClientFactory>().Single();
    }

    private static IReadOnlyDictionary<string, string> Config(string? baseUrl)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret-key", ["Model"] = "claude-test" };
        if (baseUrl is not null) config["BaseUrl"] = baseUrl;
        return config;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://api.anthropic.com")]
    [InlineData("https://api.anthropic.com/v1")]
    public void DefaultPolicyAcceptsTheAnthropicApi(string? baseUrl)
    {
        using var client = BuildFactory().CreateClient("anthropic", Config(baseUrl));
        Assert.NotNull(client);
    }

    [Theory]
    [InlineData("http://api.anthropic.com")]
    [InlineData("https://evil.example")]
    [InlineData("https://evilapi.anthropic.com.evil.example")]
    [InlineData("https://127.0.0.1")]
    [InlineData("http://localhost:8080")]
    public void RejectsHttpAndUnlistedHostsWithoutLeakingTheKey(string baseUrl)
    {
        var ex = Assert.Throws<ArgumentException>(() => BuildFactory().CreateClient("anthropic", Config(baseUrl)));
        Assert.DoesNotContain("secret-key", ex.Message);
        Assert.Contains("Anthropic", ex.Message);
    }

    [Fact]
    public void OperatorCanListAGatewayHost()
    {
        var factory = BuildFactory(new() { ["Lari:Providers:Anthropic:AllowedBaseHosts"] = "llm-gateway.example.com" });

        using var client = factory.CreateClient("anthropic", Config("https://llm-gateway.example.com/anthropic"));
        Assert.NotNull(client);
        Assert.Throws<ArgumentException>(() => factory.CreateClient("anthropic", Config("https://api.anthropic.com")));
    }

    [Fact]
    public void HttpLoopbackNeedsAnExactEntryAndTheOperatorSwitch()
    {
        var listedOnly = BuildFactory(new() { ["Lari:Providers:Anthropic:AllowedBaseHosts"] = "localhost" });
        Assert.Throws<ArgumentException>(() => listedOnly.CreateClient("anthropic", Config("http://localhost:8080")));

        var enabled = BuildFactory(new()
        {
            ["Lari:Providers:Anthropic:AllowedBaseHosts"] = "localhost",
            ["Lari:Providers:Anthropic:AllowInsecureLoopback"] = "true"
        });
        using var client = enabled.CreateClient("anthropic", Config("http://localhost:8080"));
        Assert.NotNull(client);
        Assert.Throws<ArgumentException>(() => enabled.CreateClient("anthropic", Config("http://127.0.0.1:8080")));
        Assert.Throws<ArgumentException>(() => enabled.CreateClient("anthropic", Config("http://api.anthropic.com")));
    }

    [Fact]
    public void PublicClientRequiresHttpsUnlessLoopbackIsAllowed()
    {
        Assert.Throws<ArgumentException>(() => new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "k", Model = "m", BaseUrl = "http://api.anthropic.com" }));
        Assert.Throws<ArgumentException>(() => new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "k", Model = "m", BaseUrl = "http://example.com", AllowInsecureLoopback = true }));
        using var loopback = new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "k", Model = "m", BaseUrl = "http://127.0.0.1:9", AllowInsecureLoopback = true });
        Assert.NotNull(loopback);
    }

    [Fact]
    public void NamedClientDoesNotFollowRedirects()
    {
        var services = new ServiceCollection().AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddAnthropic();
        using var provider = services.BuildServiceProvider();

        HttpMessageHandler? handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(AnthropicChatClientFactory.HttpClientName);
        while (handler is DelegatingHandler delegating) handler = delegating.InnerHandler;

        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(sockets.AllowAutoRedirect);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task RedirectIsAFailureAndTheTargetIsNeverRequested(int status)
    {
        var handler = new RedirectHandler((HttpStatusCode)status);
        using var client = new AnthropicChatClient(new AnthropicOptions { ApiKey = "k", Model = "m", MaxRetries = 2 }, new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ProviderError, ex.Category);
        Assert.Equal("unexpected_redirect", ex.Data["anthropic.error_code"]);
        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain("evil.example", ex.Message);
        Assert.DoesNotContain(ex.Data.Values.Cast<object?>(), value => value?.ToString()?.Contains("evil.example") == true);
    }

    private sealed class RedirectHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var response = new HttpResponseMessage(status);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return Task.FromResult(response);
        }
    }
}
