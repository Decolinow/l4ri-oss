using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.DependencyInjection;

public sealed class WhatsAppGraphEndpointTests
{
    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        settings.TryAdd("Modules:whatsapp:AccessToken", "token-abc");
        settings.TryAdd("Modules:whatsapp:PhoneNumberId", "1234");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddWhatsApp(configuration)
            .BuildServiceProvider();
    }

    private static HttpClient TypedHttpClient(ServiceProvider provider)
        => provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(WhatsAppCloudApiClient));

    [Fact]
    public void Defaults_KeepTheGraphHostAndFifteenSecondTimeout()
    {
        using var provider = Build([]);

        using var client = TypedHttpClient(provider);

        Assert.Equal("https://graph.facebook.com/", client.BaseAddress!.ToString());
        Assert.Equal(TimeSpan.FromSeconds(15), client.Timeout);
        var options = provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value;
        Assert.Equal("https://graph.facebook.com/", options.GraphApiBaseUrl);
        Assert.Equal(15, options.RequestTimeoutSeconds);
    }

    [Fact]
    public void ModuleConfiguration_BindsBaseUrlAndTimeout()
    {
        using var provider = Build(new()
        {
            ["Modules:whatsapp:GraphApiBaseUrl"] = "https://eu.graph.facebook.com/gateway",
            ["Modules:whatsapp:RequestTimeoutSeconds"] = "120",
        });

        using var client = TypedHttpClient(provider);

        Assert.Equal("https://eu.graph.facebook.com/gateway/", client.BaseAddress!.ToString());
        Assert.Equal(TimeSpan.FromSeconds(120), client.Timeout);
    }

    [Fact]
    public void EnvironmentFallback_BindsBaseUrlAndTimeout()
    {
        using var provider = Build(new()
        {
            ["WHATSAPP_GRAPH_API_BASE_URL"] = "https://proxy.example.test/",
            ["WHATSAPP_REQUEST_TIMEOUT_SECONDS"] = "45",
            ["Lari:Providers:WhatsApp:AllowedBaseHosts"] = "example.test",
        });

        using var client = TypedHttpClient(provider);

        Assert.Equal("https://proxy.example.test/", client.BaseAddress!.ToString());
        Assert.Equal(TimeSpan.FromSeconds(45), client.Timeout);
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("http://graph.facebook.com/")]
    [InlineData("https://user:pass@graph.facebook.com/")]
    [InlineData("https://graph.facebook.com/?x=1")]
    [InlineData("http://127.0.0.1:5000/")]
    [InlineData("https://127.0.0.1:5000/")]
    public void RejectedBaseUrl_FailsClientCreationAndStartupValidation_WithoutNamingTheToken(string baseUrl)
    {
        using var provider = Build(new() { ["Modules:whatsapp:GraphApiBaseUrl"] = baseUrl });

        var creation = Assert.ThrowsAny<Exception>(() => TypedHttpClient(provider));
        Assert.DoesNotContain("token-abc", creation.Message);

        var validation = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value);
        Assert.Contains("WhatsApp BaseUrl", validation.Message);
        Assert.DoesNotContain("token-abc", validation.Message);
    }

    [Fact]
    public void LoopbackWithoutTheOperatorOptIn_IsRejected()
    {
        using var provider = Build(new() { ["Modules:whatsapp:GraphApiBaseUrl"] = "http://localhost:5099/" });

        Assert.ThrowsAny<Exception>(() => TypedHttpClient(provider));
    }

    [Fact]
    public void LoopbackWithTheOperatorOptIn_RequiresTheExactHostToBeListed()
    {
        using var unlisted = Build(new()
        {
            ["Modules:whatsapp:GraphApiBaseUrl"] = "http://localhost:5099/",
            ["Lari:Providers:WhatsApp:AllowInsecureLoopback"] = "true",
        });

        Assert.ThrowsAny<Exception>(() => TypedHttpClient(unlisted));
    }

    [Fact]
    public void LoopbackWithTheOperatorOptIn_IsAccepted_ButAForeignHostStillIsNot()
    {
        using var local = Build(new()
        {
            ["Modules:whatsapp:GraphApiBaseUrl"] = "http://localhost:5099/",
            ["Lari:Providers:WhatsApp:AllowInsecureLoopback"] = "true",
            ["Lari:Providers:WhatsApp:AllowedBaseHosts"] = "graph.facebook.com,127.0.0.1,localhost",
        });
        using var client = TypedHttpClient(local);
        Assert.Equal("http://localhost:5099/", client.BaseAddress!.ToString());

        using var foreign = Build(new()
        {
            ["Modules:whatsapp:GraphApiBaseUrl"] = "http://evil.example/",
            ["Lari:Providers:WhatsApp:AllowInsecureLoopback"] = "true",
            ["Lari:Providers:WhatsApp:AllowedBaseHosts"] = "graph.facebook.com,127.0.0.1,localhost",
        });
        Assert.ThrowsAny<Exception>(() => TypedHttpClient(foreign));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("301")]
    public void TimeoutOutsideTheBounds_FailsValidation(string seconds)
    {
        using var provider = Build(new() { ["Modules:whatsapp:RequestTimeoutSeconds"] = seconds });

        var validation = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<WhatsAppOptions>>().Value);
        Assert.Contains("RequestTimeoutSeconds", validation.Message);
        Assert.ThrowsAny<Exception>(() => TypedHttpClient(provider));
    }

    [Fact]
    public async Task TypedClient_RoutesToTheConfiguredLocalFake_AndSendsTheTokenOnlyThere()
    {
        var requests = new List<(string Path, string? Authorization)>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/{**path}", (HttpContext context) =>
        {
            requests.Add((context.Request.Path.Value!, context.Request.Headers.Authorization.ToString()));
            return Results.Text("""{"messaging_product":"whatsapp","messages":[{"id":"wamid.fake"}]}""", "application/json");
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        using var provider = Build(new()
        {
            ["Modules:whatsapp:GraphApiBaseUrl"] = address,
            ["Lari:Providers:WhatsApp:AllowInsecureLoopback"] = "true",
            ["Lari:Providers:WhatsApp:AllowedBaseHosts"] = "graph.facebook.com,127.0.0.1,localhost",
        });
        var client = provider.GetRequiredService<WhatsAppCloudApiClient>();

        var response = await client.SendTextAsync("15551234567", "hi", null, TestContext.Current.CancellationToken);

        Assert.Equal("wamid.fake", response.Messages![0].Id);
        var request = Assert.Single(requests);
        Assert.Equal("/v23.0/1234/messages", request.Path);
        Assert.Equal("Bearer token-abc", request.Authorization);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RejectedHost_NeverReachesTheFakeServer()
    {
        var hits = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/{**path}", () => { hits++; return Results.Ok(); });
        await app.StartAsync(TestContext.Current.CancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        using var provider = Build(new() { ["Modules:whatsapp:GraphApiBaseUrl"] = address });

        Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<WhatsAppCloudApiClient>());
        Assert.Equal(0, hits);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }
}
