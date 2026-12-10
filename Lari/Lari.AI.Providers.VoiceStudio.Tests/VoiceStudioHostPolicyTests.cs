using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Exceptions;
using Lari.AI.Providers.VoiceStudio.Speech;
using Lari.AI.Providers.VoiceStudio.VoiceCloning;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests;

/// <summary>The operator host policy: the tenant picks the base URL only inside it.</summary>
public sealed class VoiceStudioHostPolicyTests
{
    private const string Key = "vs-secret-key-0123456789";

    private static VoiceStudioOptions Build(string baseUrl, VoiceStudioHostPolicy? policy)
        => VoiceStudioConfigReader.Build(new Dictionary<string, string> { ["BaseUrl"] = baseUrl, ["ApiKey"] = Key }, policy);

    private static VoiceStudioHostPolicy Policy(bool loopback = false, params string[] hosts)
        => new() { AllowedBaseHosts = hosts, AllowInsecureLoopback = loopback };

    private static VoiceStudioHostPolicy PrivateNetwork(params string[] hosts)
        => new() { AllowedBaseHosts = hosts, AllowInsecurePrivateNetwork = true };

    [Fact]
    public void TheDefaultPolicyListsNoHostAndDoesNotAllowLoopback()
    {
        var policy = new VoiceStudioHostPolicy();

        Assert.Empty(policy.AllowedBaseHosts);
        Assert.False(policy.AllowInsecureLoopback);
        Assert.False(policy.AllowInsecurePrivateNetwork);
        Assert.Equal("Lari:Providers:VoiceStudio", VoiceStudioHostPolicy.ConfigurationSection);
    }

    [Theory]
    [InlineData("http://localhost:3900")]
    [InlineData("https://voices.example.test")]
    [InlineData("http://127.0.0.1:3900")]
    public void WithoutOperatorConfigurationEveryBaseUrlIsRejected(string baseUrl)
    {
        var withNull = Assert.Throws<ArgumentException>(() => Build(baseUrl, null));
        var withDefault = Assert.Throws<ArgumentException>(() => Build(baseUrl, new VoiceStudioHostPolicy()));

        Assert.DoesNotContain(Key, withNull.Message);
        Assert.DoesNotContain(Key, withDefault.Message);
        Assert.Contains("VoiceStudio", withDefault.Message);
    }

    [Fact]
    public void AListedHttpsHostIsAcceptedByNameAndBySubdomain_AnUnlistedOneIsNot()
    {
        var policy = Policy(false, "example.test");

        Assert.Equal("https://example.test", Build("https://example.test", policy).BaseUrl);
        Assert.Equal("https://voices.example.test/api", Build("https://voices.example.test/api", policy).BaseUrl);
        var rejected = Assert.Throws<ArgumentException>(() => Build("https://evil.test", policy));
        Assert.Contains("evil.test", rejected.Message);
        Assert.DoesNotContain(Key, rejected.Message);
        Assert.Throws<ArgumentException>(() => Build("https://notexample.test", policy));
    }

    [Fact]
    public void PlainHttpIsRejectedForARemoteHostEvenWhenListedAndWithTheLoopbackOptIn()
    {
        var policy = Policy(true, "voices.example.test");

        Assert.Throws<ArgumentException>(() => Build("http://voices.example.test", policy));
    }

    [Fact]
    public void ALoopbackServiceNeedsBothTheExactHostEntryAndTheOptIn()
    {
        Assert.Equal("http://localhost:3900", Build("http://localhost:3900", Policy(true, "localhost")).BaseUrl);
        Assert.Equal("http://127.0.0.1:3900", Build("http://127.0.0.1:3900", Policy(true, "127.0.0.1")).BaseUrl);
        Assert.Equal("http://[::1]:3900", Build("http://[::1]:3900", Policy(true, "::1")).BaseUrl);

        // Listed but no opt-in, opt-in but not listed, and a suffix entry that never covers loopback.
        Assert.Throws<ArgumentException>(() => Build("http://localhost:3900", Policy(false, "localhost")));
        Assert.Throws<ArgumentException>(() => Build("http://localhost:3900", Policy(true, "example.test")));
        Assert.Throws<ArgumentException>(() => Build("http://app.localhost:3900", Policy(true, "localhost")));
        Assert.Throws<ArgumentException>(() => Build("http://127.0.0.1:3900", Policy(true, "0.0.1")));
    }

