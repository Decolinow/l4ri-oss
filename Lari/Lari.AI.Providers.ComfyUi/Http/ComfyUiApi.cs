using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net.Http.Headers;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Exceptions;

namespace Lari.AI.Providers.ComfyUi.Http;

/// <summary>The ids of the jobs in the ComfyUI queue.</summary>
internal sealed record ComfyUiQueue(IReadOnlyList<string> Running, IReadOnlyList<string> Pending, int RunningCount, int PendingCount)
{
    public int Depth => RunningCount + PendingCount;
}

/// <summary>What <c>GET /history/{prompt_id}</c> says about a job.</summary>
internal sealed record ComfyUiHistory(
    GenerationJobState State,
    IReadOnlyList<ComfyUiOutputFile> Files,
    string? FailureCode = null,
    string? FailureMessage = null,
    TimeSpan? Duration = null);

/// <summary>
/// The ComfyUI routes the provider uses. The history and queue schemas below are read defensively: the documentation
/// confirms the routes and the output fields, while the failure and queue item shapes are inferred and confirmed only by
/// a live check. Anything unexpected is treated as "not finished" or as a bounded error.
/// </summary>
internal sealed class ComfyUiApi(ComfyUiRequestSender sender, TimeSpan requestTimeout)
{
    private const int MaxJsonBytes = 4_000_000;

