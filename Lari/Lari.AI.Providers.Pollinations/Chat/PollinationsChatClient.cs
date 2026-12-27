using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Exceptions;
using Lari.AI.Providers.Pollinations.Models;
using Lari.AI.Providers.Pollinations.Transport;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Pollinations.Chat;

/// <summary>
/// <see cref="IChatClient"/> over the OpenAI-compatible Pollinations endpoint <c>POST v1/chat/completions</c>, with tool calling and
/// server-sent-event streaming. Also lists models through an internal <see cref="PollinationsModelCatalog"/>.
/// Requests are sent once (no automatic retry, because the call may already have been billed); failures surface as
/// <see cref="LariException"/>.
/// </summary>
public sealed class PollinationsChatClient : IChatClient, ILariKindModelProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly PollinationsOptions _options;
    private readonly PollinationsModelCatalog _catalog;
    private readonly bool _ownsHttpClient;

    /// <summary>Creates the client and configures the HTTP client with the base address and the optional bearer key.</summary>
    /// <param name="options">Endpoint, default model and timeouts. Must not be <see langword="null"/>.</param>
    /// <param name="httpClient">Client to use. When <see langword="null"/> the instance creates its own client and disposes it in <see cref="Dispose"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public PollinationsChatClient(PollinationsOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? PollinationsTransport.CreateFallbackClient();
        PollinationsTransport.ConfigureHttpClient(_httpClient, options);
        _catalog = new PollinationsModelCatalog(options, _httpClient);
    }

    /// <summary>Provider name <c>pollinations</c>, the configured <see cref="PollinationsOptions.BaseUrl"/> and the default <see cref="PollinationsOptions.Model"/>.</summary>
    public ChatClientMetadata Metadata => new(
        "pollinations",
        new Uri(_options.BaseUrl),
        _options.Model);

    /// <inheritdoc/>
    /// <remarks>
    /// The request is bounded by <see cref="PollinationsOptions.TextTimeoutSeconds"/> and is not retried. A structured-output
    /// (response format) request is refused before sending. HTTP failures are mapped to a <see cref="LariException"/> category
    /// (401/403 unauthorized, 402 provider quota exceeded, 429 rate limited, 400/422 invalid request, 502/503/504 model unavailable).
    /// Usage reports uncached input tokens in <c>InputTokenCount</c> and the cached part in <c>CachedInputTokenCount</c>.
    /// </remarks>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(chatMessages, options, stream: false);
        using var timeout = PollinationsTransport.CreateTimeoutToken(cancellationToken, _options.TextTimeoutSeconds);
        using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
        var limit = _options.MaxChatResponseBytes > 0 ? _options.MaxChatResponseBytes : 16_000_000;
        var payload = await BoundedBodyReader.TryReadAsync(response.Content, limit, timeout.Token).ConfigureAwait(false)
            ?? throw new LariException(
                LariErrorCategory.ProviderError,
                $"The Pollinations chat answer is larger than the limit of {limit} bytes.");
        var completion = JsonSerializer.Deserialize<PollinationsCompletion>(payload, JsonOptions)
            ?? throw new LariException(LariErrorCategory.InternalError, "Pollinations returned an empty chat response.");
        var choice = completion.Choices?.FirstOrDefault();
        var message = new ChatMessage(ChatRole.Assistant, choice?.Message?.Content ?? string.Empty);

        foreach (var toolCall in choice?.Message?.ToolCalls ?? [])
        {
            message.Contents.Add(new FunctionCallContent(
                toolCall.Id,
                toolCall.Function.Name,
                ParseArguments(toolCall.Function.Arguments)));
        }

        return new ChatResponse(message)
        {
            ResponseId = completion.Id,
            ModelId = completion.Model ?? request.Model,
            Usage = MapUsage(completion.Usage),
            FinishReason = MapFinishReason(choice?.FinishReason)
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Reads the <c>data:</c> lines of the event stream until <c>[DONE]</c> or the end of the stream. Chunks that are not valid JSON
    /// or carry no choice are skipped. Cancellation of the caller's token while connecting is reported as
    /// <see cref="LariErrorCategory.Cancelled"/>. Tool calls are emitted per chunk that carries a function name.
    /// </remarks>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(chatMessages, options, stream: true);
        using var timeout = PollinationsTransport.CreateTimeoutToken(cancellationToken, _options.TextTimeoutSeconds);
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LariException(LariErrorCategory.Cancelled, "The Pollinations streaming request was cancelled.");
        }

        using (response)
        await using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (line is null)
                {
                    yield break;
                }

                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var data = line[5..].Trim();
                if (data.Equals("[DONE]", StringComparison.Ordinal))
                {
                    yield break;
                }

                PollinationsChunk? chunk;
                try
                {
                    chunk = JsonSerializer.Deserialize<PollinationsChunk>(data, JsonOptions);
                }
                catch (JsonException)
                {
                    continue;
                }

                var choice = chunk?.Choices?.FirstOrDefault();
                if (choice is null)
                {
                    continue;
                }

                var update = new ChatResponseUpdate
                {
                    ResponseId = chunk!.Id,
                    ModelId = chunk.Model ?? request.Model,
                    Role = choice.Delta?.Role is null ? null : new ChatRole(choice.Delta.Role),
                    FinishReason = MapFinishReason(choice.FinishReason)
                };
                if (!string.IsNullOrEmpty(choice.Delta?.Content))
                {
                    update.Contents.Add(new TextContent(choice.Delta.Content));
                }

                foreach (var toolCall in choice.Delta?.ToolCalls ?? [])
                {
                    var name = toolCall.Function?.Name;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        update.Contents.Add(new FunctionCallContent(
                            toolCall.Id ?? Guid.NewGuid().ToString("N"),
                            name,
                            ParseArguments(toolCall.Function?.Arguments)));
                    }
                }

                if (update.Contents.Count > 0 || update.FinishReason is not null)
                {
                    yield return update;
                }
            }
        }
    }

    /// <summary>Lists the chat models known to Pollinations (see <see cref="PollinationsModelCatalog.ListModelsAsync(CancellationToken)"/>).</summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
        => await _catalog.ListModelsAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Lists the models of one kind (<c>chat</c>, <c>image</c>, <c>video</c>, <c>speech</c>, <c>music</c>, <c>transcription</c>, <c>embedding</c>) known to Pollinations.</summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(string kind, CancellationToken cancellationToken = default)
        => await _catalog.ListModelsAsync(kind, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    /// <remarks>Returns <see cref="Metadata"/> for <see cref="ChatClientMetadata"/> and this instance when it is assignable to the requested type; the key is ignored.</remarks>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(ChatClientMetadata)
            ? Metadata
            : serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>Disposes the model catalog and, only when the client created it, the underlying <see cref="HttpClient"/>.</summary>
    public void Dispose()
    {
        _catalog.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private PollinationsChatRequest BuildRequest(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options,
        bool stream)
    {
        // The Pollinations text endpoint does not guarantee schema-bound output, so a response format is refused
        // before anything is sent rather than ignored.
        if (StructuredOutputErrors.TryGetRequest(options, out _))
        {
            throw StructuredOutputErrors.Unsupported(
                "pollinations",
                "the Pollinations text endpoint has no structured output support; use a provider that does.");
        }

        var messages = new List<PollinationsMessage>();
        foreach (var message in chatMessages)
        {
            var toolCalls = message.Contents.OfType<FunctionCallContent>()
                .Select(call => new PollinationsToolCall(
                    call.CallId,
                    "function",
                    new PollinationsToolCallFunction(
                        call.Name,
                        JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>(), JsonOptions))))
                .ToArray();
            var toolResults = message.Contents.OfType<FunctionResultContent>().ToArray();
            if (message.Role == ChatRole.Tool && toolResults.Length > 0)
            {
                foreach (var result in toolResults)
                {
                    messages.Add(new PollinationsMessage("tool", result.Result?.ToString(), ToolCallId: result.CallId));
                }

                continue;
            }

            messages.Add(new PollinationsMessage(
                message.Role.Value,
                string.IsNullOrWhiteSpace(message.Text) ? null : message.Text,
                toolCalls.Length == 0 ? null : toolCalls));
        }

        var tools = options?.Tools?.OfType<AIFunction>()
            .Select(function => new PollinationsTool(
                "function",
                new PollinationsFunction(function.Name, function.Description, function.JsonSchema)))
            .ToArray();

        return new PollinationsChatRequest(options?.ModelId ?? _options.Model, messages)
        {
            Stream = stream,
            MaxTokens = options?.MaxOutputTokens,
            Temperature = options?.Temperature,
            TopP = options?.TopP,
            Tools = tools?.Length > 0 ? tools : null,
            ToolChoice = BuildToolChoice(options?.ToolMode, tools)
        };
    }

    private static object? BuildToolChoice(
        ChatToolMode? toolMode,
        IReadOnlyList<PollinationsTool>? tools)
    {
        if (tools is not { Count: > 0 })
        {
            return null;
        }

        return toolMode switch
        {
            NoneChatToolMode => "none",
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } functionName } => new
            {
                type = "function",
                function = new { name = functionName }
            },
            RequiredChatToolMode => "required",
            _ => "auto"
        };
    }

    private async Task<HttpResponseMessage> SendAsync(
        PollinationsChatRequest request,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(request, JsonOptions);
        HttpResponseMessage response;
        try
        {
            response = await PollinationsTransport.SendWithRetryAsync(
                _httpClient,
                () => new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                },
                _options,
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex is not PollinationsException)
        {
            throw new LariException(LariErrorCategory.ModelUnavailable, "Could not connect to Pollinations.", ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var exception = await PollinationsTransport.CreateExceptionAsync(response, "chat completion", cancellationToken).ConfigureAwait(false);
            response.Dispose();
            throw new LariException(MapErrorCategory(exception.Category), exception.Message, exception);
        }

        return response;
    }

    private static IDictionary<string, object?>? ParseArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<IDictionary<string, object?>>(arguments, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static UsageDetails? MapUsage(PollinationsUsage? usage)
    {
        if (usage is null)
        {
            return null;
        }

        // prompt_tokens includes cached tokens. Report only the uncached input here and the cached part
        // separately, so pricing does not charge cached tokens twice.
        var cachedTokens = usage.PromptDetails?.CachedTokens;
        return new UsageDetails
        {
            InputTokenCount = cachedTokens is > 0 ? Math.Max(0, usage.PromptTokens - cachedTokens.Value) : usage.PromptTokens,
            OutputTokenCount = usage.CompletionTokens,
            TotalTokenCount = usage.TotalTokens,
            CachedInputTokenCount = cachedTokens
        };
    }

    private static ChatFinishReason? MapFinishReason(string? reason)
        => reason?.ToLowerInvariant() switch
        {
            "stop" => ChatFinishReason.Stop,
            "length" or "model_context_window_exceeded" => ChatFinishReason.Length,
            "tool_calls" or "function_call" => ChatFinishReason.ToolCalls,
            "content_filter" => ChatFinishReason.ContentFilter,
            null or "" => null,
            _ => new ChatFinishReason(reason)
        };

    private static LariErrorCategory MapErrorCategory(PollinationsErrorCategory category)
        => category switch
        {
            PollinationsErrorCategory.Unauthorized => LariErrorCategory.Unauthorized,
            PollinationsErrorCategory.RateLimited => LariErrorCategory.RateLimited,
            PollinationsErrorCategory.BudgetExceeded => LariErrorCategory.ProviderQuotaExceeded,
            PollinationsErrorCategory.InvalidRequest => LariErrorCategory.InvalidRequest,
            PollinationsErrorCategory.ContextLimitExceeded => LariErrorCategory.ContextLimitExceeded,
            PollinationsErrorCategory.ModelUnavailable => LariErrorCategory.ModelUnavailable,
            _ => LariErrorCategory.InternalError
        };
}