    [Theory]
    [InlineData("http://172.18.0.1:3900", "172.18.0.1")]
    [InlineData("http://10.0.0.5:3900", "10.0.0.5")]
    [InlineData("http://192.168.1.20:3900/", "192.168.1.20")]
    [InlineData("http://[fd00::1]:3900", "fd00::1")]
    public void APrivateNetworkAddressIsAcceptedOverHttpWhenListedExactlyAndOptedIn(string baseUrl, string host)
    {
        Assert.StartsWith("http://", Build(baseUrl, PrivateNetwork(host)).BaseUrl);

        // Listed but no opt-in, and opt-in but not listed.
        Assert.Throws<ArgumentException>(() => Build(baseUrl, Policy(false, host)));
        Assert.Throws<ArgumentException>(() => Build(baseUrl, PrivateNetwork("192.168.99.99")));
    }

    [Theory]
    [InlineData("http://8.8.8.8:3900", "8.8.8.8")]
    [InlineData("http://172.32.0.1:3900", "172.32.0.1")]
    [InlineData("http://voicestudio:3900", "voicestudio")]
    [InlineData("http://voices.example.test", "voices.example.test")]
    [InlineData("http://[2001:db8::1]:3900", "2001:db8::1")]
    [InlineData("http://localhost:3900", "localhost")]
    public void ThePrivateNetworkOptInNeverCoversAPublicAddressAHostNameOrLoopback(string baseUrl, string host)
    {
        var failure = Assert.Throws<ArgumentException>(() => Build(baseUrl, PrivateNetwork(host)));

        Assert.DoesNotContain(Key, failure.Message);
    }

    [Theory]
    [InlineData("https://user:pass@voices.example.test")]
    [InlineData("https://voices.example.test/?token=1")]
    [InlineData("https://voices.example.test/#frag")]
    [InlineData("ftp://voices.example.test")]
    public void ACredentialedQueryCarryingOrOtherSchemeUrlIsRejectedEvenOnAListedHost(string baseUrl)
    {
        var failure = Assert.Throws<ArgumentException>(() => Build(baseUrl, Policy(false, "voices.example.test")));

        Assert.DoesNotContain("pass", failure.Message);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public void ATenantCannotWidenThePolicyThroughModuleParameters()
    {
        var config = new Dictionary<string, string>
        {
            ["BaseUrl"] = "http://gpu-box:3900",
            ["AllowedHttpHosts"] = "gpu-box",
            ["AllowedBaseHosts"] = "gpu-box",
            ["AllowInsecureLoopback"] = "true"
        };

        Assert.Throws<ArgumentException>(() => VoiceStudioConfigReader.Build(config, Policy(true, "localhost")));
        Assert.Throws<ArgumentException>(() => VoiceStudioConfigReader.Build(
            new Dictionary<string, string> { ["BaseUrl"] = "https://evil.test", ["AllowedBaseHosts"] = "evil.test" },
            Policy(false, "voices.example.test")));
    }

    [Fact]
    public void ARejectedAddressFailsInTheFactoryBeforeAnyRequestCarriesTheKey()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(Support.Audio, "audio/mpeg"));
        var factories = new IHttpClientFactoryStub(handler);
        var config = new Dictionary<string, string> { ["BaseUrl"] = "https://evil.test", ["ApiKey"] = Key };
        var policy = Options.Create(Policy(false, "voices.example.test"));

        Assert.Throws<ArgumentException>(() => new VoiceStudioSpeechSynthesisClientFactory(factories, policy).CreateClient("voicestudio-media", config));
        Assert.Throws<ArgumentException>(() => new VoiceStudioVoiceCloningClientFactory(factories, policy).CreateClient("voicestudio-media", config));

