using System.Text.Json;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Providers.ComfyUi.Workflow;

namespace Lari.AI.Providers.ComfyUi.Media;

/// <summary>One line of a <see cref="ComfyUiStartupReport"/>.</summary>
/// <param name="Name">What was checked: <c>reachable</c>, <c>token</c>, <c>extension</c>, <c>nodes</c> or <c>checkpoint</c>.</param>
/// <param name="Ok">Whether the check passed.</param>
/// <param name="Detail">A short text that says what was found; it never contains the token or a prompt.</param>
public sealed record ComfyUiStartupCheckItem(string Name, bool Ok, string Detail);

/// <summary>What the start-up check found out about a ComfyUI server.</summary>
/// <param name="Items">The checks that ran. When the server cannot be reached only the first one is present.</param>
/// <param name="ComfyUiVersion">The ComfyUI version the server reports, when it does.</param>
/// <param name="PyTorchVersion">The PyTorch version the server reports, when it does.</param>
/// <param name="DeviceName">The name of the first GPU the server reports, when it does.</param>
/// <param name="VramTotalBytes">The total video memory of the first GPU, when reported.</param>
/// <param name="VramFreeBytes">The free video memory of the first GPU at the time of the check, when reported.</param>
public sealed record ComfyUiStartupReport(
    IReadOnlyList<ComfyUiStartupCheckItem> Items,
    string? ComfyUiVersion = null,
    string? PyTorchVersion = null,
    string? DeviceName = null,
    long? VramTotalBytes = null,
    long? VramFreeBytes = null)
{
    /// <summary>True when every check passed.</summary>
    public bool Ok => Items.All(item => item.Ok);
}