    public async Task<ComfyUiQueue> GetQueueAsync(CancellationToken cancellationToken)
    {
        using var document = await ReadJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, sender.Url("queue")), isRead: true, cancellationToken).ConfigureAwait(false);
        var (running, runningCount) = ReadIds(document.RootElement, "queue_running");
        var (pending, pendingCount) = ReadIds(document.RootElement, "queue_pending");
        return new ComfyUiQueue(running, pending, runningCount, pendingCount);
    }

    /// <summary>Submits the graph once. A failure is never retried: the job may already be accepted.</summary>
    public async Task<string> SubmitAsync(string graphJson, string clientId, string promptId, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["prompt"] = JsonNode.Parse(graphJson),
            ["client_id"] = clientId,
            ["prompt_id"] = promptId
        };
        var json = body.ToJsonString();
        using var document = await ReadJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Post, sender.Url("prompt"))
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            },
            isRead: false,
            cancellationToken).ConfigureAwait(false);

        // The server normally echoes the id it was given. If it chose its own, that id is the one to track.
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("prompt_id", out var id)
            && id.ValueKind == JsonValueKind.String
            && IsValidPromptId(id.GetString())
                ? id.GetString()!
                : promptId;
    }

    /// <summary>Uploads one validated reference into the private ComfyUI input folder.</summary>
    public async Task<string> UploadReferenceAsync(
        string promptId,
        ReferenceAsset reference,
        string extension,
        CancellationToken cancellationToken)
    {
        if (!IsValidPromptId(promptId))
        {
            throw new ArgumentException("The ComfyUI prompt id is not valid.", nameof(promptId));
        }

        var expectedName = $"lari_ref_{promptId}{extension}";
        using var document = await ReadJsonAsync(() =>
        {
            var form = new MultipartFormDataContent();
            var image = new ByteArrayContent(reference.Content!);
            image.Headers.ContentType = new MediaTypeHeaderValue(reference.ContentType.Split(';', 2)[0].Trim());
            form.Add(image, "image", expectedName);
            return new HttpRequestMessage(HttpMethod.Post, sender.Url($"lari/references/{Uri.EscapeDataString(promptId)}"))
            {
                Content = form
            };
        }, isRead: false, cancellationToken).ConfigureAwait(false);

        var root = document.RootElement;
        var name = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("name", out var nameElement)
            && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
        var type = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("type", out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()
                : null;
        var subfolder = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("subfolder", out var subfolderElement)
            && subfolderElement.ValueKind == JsonValueKind.String
                ? subfolderElement.GetString()
                : string.Empty;

        if (!string.Equals(name, expectedName, StringComparison.Ordinal)
            || !string.Equals(type, "input", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(subfolder))
        {
            throw new ComfyUiException(
                "The ComfyUI reference upload returned an unexpected file location.",
                ComfyUiErrorCategory.InvalidWorkflow);
        }

        return name!;
    }

    /// <summary>
    /// Deletes the private reference for a prompt id. The ComfyUI extension refuses to delete a file while its job is
    /// active and reports that case as false; the extension's TTL reaper cleans it after the job stops.
    /// </summary>
    public async Task<bool> DeleteReferenceAsync(string promptId, CancellationToken cancellationToken)
    {
        if (!IsValidPromptId(promptId))
        {
            throw new ArgumentException("The ComfyUI prompt id is not valid.", nameof(promptId));
        }

        using var document = await ReadJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, sender.Url($"lari/references/{Uri.EscapeDataString(promptId)}")),
            isRead: false,
            cancellationToken).ConfigureAwait(false);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("active", out var active)
            && active.ValueKind == JsonValueKind.True
                ? false
                : true;
    }

    /// <summary>
    /// Asks the server extension to delete the output files of one job. The files are named by the job id inside the
    /// folder of the scope (see <c>{{output_prefix}}</c>), and the extension refuses any other file.
    /// </summary>
    public async Task DeleteOutputsAsync(string promptId, string scopeFolder, CancellationToken cancellationToken)
    {
        if (!IsValidPromptId(promptId))
        {
            throw new ArgumentException("The ComfyUI prompt id is not valid.", nameof(promptId));
        }

        using var document = await ReadJsonAsync(
            () => new HttpRequestMessage(
                HttpMethod.Delete, sender.Url($"lari/outputs/{Uri.EscapeDataString(promptId)}", $"scope={Uri.EscapeDataString(scopeFolder)}")),
            isRead: false,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ComfyUiHistory> GetHistoryAsync(string promptId, CancellationToken cancellationToken)
    {
        using var document = await ReadJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, sender.Url($"history/{Uri.EscapeDataString(promptId)}")),
            isRead: true,
            cancellationToken).ConfigureAwait(false);
        return ParseHistory(document.RootElement, promptId);
    }

    /// <summary>Removes pending jobs from the queue. Only the ids given are named in the request.</summary>
    public async Task DeleteQueuedAsync(string promptId, CancellationToken cancellationToken)
    {
        var json = new JsonObject { ["delete"] = new JsonArray(promptId) }.ToJsonString();
        await sender.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, sender.Url("queue")) { Content = new StringContent(json, Encoding.UTF8, "application/json") },
            static (_, _) => Task.FromResult(true),
            isRead: false,
            requestTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Interrupts the running job. The body names the prompt id; a server that ignores it interrupts whatever is
    /// running, so the caller must have just proven from the queue that this job is the running one.
    /// </summary>
    public async Task InterruptAsync(string promptId, CancellationToken cancellationToken)
    {
        var json = new JsonObject { ["prompt_id"] = promptId }.ToJsonString();
        await sender.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, sender.Url("interrupt")) { Content = new StringContent(json, Encoding.UTF8, "application/json") },
            static (_, _) => Task.FromResult(true),
            isRead: false,
            requestTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>True for an id shaped like the ones the provider creates; anything else is never placed in a URL.</summary>
    public static bool IsValidPromptId(string? id)
        => id is not null && Guid.TryParseExact(id, "D", out _);

    internal static ComfyUiHistory ParseHistory(JsonElement root, string promptId)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(promptId, out var entry)
            || entry.ValueKind != JsonValueKind.Object)
        {
            return new ComfyUiHistory(GenerationJobState.InProgress, []);
        }

        var files = ReadFiles(entry);
        string? statusText = null;
        var completed = false;
        JsonElement messages = default;
        if (entry.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            statusText = status.TryGetProperty("status_str", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
            completed = status.TryGetProperty("completed", out var flag) && flag.ValueKind == JsonValueKind.True;
            status.TryGetProperty("messages", out messages);
        }

        if (string.Equals(statusText, "error", StringComparison.OrdinalIgnoreCase))
        {
            return new ComfyUiHistory(GenerationJobState.Failed, [], "execution_error", ReadExecutionError(messages));
        }

        if (completed || string.Equals(statusText, "success", StringComparison.OrdinalIgnoreCase) || (statusText is null && files.Count > 0))
        {
            return files.Count > 0
                ? new ComfyUiHistory(GenerationJobState.Completed, files, Duration: ReadDuration(messages))
                : new ComfyUiHistory(GenerationJobState.Failed, [], "no_output", "The job finished without an output image.");
        }

        return new ComfyUiHistory(GenerationJobState.InProgress, []);
    }

    private static List<ComfyUiOutputFile> ReadFiles(JsonElement entry)
    {
        var files = new List<ComfyUiOutputFile>();
        if (!entry.TryGetProperty("outputs", out var outputs) || outputs.ValueKind != JsonValueKind.Object)
        {
            return files;
        }

        foreach (var node in outputs.EnumerateObject())
        {
            if (node.Value.ValueKind != JsonValueKind.Object
                || !node.Value.TryGetProperty("images", out var images)
                || images.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var image in images.EnumerateArray())
            {
                var type = StringOf(image, "type");
                if (type == ComfyUiOutputFile.OutputType)
                {
                    files.Add(new ComfyUiOutputFile(StringOf(image, "filename"), StringOf(image, "subfolder"), type));
                }
            }
        }

        return files;
    }

    // The time the job ran, without the wait in the queue: from its start event to its success event (milliseconds).
    private static TimeSpan? ReadDuration(JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        double? start = null, end = null;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind == JsonValueKind.Array && message.GetArrayLength() == 2
                && message[0].ValueKind == JsonValueKind.String && message[1].ValueKind == JsonValueKind.Object
                && message[1].TryGetProperty("timestamp", out var stamp) && stamp.ValueKind == JsonValueKind.Number)
            {
                switch (message[0].GetString())
                {
                    case "execution_start":
                        start = stamp.GetDouble();
                        break;
                    case "execution_success":
                        end = stamp.GetDouble();
                        break;
                }
            }
        }

        return end - start is { } milliseconds and >= 0 and < 86_400_000 ? TimeSpan.FromMilliseconds(milliseconds) : null;
    }

    /// <summary>The LoRA files the loader node of the server lists, or <c>null</c> when the server does not tell.</summary>
    public async Task<IReadOnlyList<string>?> GetLoraNamesAsync(string classType, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await ReadJsonAsync(
                () => new HttpRequestMessage(HttpMethod.Get, sender.Url($"object_info/{Uri.EscapeDataString(classType)}")),
                isRead: true,
                cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty(classType, out var node) || node.ValueKind != JsonValueKind.Object
                || !node.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object
                || !input.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Object
                || !required.TryGetProperty("lora_name", out var field) || field.ValueKind != JsonValueKind.Array || field.GetArrayLength() == 0)
            {
                return null;
            }

            // Either [[names], {...}] or, on newer servers, ["COMBO", {"options": [names]}].
            var list = field[0];
            if (list.ValueKind != JsonValueKind.Array
                && !(field.GetArrayLength() > 1 && field[1].ValueKind == JsonValueKind.Object && field[1].TryGetProperty("options", out list)
                    && list.ValueKind == JsonValueKind.Array))
            {
                return null;
            }

            return [.. list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!.Replace('\\', '/'))];
        }
        catch (ComfyUiException exception) when (exception.Category == ComfyUiErrorCategory.NotFound)
        {
            return null;
        }
    }

    private static string ReadExecutionError(JsonElement messages)
    {
        if (messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind == JsonValueKind.Array && message.GetArrayLength() == 2
                    && message[0].ValueKind == JsonValueKind.String && message[0].GetString() == "execution_error")
                {
                    var text = StringOf(message[1], "exception_message");
                    if (text.Length > 0)
                    {
                        return Bounded(text);
                    }
                }
            }
        }

        return "The server reported an execution error.";
    }

    private static string Bounded(string value)
    {
        var clean = new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return clean.Length <= 200 ? clean : clean[..200];
    }

    private static string StringOf(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;

    private static (List<string> Ids, int Count) ReadIds(JsonElement root, string name)
    {
        var ids = new List<string>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return (ids, 0);
        }

        foreach (var item in list.EnumerateArray())
        {
            // An item is [number, prompt_id, prompt, extra, outputs]; only the id is read.
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 1
                && item[1].ValueKind == JsonValueKind.String && item[1].GetString() is { } id)
            {
                ids.Add(id);
            }
        }

        return (ids, list.GetArrayLength());
    }

    private async Task<JsonDocument> ReadJsonAsync(Func<HttpRequestMessage> build, bool isRead, CancellationToken cancellationToken)
        => await sender.SendAsync(build, ReadAsync, isRead, requestTimeout, cancellationToken).ConfigureAwait(false);

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > MaxJsonBytes)
        {
            throw TooLarge();
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16_384];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaxJsonBytes)
            {
                throw TooLarge();
            }

            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
        {
            return JsonDocument.Parse("{}");
        }

        try
        {
            return JsonDocument.Parse(buffer.ToArray());
        }
        catch (JsonException)
        {
            throw new ComfyUiException("ComfyUI answered with a body that is not JSON.", ComfyUiErrorCategory.Unknown);
        }
    }

    private static ComfyUiException TooLarge()
        => new("The ComfyUI answer is larger than the allowed size.", ComfyUiErrorCategory.Unknown);
}