        Assert.Empty(handler.Requests);
        Assert.Equal(0, factories.Created);
    }

    [Fact]
    public async Task AnAcceptedAddressSendsTheKeyOnlyToThatHost()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(Support.Audio, "audio/mpeg"));
        var client = new VoiceStudioSpeechSynthesisClientFactory(
                new IHttpClientFactoryStub(handler), Options.Create(Policy(false, "voices.example.test")))
            .CreateClient("voicestudio-media", new Dictionary<string, string>
            {
                ["BaseUrl"] = "https://voices.example.test", ["ApiKey"] = Key
            });

        await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello", "voice-1"));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("voices.example.test", request.Uri!.Host);
        Assert.Equal($"Bearer {Key}", request.Header("Authorization"));
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task ARedirectIsRefusedAndNeverFollowed(HttpStatusCode status)
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.Host == "voices.example.test"
            ? new HttpResponseMessage(status) { Headers = { Location = new Uri("https://evil.test/steal") } }
            : HttpResponses.Bytes(Support.Audio, "audio/mpeg"));
        var client = Support.Speech(handler, o =>
        {
            o.BaseUrl = "https://voices.example.test";
            o.ApiKey = Key;
        });

        var failure = await Assert.ThrowsAsync<VoiceStudioException>(
            () => client.SynthesizeAsync(new SpeechSynthesisRequest("Hello", "voice-1")));

        Assert.Equal(status, failure.StatusCode);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.DoesNotContain("evil.test", failure.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARedirectOnTheProfileListIsRefusedToo()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://evil.test/profiles") }
        });
        var client = Support.Cloning(handler, o => o.BaseUrl = "https://voices.example.test");

        await Assert.ThrowsAsync<VoiceStudioException>(() => client.ListProfilesAsync());

        Assert.Single(handler.Requests);
    }

    [Fact]
    public void ThePolicyBindsFromConfigurationAsACommaSeparatedValue()
    {
        var policy = ResolvePolicy(new Dictionary<string, string?>
        {
            ["Lari:Providers:VoiceStudio:AllowedBaseHosts"] = "localhost, voices.example.test",
            ["Lari:Providers:VoiceStudio:AllowInsecureLoopback"] = "true",
            ["Lari:Providers:VoiceStudio:AllowInsecurePrivateNetwork"] = "true"
        });

        Assert.Equal(["localhost", "voices.example.test"], policy.AllowedBaseHosts);
        Assert.True(policy.AllowInsecureLoopback);
        Assert.True(policy.AllowInsecurePrivateNetwork);
    }

    [Fact]
    public void ThePolicyBindsFromIndexedConfigurationChildren()
    {
        var policy = ResolvePolicy(new Dictionary<string, string?>
        {
            ["Lari:Providers:VoiceStudio:AllowedBaseHosts:0"] = "voices.example.test",
            ["Lari:Providers:VoiceStudio:AllowedBaseHosts:1"] = "gpu.example.test"
        });

        Assert.Equal(["voices.example.test", "gpu.example.test"], policy.AllowedBaseHosts);
        Assert.False(policy.AllowInsecureLoopback);
    }

    [Fact]
    public void WithoutConfigurationTheResolvedPolicyIsTheClosedDefault()
    {
        var empty = ResolvePolicy(new Dictionary<string, string?>());

        Assert.Empty(empty.AllowedBaseHosts);
        Assert.False(empty.AllowInsecureLoopback);
        Assert.False(empty.AllowInsecurePrivateNetwork);

        var services = new ServiceCollection();
        services.AddVoiceStudio();
        using var provider = services.BuildServiceProvider();
        var noConfiguration = provider.GetRequiredService<IOptions<VoiceStudioHostPolicy>>().Value;
        Assert.Empty(noConfiguration.AllowedBaseHosts);
        Assert.False(noConfiguration.AllowInsecureLoopback);
    }

    [Fact]
    public void ARegisteredFactoryUsesTheConfiguredPolicy()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Providers:VoiceStudio:AllowedBaseHosts"] = "localhost",
            ["Lari:Providers:VoiceStudio:AllowInsecureLoopback"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddVoiceStudio();
        using var provider = services.BuildServiceProvider();
        var speech = provider.GetRequiredService<Lari.AI.Core.Generation.Ports.ISpeechSynthesisClientFactory>();

        Assert.NotNull(speech.CreateClient("voicestudio-media", new Dictionary<string, string>()));
        Assert.Throws<ArgumentException>(() => speech.CreateClient(
            "voicestudio-media", new Dictionary<string, string> { ["BaseUrl"] = "https://evil.test" }));
    }

    private static VoiceStudioHostPolicy ResolvePolicy(Dictionary<string, string?> values)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddVoiceStudio();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<VoiceStudioHostPolicy>>().Value;
    }

    private sealed class IHttpClientFactoryStub(HttpMessageHandler handler) : IHttpClientFactory
    {
        public int Created { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Created++;
            return new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }
}