/// <summary>
/// Looks at a ComfyUI server before the first job: it answers, it refuses a call without the token, the reference
/// extension is installed, the node types of the workflow exist and the checkpoint is one the server lists. It only reads,
/// except for one delete of a reference that cannot exist, which tells whether the extension route is there. No job is
/// queued and nothing is generated.
/// </summary>
public static class ComfyUiStartupCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Runs the checks against the server of <paramref name="options"/>, which must be on the host allowlist.</summary>
    public static Task<ComfyUiStartupReport> RunAsync(
        ComfyUiOptions options, ComfyUiHostPolicy policy, HttpClient httpClient, CancellationToken cancellationToken = default)
        => RunAsync(options, policy, httpClient, (_, _) => Task.CompletedTask, cancellationToken);

    internal static async Task<ComfyUiStartupReport> RunAsync(
        ComfyUiOptions options,
        ComfyUiHostPolicy policy,
        HttpClient httpClient,
        Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(httpClient);
        ComfyUiImageGenerationClientFactory.EnsureAllowed(options.BaseUrl, policy);
        var baseUrl = ComfyUiBaseUrl.Parse(options.BaseUrl, policy.PrivateHostNames);
        var sender = new ComfyUiRequestSender(options, baseUrl, httpClient, delay);
        var items = new List<ComfyUiStartupCheckItem>();

        JsonDocument stats;
        try
        {
            stats = await ReadAsync(sender, "system_stats", cancellationToken).ConfigureAwait(false);
        }
        catch (ComfyUiException exception)
        {
            items.Add(new("reachable", false, $"The server did not answer ({exception.Category})."));
            return new ComfyUiStartupReport(items);
        }

        string? comfy = null, torch = null, device = null;
        long? total = null, free = null;
        using (stats)
        {
            var root = stats.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("system", out var system) && system.ValueKind == JsonValueKind.Object)
                {
                    comfy = Text(system, "comfyui_version");
                    torch = Text(system, "pytorch_version");
                }

                if (root.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array && devices.GetArrayLength() > 0)
                {
                    var first = devices[0];
                    device = Text(first, "name");
                    total = Number(first, "vram_total");
                    free = Number(first, "vram_free");
                }
            }
        }

        items.Add(new("reachable", true, $"ComfyUI {comfy ?? "?"}, PyTorch {torch ?? "?"}, {device ?? "no device reported"}"
            + (free is { } f && total is { } t ? $", {f / 1_048_576} of {t / 1_048_576} MiB video memory free" : string.Empty)));

        items.Add(await CheckTokenAsync(options, baseUrl, httpClient, delay, cancellationToken).ConfigureAwait(false));
        items.Add(await CheckExtensionAsync(sender, cancellationToken).ConfigureAwait(false));
        await CheckWorkflowAsync(options, policy, sender, items, cancellationToken).ConfigureAwait(false);
        return new ComfyUiStartupReport(items, comfy, torch, device, total, free);
    }

    // A call without the token must be refused; a server that answers it is open to anyone who can reach the port.
    private static async Task<ComfyUiStartupCheckItem> CheckTokenAsync(
        ComfyUiOptions options, Uri baseUrl, HttpClient httpClient, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(options.AuthToken))
        {
            return new("token", false, "No token is configured, so the server is not protected by one.");
        }

        var anonymous = new ComfyUiOptions { BaseUrl = options.BaseUrl, AuthToken = string.Empty, RequestTimeoutSeconds = options.RequestTimeoutSeconds };
        var sender = new ComfyUiRequestSender(anonymous, baseUrl, httpClient, delay);
        try
        {
            using var _ = await ReadAsync(sender, "system_stats", cancellationToken).ConfigureAwait(false);
            return new("token", false, "The server answered a call without a token; put the token check in the proxy or the extension.");
        }
        catch (ComfyUiException exception) when (exception.Category == ComfyUiErrorCategory.Unauthorized)
        {
            return new("token", true, "A call without the token is refused.");
        }
        catch (ComfyUiException exception)
        {
            return new("token", false, $"A call without the token failed in another way ({exception.Category}); the refusal is not proven.");
        }
    }

    private static async Task<ComfyUiStartupCheckItem> CheckExtensionAsync(ComfyUiRequestSender sender, CancellationToken cancellationToken)
    {
        var probe = Guid.NewGuid().ToString("D");
        try
        {
            using var _ = await sender.SendAsync(
                () => new HttpRequestMessage(HttpMethod.Delete, sender.Url($"lari/references/{probe}")),
                static async (response, token) => await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false),
                isRead: false,
                Timeout,
                cancellationToken).ConfigureAwait(false);
            return new("extension", true, "The reference extension answers.");
        }
        catch (ComfyUiException exception) when (exception.Category == ComfyUiErrorCategory.NotFound)
        {
            return new("extension", false, "The reference extension is not installed (image-to-image and reference cleanup need it).");
        }
        catch (Exception exception) when (exception is ComfyUiException or JsonException)
        {
            return new("extension", false, "The reference extension did not answer as expected.");
        }
    }

    private static async Task CheckWorkflowAsync(
        ComfyUiOptions options, ComfyUiHostPolicy policy, ComfyUiRequestSender sender, List<ComfyUiStartupCheckItem> items, CancellationToken cancellationToken)
    {
        ComfyUiWorkflowTemplate template;
        try
        {
            template = ComfyUiWorkflowTemplate.Parse(options.WorkflowTemplate, policy);
        }
        catch (ComfyUiException exception)
        {
            items.Add(new("nodes", false, $"The workflow template is not valid: {exception.Message}"));
            return;
        }

        var classTypes = template.ClassTypes
            .Concat(new[] { options.ImageToImageWorkflowTemplate, options.MultiReferenceWorkflowTemplate, options.InpaintWorkflowTemplate }
                .Where(json => !string.IsNullOrWhiteSpace(json))
                .SelectMany(json => SafeClassTypes(json, policy)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var missing = new List<string>();
        string[]? checkpoints = null;
        foreach (var classType in classTypes)
        {
            try
            {
                using var info = await ReadAsync(sender, $"object_info/{Uri.EscapeDataString(classType)}", cancellationToken).ConfigureAwait(false);
                if (info.RootElement.ValueKind != JsonValueKind.Object || !info.RootElement.TryGetProperty(classType, out var node))
                {
                    missing.Add(classType);
                }
                else if (classType == "CheckpointLoaderSimple")
                {
                    checkpoints = ReadCheckpointNames(node);
                }
            }
            catch (ComfyUiException exception) when (exception.Category == ComfyUiErrorCategory.NotFound)
            {
                missing.Add(classType);
            }
            catch (ComfyUiException exception)
            {
                items.Add(new("nodes", false, $"The node list could not be read ({exception.Category})."));
                return;
            }
        }

        items.Add(missing.Count == 0
            ? new("nodes", true, $"All {classTypes.Length} node types of the workflow are installed.")
            : new("nodes", false, $"Node types missing on the server: {string.Join(", ", missing)}."));

        if (template.Uses("checkpoint") && !string.IsNullOrWhiteSpace(options.Checkpoint) && checkpoints is not null)
        {
            items.Add(checkpoints.Contains(options.Checkpoint, StringComparer.Ordinal)
                ? new("checkpoint", true, "The configured checkpoint is on the server.")
                : new("checkpoint", false, "The configured checkpoint is not in the list of the server."));
        }
    }

    private static IEnumerable<string> SafeClassTypes(string template, ComfyUiHostPolicy policy)
    {
        try
        {
            return ComfyUiWorkflowTemplate.Parse(template, policy).ClassTypes;
        }
        catch (ComfyUiException)
        {
            return [];
        }
    }

    private static string[] ReadCheckpointNames(JsonElement node)
    {
        if (node.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Object
            && required.TryGetProperty("ckpt_name", out var field) && field.ValueKind == JsonValueKind.Array
            && field.GetArrayLength() > 0 && field[0].ValueKind == JsonValueKind.Array)
        {
            return [.. field[0].EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)];
        }

        return [];
    }

    private static Task<JsonDocument> ReadAsync(ComfyUiRequestSender sender, string path, CancellationToken cancellationToken)
        => sender.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, sender.Url(path)),
            static async (response, token) =>
            {
                try
                {
                    return await JsonDocument.ParseAsync(
                        await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    throw new ComfyUiException("ComfyUI answered with a body that is not JSON.", ComfyUiErrorCategory.Unknown);
                }
            },
            isRead: true,
            Timeout,
            cancellationToken);

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() is { Length: > 0 } text ? (text.Length <= 80 ? text : text[..80]) : null
            : null;

    private static long? Number(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var number) && number >= 0
                ? number
                : null;
}
