using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Exceptions;
using Lari.AI.Providers.ElevenLabs.Speech;
using Lari.AI.Providers.ElevenLabs.VoiceDesign;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.ElevenLabs.Tests;

/// <summary>The operator owns the host list of the ElevenLabs endpoint; a tenant can only narrow it.</summary>
public sealed class ElevenLabsEndpointPolicyTests
{
    private static Dictionary<string, string> Tenant(string? baseUrl = null, string? hosts = null)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "secret-key" };
        if (baseUrl is not null)
        {
            config["BaseUrl"] = baseUrl;
        }

        if (hosts is not null)
        {
            config["AllowedBaseHosts"] = hosts;
        }

        return config;
    }

    private static ServiceProvider Provider(params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());
        services.AddElevenLabs();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void ATenantCannotWidenTheDefaultHostListWithItsOwnAllowedBaseHosts()
    {
        using var provider = Provider();
        var factory = provider.GetRequiredService<ISpeechSynthesisClientFactory>();

        var exception = Assert.Throws<ArgumentException>(
            () => factory.CreateClient("elevenlabs-media", Tenant("https://evil.example", "evil.example")));

        Assert.Contains("evil.example", exception.Message);
        Assert.DoesNotContain("secret-key", exception.Message);
    }

    [Fact]
    public void TheVoiceDesignFactoryAppliesTheSamePolicy()
    {
        using var provider = Provider();
        var factory = provider.GetRequiredService<IVoiceDesignClientFactory>();

        Assert.Throws<ArgumentException>(
            () => factory.CreateClient("elevenlabs-media", Tenant("https://evil.example", "evil.example")));
        Assert.NotNull(factory.CreateClient("elevenlabs-media", Tenant()));
    }

    [Fact]
    public void AnOperatorListedGatewayWorksAndATenantCannotWidenItButCanNarrowIt()
    {
        using var provider = Provider(("Lari:Providers:ElevenLabs:AllowedBaseHosts", "gateway.example.com"));
        var speech = provider.GetRequiredService<ISpeechSynthesisClientFactory>();
        var design = provider.GetRequiredService<IVoiceDesignClientFactory>();

        Assert.NotNull(speech.CreateClient("elevenlabs-media", Tenant("https://gateway.example.com")));
        Assert.NotNull(design.CreateClient("elevenlabs-media", Tenant("https://gateway.example.com")));
        Assert.Throws<ArgumentException>(
            () => speech.CreateClient("elevenlabs-media", Tenant("https://other.example", "other.example")));
        Assert.Throws<ArgumentException>(
            () => speech.CreateClient("elevenlabs-media", Tenant("https://gateway.example.com", "other.example")));
        Assert.NotNull(speech.CreateClient("elevenlabs-media", Tenant("https://eu.gateway.example.com", "eu.gateway.example.com")));
        Assert.Throws<ArgumentException>(
            () => speech.CreateClient("elevenlabs-media", Tenant("https://us.gateway.example.com", "eu.gateway.example.com")));
        Assert.Throws<ArgumentException>(
            () => speech.CreateClient("elevenlabs-media", Tenant("https://api.elevenlabs.io")));
    }

    [Fact]
    public void TheOperatorListCanBeGivenAsIndexedChildren()
    {
        using var provider = Provider(
            ("Lari:Providers:ElevenLabs:AllowedBaseHosts:0", "one.example"),
            ("Lari:Providers:ElevenLabs:AllowedBaseHosts:1", "two.example"));

        var policy = provider.GetRequiredService<IOptions<ElevenLabsHostPolicy>>().Value;

        Assert.Equal(["one.example", "two.example"], policy.AllowedBaseHosts);
    }

    [Fact]
    public void AnIpLiteralOrLocalhostIsAcceptedOnlyByAnExactOperatorEntry()
    {
        using var defaults = Provider();
        using var listed = Provider(("Lari:Providers:ElevenLabs:AllowedBaseHosts", "localhost"));

        Assert.Throws<ArgumentException>(() => defaults.GetRequiredService<ISpeechSynthesisClientFactory>()
            .CreateClient("elevenlabs-media", Tenant("https://localhost:8443")));
        Assert.Throws<ArgumentException>(() => defaults.GetRequiredService<ISpeechSynthesisClientFactory>()
            .CreateClient("elevenlabs-media", Tenant("https://169.254.169.254")));
        Assert.NotNull(listed.GetRequiredService<ISpeechSynthesisClientFactory>()
            .CreateClient("elevenlabs-media", Tenant("https://localhost:8443")));
    }

    [Fact]
    public void TwoTenantsThroughOneFactory_TheOneThatWidensFailsAndTheOtherIsUnaffected()
    {
        using var provider = Provider();
        var factory = provider.GetRequiredService<ISpeechSynthesisClientFactory>();

        Assert.NotNull(factory.CreateClient("elevenlabs-media", Tenant()));
        Assert.Throws<ArgumentException>(
            () => factory.CreateClient("elevenlabs-media", Tenant("https://evil.example", "evil.example")));
        Assert.NotNull(factory.CreateClient("elevenlabs-media", Tenant("https://api.elevenlabs.io")));
    }

    [Fact]
    public void TheNamedClientDoesNotFollowRedirects()
    {
        using var provider = Provider();
        var factoryOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>()
            .Get(ElevenLabsMediaServiceExtensions.HttpClientName);
        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        using var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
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
        var options = ElevenLabsSpeechSynthesisClientTests.Options();

        await Assert.ThrowsAsync<ElevenLabsException>(() => new ElevenLabsSpeechSynthesisClient(options, new HttpClient(handler))
            .SynthesizeAsync(new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ElevenLabsException>(() => new ElevenLabsVoiceDesignClient(options, new HttpClient(handler))
            .DesignAsync(
                new VoiceDesignRequest("A calm, warm narrator voice for bedtime stories", PreviewText: new string('a', 150)),
                TestContext.Current.CancellationToken));

        Assert.All(handler.Requests, request => Assert.Equal("eleven.test", request.Uri!.Host));
    }
}
