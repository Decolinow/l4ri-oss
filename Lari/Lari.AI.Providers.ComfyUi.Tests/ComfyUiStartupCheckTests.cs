using System.Net;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Media;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiStartupCheckTests
{
    private const string Stats = """
        {"system":{"comfyui_version":"0.3.60","pytorch_version":"2.13.0+cu130"},"devices":[{"name":"RTX 5080","vram_total":17179869184,"vram_free":16106127360}]}
        """;

    private static FakeComfyServer Server(bool requireToken = true, bool extension = true, string[]? missingNodes = null, string[]? checkpoints = null)
    {
        var server = new FakeComfyServer();
        server.Override = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (requireToken && request.Headers.Authorization?.Parameter != Token)
            {
                return HttpResponses.Status(HttpStatusCode.Unauthorized);
            }

            if (path == "/system_stats")
            {
                return HttpResponses.Json(HttpStatusCode.OK, Stats);
            }

            if (path.StartsWith("/object_info/", StringComparison.Ordinal))
            {
                var node = path["/object_info/".Length..];
                if (missingNodes?.Contains(node) == true)
                {
                    return HttpResponses.Json(HttpStatusCode.OK, "{}");
                }

                var names = string.Join(",", (checkpoints ?? [Checkpoint]).Select(c => $"\"{c}\""));
                return HttpResponses.Json(
                    HttpStatusCode.OK, "{\"" + node + "\":{\"input\":{\"required\":{\"ckpt_name\":[[" + names + "]]}}}}");
            }

            if (path.StartsWith("/lari/references/", StringComparison.Ordinal))
            {
                return extension ? HttpResponses.Json(HttpStatusCode.OK, """{"deleted":false,"active":false}""") : HttpResponses.Status(HttpStatusCode.NotFound);
            }

            return null;
        };
        return server;
    }

    private static Task<ComfyUiStartupReport> Run(FakeComfyServer server, ComfyUiOptions? options = null)
        => ComfyUiStartupCheck.RunAsync(
            options ?? Options(), Policy(p => p.AllowedBaseUrls = [BaseUrl]), new HttpClient(server.Handler), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AHealthyServer_PassesAndReportsVersionsAndMemory()
    {
        var report = await Run(Server());

        Assert.True(report.Ok, string.Join("; ", report.Items.Where(i => !i.Ok).Select(i => i.Detail)));
        Assert.Equal("0.3.60", report.ComfyUiVersion);
        Assert.Equal("2.13.0+cu130", report.PyTorchVersion);
        Assert.Equal("RTX 5080", report.DeviceName);
        Assert.Equal(16106127360, report.VramFreeBytes);
        Assert.Contains(report.Items, item => item is { Name: "token", Ok: true });
    }

    [Fact]
    public async Task AServerThatAnswersWithoutAToken_FailsTheTokenCheck()
    {
        var report = await Run(Server(requireToken: false));

        Assert.Contains(report.Items, item => item is { Name: "token", Ok: false });
        Assert.False(report.Ok);
    }

    [Fact]
    public async Task AMissingExtensionNodeAndCheckpoint_AreNamed()
    {
        var report = await Run(Server(extension: false, missingNodes: ["LoraLoader", "KSampler"], checkpoints: ["other.safetensors"]));

        Assert.Contains(report.Items, item => item is { Name: "extension", Ok: false });
        Assert.Contains(report.Items, item => item.Name == "nodes" && item.Detail.Contains("KSampler", StringComparison.Ordinal) && !item.Ok);
        Assert.DoesNotContain(report.Items, item => item.Detail.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACheckpointThatTheServerDoesNotList_FailsTheCheckpointCheck()
    {
        var report = await Run(Server(checkpoints: ["other.safetensors"]));

        Assert.Contains(report.Items, item => item is { Name: "checkpoint", Ok: false });
    }

    [Fact]
    public async Task AnUnreachableServer_ReportsOnlyThatAndNeverThrows()
    {
        var server = new FakeComfyServer { Override = _ => HttpResponses.Status(HttpStatusCode.ServiceUnavailable) };

        var report = await Run(server);

        var item = Assert.Single(report.Items);
        Assert.Equal("reachable", item.Name);
        Assert.False(report.Ok);
    }

    [Fact]
    public async Task NoNodeOrQueueRequestIsASubmit()
    {
        var server = Server();

        await Run(server);

        Assert.Empty(server.Posts("/prompt"));
        Assert.Empty(server.Posts("/queue"));
    }
}
