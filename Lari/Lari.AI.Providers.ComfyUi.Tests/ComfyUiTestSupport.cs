using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Testing.Http;

namespace Lari.AI.Providers.ComfyUi.Tests;

internal static class ComfyUiTestSupport
{
    public const string BaseUrl = "http://127.0.0.1:8188";
    public const string Token = "proxy-token-123";
    public const string Checkpoint = "sd_xl_base_1.0.safetensors";

    /// <summary>Scope fingerprint the default test client requires in durable handles.</summary>
    public static string ScopeFingerprint { get; } = new FakeComfyServer().Client().ScopeFingerprint;

    /// <summary>A valid UUID prompt id used by scripted queue/history responses.</summary>
    public static string Job { get; } = "11111111-2222-4333-8444-555555555555";

    public static GenerationJobHandle Handle(string? id = null, bool hasReference = false)
    {
        var data = new Dictionary<string, string> { ["scope_fingerprint"] = ScopeFingerprint };
        if (hasReference)
        {
            data["has_reference"] = "true";
        }

        return new GenerationJobHandle(id ?? Job, "comfyui", ProviderData: data);
    }

    public static ComfyUiOptions Options(Action<ComfyUiOptions>? configure = null)
    {
        var options = new ComfyUiOptions
        {
            BaseUrl = BaseUrl,
            AuthToken = Token,
            WorkflowTemplate = FixtureFile.ReadText("workflow-sdxl.json"),
            Checkpoint = Checkpoint,
            PollIntervalSeconds = 0,
            TimeoutSeconds = 60
        };
        configure?.Invoke(options);
        return options;
    }

    public static ComfyUiHostPolicy Policy(Action<ComfyUiHostPolicy>? configure = null)
    {
        var policy = new ComfyUiHostPolicy { AllowedCheckpoints = [Checkpoint] };
        configure?.Invoke(policy);
        return policy;
    }

    public static ComfyUiRequestSender Sender(HttpMessageHandler handler, ComfyUiOptions? options = null)
    {
        options ??= Options();
        return new ComfyUiRequestSender(
            options, ComfyUiBaseUrl.Parse(options.BaseUrl), new HttpClient(handler), (_, _) => Task.CompletedTask);
    }

    public static HttpRequestMessage Get(ComfyUiRequestSender sender, string path) => new(HttpMethod.Get, sender.Url(path));
}

/// <summary>A handler that fails every call the way the network would.</summary>
internal sealed class ThrowingHandler(Func<Exception> create) : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        throw create();
    }
}
