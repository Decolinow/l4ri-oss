using System.Net;
using System.Net.Sockets;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Testing.Http;
using Lari.AI.Providers.ComfyUi.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

/// <summary>
/// The opt-in host allow-list <c>Lari:Providers:ComfyUi:PrivateHostNames</c>: it lets plain http reach an in-cluster
/// Service name (which has dots and so is not a one-label name) and nothing else.
/// </summary>
public sealed class ComfyUiPrivateHostNamesTests
{
    private const string Service = "comfyui.media.svc";
    private const string ServiceUrl = "http://" + Service + ":8188";

    private static ServiceProvider BuildProvider(params (string Key, string Value)[] settings)
    {
        var data = new Dictionary<string, string?>
        {
            ["Lari:Providers:ComfyUi:AllowedBaseUrls"] = ServiceUrl,
            ["Lari:Providers:ComfyUi:AllowedCheckpoints"] = Checkpoint
        };
        foreach (var (key, value) in settings)
        {
            data[key] = value;
        }

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(data).Build());
        services.AddComfyUi();
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string> TenantConfig(string baseUrl) => new()
    {
        ["BaseUrl"] = baseUrl,
        ["WorkflowTemplate"] = FixtureFile.ReadText("workflow-sdxl.json"),
        ["Checkpoint"] = Checkpoint
    };

    private static IImageGenerationClient Create(ServiceProvider provider, string baseUrl)
        => provider.GetServices<IImageGenerationClientFactory>().Single().CreateClient("comfyui-media", TenantConfig(baseUrl));

    [Fact]
    public void ByDefault_AnInClusterServiceNameIsRefusedOverHttp()
    {
        using var provider = BuildProvider();

        var failure = Assert.Throws<LariException>(() => Create(provider, ServiceUrl));

        Assert.Contains("Plain http", failure.Message);
        Assert.Empty(provider.GetRequiredService<IOptions<ComfyUiHostPolicy>>().Value.PrivateHostNames);
    }

    [Fact]
    public void AListedName_IsAcceptedOverHttp_WhenItIsAlsoOnTheBaseUrlAllowlist()
    {
        using var provider = BuildProvider(("Lari:Providers:ComfyUi:PrivateHostNames", Service));

        Assert.IsType<ComfyUiImageGenerationClient>(Create(provider, ServiceUrl));
        Assert.IsType<ComfyUiImageGenerationClient>(Create(provider, "http://COMFYUI.media.svc.:8188/"));
    }

    [Fact]
    public void AListedName_StillNeedsTheBaseUrlAllowlist_AndItsPort()
    {
        using var provider = BuildProvider(("Lari:Providers:ComfyUi:PrivateHostNames", Service));

        var wrongPort = Assert.Throws<LariException>(() => Create(provider, "http://" + Service + ":9999"));

        Assert.Contains("allowlist", wrongPort.Message);
    }

    [Theory]
    [InlineData("http://other-comfyui.lari.svc:8188")]
    [InlineData("http://evil.comfyui.media.svc:8188")]
    [InlineData("http://comfyui.media.svc.evil.example:8188")]
    [InlineData("http://comfyui.media:8188")]
    public void AnUnlistedName_IsRefusedOverHttp_EvenWhenItIsOnTheBaseUrlAllowlist(string url)
    {
        using var provider = BuildProvider(
            ("Lari:Providers:ComfyUi:PrivateHostNames", Service),
            ("Lari:Providers:ComfyUi:AllowedBaseUrls", ServiceUrl + "," + url));

        var failure = Assert.Throws<LariException>(() => Create(provider, url));

        Assert.Contains("Plain http", failure.Message);
    }

