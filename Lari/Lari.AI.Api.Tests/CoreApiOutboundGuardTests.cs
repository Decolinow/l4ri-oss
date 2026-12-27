using System.Net;
using System.Net.Sockets;
using System.Text;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The address guard of outbound tool calls, checked on the composition the API host really builds when another of its
/// registrations (here an HTTP status probe) added an <see cref="HttpClient"/> before the tooling services.
/// </summary>
public sealed class CoreApiOutboundGuardTests
{
    private const string Secret = "internal-only-answer";

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("localhost")]
    public async Task FetchUrlContent_DoesNotReachALoopbackService(string host)
    {
        using var target = new LoopbackService();
        await using var factory = HostWithAnEarlierHttpClient();
        using var client = factory.CreateClient();
        Assert.NotNull(factory.Services.GetService<HttpClient>());

        var invoker = factory.Services.GetRequiredService<IToolInvoker>();
        var outcome = await Capture(invoker, new ToolInvocationContext(
            "call-1", "fetch_url_content", $$"""{"url":"http://{{host}}:{{target.Port}}/health"}""", AgentRunId.Create(), "default"));

        Assert.DoesNotContain(Secret, outcome, StringComparison.Ordinal);
        Assert.Equal(0, target.Connections);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[::ffff:127.0.0.1]")]
    public async Task ManagedApiTool_DoesNotReachALoopbackService(string host)
    {
        using var target = new LoopbackService();
        await using var factory = HostWithAnEarlierHttpClient();
        using var client = factory.CreateClient();
        var tool = await factory.Services.GetRequiredService<IIntegrationManagementService>().CreateApiToolAsync(
            "default",
            new SaveApiToolCommand(
                "Internal health",
                "Reads a health endpoint.",
                "GET",
                $"http://{host}:{target.Port}/health",
                null,
                "application/json",
                new Dictionary<string, string>(),
                [],
                true,
                ToolRisk.ReadOnly,
                false,
                [],
                [LariPermissions.ToolsExecute],
                10),
            cancellationToken: TestContext.Current.CancellationToken);

        var invoker = factory.Services.GetRequiredService<ManagedToolInvoker>();
        var outcome = await Capture(invoker, new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), "default"));

        Assert.DoesNotContain(Secret, outcome, StringComparison.Ordinal);
        Assert.Equal(0, target.Connections);
    }

    private static CoreApiFactory HostWithAnEarlierHttpClient() => new()
    {
        Settings = new Dictionary<string, string?> { ["System:Status:Probes:PrometheusUrl"] = "http://127.0.0.1:9" }
    };

    // The refusal reaches the caller as an error result or as an exception; neither may carry the answer of the service.
    private static async Task<string> Capture(IToolInvoker invoker, ToolInvocationContext context)
    {
        try
        {
            return (await invoker.InvokeAsync(context, TestContext.Current.CancellationToken)).Response;
        }
        catch (Exception exception) when (exception is HttpRequestException or ToolExecutionException)
        {
            return exception.Message;
        }
    }

    private sealed class LoopbackService : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _connections;

        public LoopbackService()
        {
            _listener.Start();
            _ = Task.Run(AnswerAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Connections => Volatile.Read(ref _connections);

        public void Dispose() => _listener.Stop();

        private async Task AnswerAsync()
        {
            try
            {
                while (true)
                {
                    using var connection = await _listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref _connections);
                    var stream = connection.GetStream();
                    _ = await stream.ReadAsync(new byte[4096]);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {Secret.Length}\r\nConnection: close\r\n\r\n{Secret}"));
                }
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or IOException or InvalidOperationException)
            {
            }
        }
    }
}
