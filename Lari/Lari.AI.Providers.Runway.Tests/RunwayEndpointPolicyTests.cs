using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Runway.Configuration;
using Lari.AI.Providers.Runway.Video;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests;

/// <summary>The operator owns the API host list of the Runway endpoint; a tenant BaseUrl must stay inside it.</summary>
public sealed class RunwayEndpointPolicyTests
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
        services.AddRunwayMediaGeneration();
        return services.BuildServiceProvider();
    }

    private static IVideoGenerationClientFactory Factory(ServiceProvider provider)
        => Assert.Single(provider.GetServices<IVideoGenerationClientFactory>());

    [Theory]
    [InlineData("http://api.dev.runwayml.com")]
    [InlineData("https://evil.example")]
    [InlineData("https://api.dev.runwayml.com.evil.example")]
    [InlineData("https://evilapi.dev.runwayml.com")]
    [InlineData("https://runwayml.com")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://localhost")]
    [InlineData("https://user:pw@api.dev.runwayml.com")]
    [InlineData("api.dev.runwayml.com")]
    public void ATenantBaseUrlOutsideTheOperatorList_IsRejectedBeforeAnyClientExists(string baseUrl)
    {
        using var provider = Provider();

        var exception = Assert.Throws<ArgumentException>(() => Factory(provider).CreateClient("runway-media", Tenant(baseUrl)));

        Assert.DoesNotContain("tenant-key", exception.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://api.dev.runwayml.com")]
    [InlineData("https://api.dev.runwayml.com/v1")]
    public void TheDefaultEndpoint_Works(string? baseUrl)
    {
        using var provider = Provider();

        Assert.NotNull(Factory(provider).CreateClient("runway-media", Tenant(baseUrl)));
    }

    [Fact]
    public void AnOperatorListedGatewayWorks_AndReplacesTheDefaultList()
    {
        using var provider = Provider(("Lari:Providers:Runway:AllowedBaseHosts", "gateway.example.com"));
        var factory = Factory(provider);

        Assert.NotNull(factory.CreateClient("runway-media", Tenant("https://gateway.example.com")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("runway-media", Tenant("https://api.dev.runwayml.com")));
        Assert.Equal(["gateway.example.com"], provider.GetRequiredService<IOptions<RunwayOptions>>().Value.AllowedBaseHosts);
    }

    [Fact]
    public void TwoTenantsThroughOneFactory_TheUnlistedHostFailsAndTheOtherIsUnaffected()
    {
        using var provider = Provider();
        var factory = Factory(provider);

        Assert.NotNull(factory.CreateClient("runway-media", Tenant()));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("runway-media", Tenant("https://unlisted.example")));
        Assert.NotNull(factory.CreateClient("runway-media", Tenant()));
    }

    [Fact]
    public void TheNamedClientDoesNotFollowRedirects()
    {
        using var provider = Provider();

        using var handler = PrimaryHandler(provider, "lari-runway-media");

        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task ARedirectAnswerFromTheApi_IsAFailureAndNoSecondRequestIsMade()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return response;
        });
        var client = new RunwayVideoGenerationClient(
            new RunwayOptions { ApiKey = "tenant-key", BaseUrl = "https://api.dev.runwayml.com" }, new HttpClient(handler));

        await Assert.ThrowsAnyAsync<Exception>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), TestContext.Current.CancellationToken));

        Assert.Single(handler.Requests);
        Assert.Equal("api.dev.runwayml.com", handler.Requests[0].Uri!.Host);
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
