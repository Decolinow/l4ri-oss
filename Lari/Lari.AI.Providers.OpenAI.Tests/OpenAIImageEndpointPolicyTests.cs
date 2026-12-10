using System.Diagnostics;
using System.Net;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Image;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

/// <summary>Key fallback, per-call deadline, endpoint policy and redirect handling of the tenant-aware image factory.</summary>
public sealed class OpenAIImageEndpointPolicyTests
{
    private const string OkBody = """{"data":[{"b64_json":"aGVsbG8="}]}""";

    private static Dictionary<string, string> Tenant(string? apiKey = "tenant-key", string? baseUrl = null, string? hosts = null, string? timeout = null)
    {
        var config = new Dictionary<string, string>();
        if (apiKey is not null)
        {
            config["ApiKey"] = apiKey;
        }

        if (baseUrl is not null)
        {
            config["BaseUrl"] = baseUrl;
        }

        if (hosts is not null)
        {
            config["AllowedBaseHosts"] = hosts;
        }

        if (timeout is not null)
        {
            config["TimeoutSeconds"] = timeout;
        }

        return config;
    }

    private static ServiceProvider Provider(params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());
        services.AddOpenAIMediaGeneration();
        return services.BuildServiceProvider();
    }

    private static OpenAIImageGenerationClientFactory Factory(
        StubHandler handler, OpenAIOptions? hostOptions = null, OpenAIImageHostPolicy? policy = null)
        => new(new StubHttpClientFactory(handler), Options.Create(hostOptions ?? new OpenAIOptions()), Options.Create(policy ?? new OpenAIImageHostPolicy()));

    private static Task<ImageGenerationResult> Generate(IImageGenerationClient client)
        => client.GenerateAsync(new ImageGenerationRequest("red bicycle", []), TestContext.Current.CancellationToken);

    private static HttpResponseMessage Ok()
        => new(HttpStatusCode.OK) { Content = new StringContent(OkBody, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task WithOnlyTheHostOptionsKey_ATenantClientSendsThatKey()
    {
        var handler = new StubHandler(_ => Ok());
        var factory = Factory(handler, new OpenAIOptions { ApiKey = "env-key" });

        await Generate(factory.CreateClient("openai-media", Tenant(apiKey: null)));

        Assert.Equal("env-key", handler.AuthorizationParameter);
    }

    [Fact]
    public async Task ATenantKey_WinsOverTheHostOptionsFallback()
    {
        var handler = new StubHandler(_ => Ok());
        var factory = Factory(handler, new OpenAIOptions { ApiKey = "env-key" });

        await Generate(factory.CreateClient("openai-media", Tenant("tenant-key")));

        Assert.Equal("tenant-key", handler.AuthorizationParameter);
    }

    [Fact]
    public void WithoutAnyKey_TheFactoryRefusesToBuildAClient()
    {
        var factory = Factory(new StubHandler(_ => Ok()));

        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("openai-media", Tenant(apiKey: null)));
        Assert.Throws<Lari.AI.Core.Shared.Errors.LariException>(() => factory.CreateClient("openai-media", Tenant(apiKey: "  ")));
    }

    [Fact]
    public void TheHostOptionsKey_ComesFromTheModuleKeyBeforeOpenAiApiKey()
    {
        using var both = Provider(("Modules:openai-media:ApiKey", "module-key"), ("OPENAI_API_KEY", "env-key"));
        using var envOnly = Provider(("OPENAI_API_KEY", "env-key"));

        Assert.Equal("module-key", both.GetRequiredService<IOptions<OpenAIOptions>>().Value.ApiKey);
        Assert.Equal("env-key", envOnly.GetRequiredService<IOptions<OpenAIOptions>>().Value.ApiKey);
    }

    [Fact]
    public void Composition_WithOpenAiApiKeyOnly_CreatesATenantClientWithoutATenantKey()
    {
        using var provider = Provider(("OPENAI_API_KEY", "env-key"));
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();

        Assert.NotNull(factory.CreateClient("openai-media", Tenant(apiKey: null)));
        Assert.Contains(provider.GetRequiredService<ModuleDescriptor>().Parameters, p => p.Name == "AllowedBaseHosts");
    }

    [Fact]
    public async Task ATenantTimeout_EndsASlowCallWithATimeoutException()
    {
        var handler = new StubHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Ok();
        });
        var client = Factory(handler).CreateClient("openai-media", Tenant(timeout: "1"));

        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => Generate(client));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"The call took {clock.Elapsed}.");
    }

    [Fact]
    public async Task ACallerCancellation_StaysACancellation()
    {
        var handler = new StubHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Ok();
        });
        var client = Factory(handler).CreateClient("openai-media", Tenant());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GenerateAsync(new ImageGenerationRequest("red bicycle", []), cancellation.Token));
    }

    [Fact]
    public void ATenantTimeout_IsCappedByTheHostCeilingAndDefaultsToTheHostValue()
    {
        var policy = new OpenAIImageHostPolicy { MaxTimeoutSeconds = 10 };

        Assert.Equal(10, OpenAIImageGenerationClientFactory.BuildOptions(Tenant(timeout: "999"), null, policy).TimeoutSeconds);
        Assert.Equal(7, OpenAIImageGenerationClientFactory.BuildOptions(Tenant(timeout: "7"), null, policy).TimeoutSeconds);
        Assert.Equal(180, OpenAIImageGenerationClientFactory.BuildOptions(Tenant(), null, new OpenAIImageHostPolicy()).TimeoutSeconds);
        Assert.Equal(60, OpenAIImageGenerationClientFactory.BuildOptions(Tenant(), new OpenAIOptions { TimeoutSeconds = 60 }, new OpenAIImageHostPolicy()).TimeoutSeconds);
        Assert.Equal(10, OpenAIImageGenerationClientFactory.BuildOptions(Tenant(), null, policy).TimeoutSeconds);
    }

    [Fact]
    public void WithNothingConfigured_TheDefaultsApply()
    {
        var options = OpenAIImageGenerationClientFactory.BuildOptions(Tenant());

        Assert.Equal("https://api.openai.com/v1", options.BaseUrl);
        Assert.Equal("gpt-image-2.6-flare", options.ImageModel);
        Assert.Equal(180, options.TimeoutSeconds);
    }

    [Theory]
    [InlineData("http://api.openai.com/v1")]
    [InlineData("https://evil.example/v1")]
    [InlineData("https://api.openai.com.evil.example/v1")]
    [InlineData("https://notapi.openai.com.example/v1")]
    [InlineData("https://169.254.169.254/v1")]
    [InlineData("https://localhost/v1")]
    [InlineData("https://user:pw@api.openai.com/v1")]
    [InlineData("api.openai.com/v1")]
    public void ATenantBaseUrlOutsideTheOperatorList_IsRejectedBeforeAnyRequest(string baseUrl)
    {
        var handler = new StubHandler(_ => Ok());
        var factory = Factory(handler);

        var exception = Assert.Throws<ArgumentException>(() => factory.CreateClient("openai-media", Tenant(baseUrl: baseUrl)));

        Assert.DoesNotContain("tenant-key", exception.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1")]
    [InlineData("https://api.openai.com")]
    public void TheDefaultEndpoints_Work(string baseUrl)
        => Assert.NotNull(Factory(new StubHandler(_ => Ok())).CreateClient("openai-media", Tenant(baseUrl: baseUrl)));

    [Fact]
    public void AnOperatorListedGatewayWorks_AndATenantCanOnlyNarrowTheList()
    {
        var policy = new OpenAIImageHostPolicy { AllowedBaseHosts = ["gateway.example.com"] };
        var factory = Factory(new StubHandler(_ => Ok()), policy: policy);

        Assert.NotNull(factory.CreateClient("openai-media", Tenant(baseUrl: "https://gateway.example.com/v1")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient(
            "openai-media", Tenant(baseUrl: "https://other.example/v1", hosts: "other.example")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient(
            "openai-media", Tenant(baseUrl: "https://gateway.example.com/v1", hosts: "other.example")));
        Assert.NotNull(factory.CreateClient(
            "openai-media", Tenant(baseUrl: "https://eu.gateway.example.com/v1", hosts: "eu.gateway.example.com")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("openai-media", Tenant(baseUrl: "https://api.openai.com/v1")));
    }

    [Fact]
    public void TheOperatorList_IsReadFromHostConfiguration()
    {
        using var provider = Provider(("Lari:Providers:OpenAIImage:AllowedBaseHosts", "gateway.example.com"), ("Lari:Providers:OpenAIImage:MaxTimeoutSeconds", "30"));
        var policy = provider.GetRequiredService<IOptions<OpenAIImageHostPolicy>>().Value;
        var factory = provider.GetRequiredService<IImageGenerationClientFactory>();

        Assert.Equal(["gateway.example.com"], policy.AllowedBaseHosts);
        Assert.Equal(30, policy.MaxTimeoutSeconds);
        Assert.NotNull(factory.CreateClient("openai-media", Tenant(baseUrl: "https://gateway.example.com/v1")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("openai-media", Tenant(baseUrl: "https://api.openai.com/v1")));
    }

    [Fact]
    public void TwoTenantsThroughOneFactory_TheUnlistedHostFailsAndTheOtherIsUnaffected()
    {
        var policy = new OpenAIImageHostPolicy { AllowedBaseHosts = ["api.openai.com", "gateway.example.com"] };
        var factory = Factory(new StubHandler(_ => Ok()), policy: policy);

        Assert.NotNull(factory.CreateClient("openai-media", Tenant("key-a", "https://gateway.example.com/v1")));
        Assert.Throws<ArgumentException>(() => factory.CreateClient("openai-media", Tenant("key-b", "https://unlisted.example/v1")));
        Assert.NotNull(factory.CreateClient("openai-media", Tenant("key-a", "https://gateway.example.com/v1")));
    }

    [Fact]
    public void TheNamedClientDoesNotFollowRedirectsAndHasNoClientTimeout()
    {
        using var provider = Provider();
        var factoryOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>()
            .Get(OpenAIMediaServiceExtensions.ImageHttpClientName);
        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        using var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(Timeout.InfiniteTimeSpan, provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(OpenAIMediaServiceExtensions.ImageHttpClientName).Timeout);
    }

    [Fact]
    public async Task ARedirectAnswer_IsAFailureAndNoSecondRequestIsMade()
    {
        var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return response;
        });
        var client = Factory(handler).CreateClient("openai-media", Tenant());

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => Generate(client));

        Assert.Contains("302", exception.Message);
        Assert.DoesNotContain("tenant-key", exception.Message);
        Assert.Single(handler.Requests);
        Assert.Equal("api.openai.com", handler.Requests[0].RequestUri!.Host);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this((request, _) => Task.FromResult(responder(request)))
        {
        }

        public List<HttpRequestMessage> Requests { get; } = [];
        public string? AuthorizationParameter { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            return await responder(request, cancellationToken);
        }
    }
}