    [Theory]
    [InlineData("*.lari.svc")]
    [InlineData("comfyui.*")]
    [InlineData("10.43.0.5")]
    [InlineData("[::1]")]
    [InlineData("comfyui.media.svc:8188")]
    [InlineData("http://comfyui.media.svc")]
    [InlineData("comfyui.media.svc/")]
    [InlineData("metadata.google.internal")]
    public void AnInvalidEntry_IsRejectedLoudly(string entry)
    {
        using var provider = BuildProvider(("Lari:Providers:ComfyUi:PrivateHostNames", entry));

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOptions<ComfyUiHostPolicy>>().Value);
    }

    [Fact]
    public void AListedMetadataStyleName_IsNeverAllowed()
    {
        var policy = new ComfyUiHostPolicy { AllowedBaseUrls = ["http://metadata:80"], PrivateHostNames = ["metadata"] };

        Assert.False(ComfyUiBaseUrl.TryParse("http://metadata:80", out _, out _, ["metadata"]));
        Assert.Throws<LariException>(() => ComfyUiImageGenerationClientFactory.EnsureAllowed("http://metadata:80", policy));
    }

    [Fact]
    public void TheParserDefault_IsUnchanged()
    {
        Assert.False(ComfyUiBaseUrl.TryParse(ServiceUrl, out _, out var error));
        Assert.Contains("Plain http", error);
        Assert.False(ComfyUiBaseUrl.TryParse(ServiceUrl, out _, out _, []));
        Assert.True(ComfyUiBaseUrl.TryParse(ServiceUrl, out var uri, out _, [Service]));
        Assert.Equal(ServiceUrl + "/", uri!.AbsoluteUri);
    }

    [Fact]
    public void WithoutAList_TheHandlerIsTheOldOne_WithNoConnectCallback()
    {
        using var handler = ComfyUiHttpHandler.Create([]);

        Assert.Null(handler.ConnectCallback);
        Assert.False(handler.AllowAutoRedirect);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("93.184.216.34")]
    [InlineData("169.254.169.254")]
    [InlineData("100.100.100.200")]
    [InlineData("2606:4700:4700::1111")]
    public async Task AListedName_ResolvingToANonPrivateAddress_IsRefused(string address)
    {
        using var handler = ComfyUiHttpHandler.Create([Service], (_, _) => Task.FromResult(new[] { IPAddress.Parse(address) }));
        using var client = new HttpClient(handler);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(ServiceUrl + "/system_stats"));

        Assert.Contains("disallowed", failure.ToString());
    }

    [Fact]
    public async Task AListedName_ResolvingToAPrivateAndAPublicAddress_IsRefused()
    {
        using var handler = ComfyUiHttpHandler.Create(
            [Service], (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.43.1.2"), IPAddress.Parse("8.8.8.8") }));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(ServiceUrl + "/system_stats"));
    }

    [Fact]
    public async Task AListedName_ResolvingToAPrivateAddress_Connects()
    {
        using var server = LoopbackServer.Start(_ => "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        using var handler = ComfyUiHttpHandler.Create([Service], (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        using var client = new HttpClient(handler);

        var response = await client.GetAsync($"http://{Service}:{server.Port}/system_stats");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AUnlistedHost_IsNotResolvedByTheGuard_AndKeepsTheOldBehaviour()
    {
        var resolved = new List<string>();
        using var server = LoopbackServer.Start(_ => "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        using var handler = ComfyUiHttpHandler.Create(
            [Service], (host, _) => { resolved.Add(host); return Task.FromResult(new[] { IPAddress.Loopback }); });
        using var client = new HttpClient(handler);

        var response = await client.GetAsync($"http://127.0.0.1:{server.Port}/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(resolved);
    }

    [Fact]
    public async Task ARedirect_FromAListedName_IsNotFollowed()
    {
        using var server = LoopbackServer.Start(
            _ => "HTTP/1.1 302 Found\r\nLocation: http://169.254.169.254/latest/meta-data\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        using var handler = ComfyUiHttpHandler.Create([Service], (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        using var client = new HttpClient(handler);

        var response = await client.GetAsync($"http://{Service}:{server.Port}/view");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(1, server.Requests);
    }

    private sealed class LoopbackServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private int _requests;

        private LoopbackServer(Func<string, string> respond)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    try
                    {
                        using var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                        var stream = tcp.GetStream();
                        var buffer = new byte[4096];
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        Interlocked.Increment(ref _requests);
                        var text = respond(Encoding.ASCII.GetString(buffer, 0, read));
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), _stop.Token);
                    }
                    catch (Exception) when (_stop.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (IOException)
                    {
                    }
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Requests => Volatile.Read(ref _requests);

        public static LoopbackServer Start(Func<string, string> respond) => new(respond);

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
