using Lari.AI.Core.Shared.Http;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.ZAI.Configuration;
using Lari.AI.Providers.ZAI.Transport;
using Microsoft.Extensions.AI;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Lari.AI.Providers.ZAI.Chat;

/// <summary>
/// <see cref="IChatClient"/> implementation for the Z.ai API.
/// Z.ai exposes an OpenAI-compatible Chat Completions endpoint.
/// </summary>
public sealed class ZAIChatClient : IChatClient, ILariModelProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Connection pool shared by every client created without an explicit
    /// <see cref="HttpClient"/>. Each client still gets its own
    /// <see cref="HttpClient"/> over this handler, because the client sets
    /// per-key headers (Authorization) that must not leak between clients.
    /// </summary>
    internal static readonly SocketsHttpHandler SharedHandler = new()
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    private readonly HttpClient _httpClient;
    private readonly ZAIOptions _options;
    private readonly bool _ownsHttpClient;

    /// <summary>
    /// Creates a client and configures its <see cref="HttpClient"/>: the base address from <see cref="ZAIOptions.BaseUrl"/> and
    /// the bearer key, each kept when the supplied client already has one. No request timeout is set here.
    /// </summary>
    /// <param name="options">The client settings.</param>
    /// <param name="httpClient">The client to use and configure. When <see langword="null"/> the client creates its own over a shared handler that never follows redirects, and disposes it with itself.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public ZAIChatClient(ZAIOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient(SharedHandler, disposeHandler: false);

        ConfigureHttpClient(_httpClient, options);
    }

    /// <summary>Provider metadata: provider name <c>zai</c>, the configured base URL and the configured default model.</summary>
    public ChatClientMetadata Metadata => new(
        providerName: "zai",
        providerUri: new Uri(_options.BaseUrl),
        defaultModelId: _options.Model);

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var requestBody = BuildRequest(chatMessages, options, stream: false);
        using var response = await SendRequestAsync(requestBody, cancellationToken);

        var completion = await response.Content.ReadFromJsonAsync<ZAICompletion>(
            JsonOptions, cancellationToken)
            ?? throw new LariException(LariErrorCategory.InternalError, "Z.ai returned an empty response body.");

        var choice = completion.Choices.FirstOrDefault();
        ThrowIfFailed(choice?.FinishReason);
        var messageText = choice?.Message?.Content ?? string.Empty;
        var finishReason = MapFinishReason(choice?.FinishReason);

        var chatMessage = new ChatMessage(ChatRole.Assistant, messageText);

        if (!string.IsNullOrEmpty(choice?.Message?.ReasoningContent))
        {
            chatMessage.Contents.Add(new TextReasoningContent(choice.Message.ReasoningContent));
        }

        if (choice?.Message?.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in choice.Message.ToolCalls)
            {
                if (TryReadArguments(tc.Function.Arguments, finishReason, out var arguments))
                {
                    chatMessage.Contents.Add(new FunctionCallContent(tc.Id, tc.Function.Name, arguments));
                }
            }
        }

        return new ChatResponse(chatMessage)
        {
            ResponseId = completion.Id,
            ModelId = completion.Model ?? _options.Model,
            Usage = MapUsage(completion.Usage),
            FinishReason = finishReason
        };
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var requestBody = BuildRequest(chatMessages, options, stream: true);
        HttpResponseMessage response;

        try
        {
            response = await SendRequestAsync(requestBody, cancellationToken);
        }
        catch (LariException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LariException(LariErrorCategory.Cancelled, "The streaming request was cancelled.");
        }

        using var disposableResponse = response;
        await using var rawResponseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var responseStream = new MaxLengthLimitingStream(
            rawResponseStream,
            maxBytes: 50_000_000);
        using var reader = new StreamReader(responseStream, Encoding.UTF8);

        string? responseId = null;
        string? modelId = null;
        ZAIUsage? finalUsage = null;
        var toolCallBuilders = new Dictionary<int, ToolCallBuilder>();
        var sawDoneMarker = false;
        ChatFinishReason? lastFinishReason = null;

        while (true)
        {
            // Cancellation must surface to the consumer; ending the enumeration here would
            // look like a successful, complete response.
            cancellationToken.ThrowIfCancellationRequested();

            string? line;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_options.StreamIdleTimeoutSeconds > 0)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(_options.StreamIdleTimeoutSeconds));
            }

            try
            {
                line = await reader.ReadLineAsync(idle.Token);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    $"The Z.ai stream was idle for {_options.StreamIdleTimeoutSeconds} seconds.",
                    ex);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    "The Z.ai stream was interrupted before it completed.",
                    ex);
            }

            if (line is null)
            {
                // End of body without the [DONE] terminator: the response is truncated.
                break;
            }

            if (!line.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }

            var payload = line["data: ".Length..].Trim();

            if (payload is "[DONE]")
            {
                sawDoneMarker = true;
                break;
            }

            ZAIChunk? chunk;
            try
            {
                chunk = JsonSerializer.Deserialize<ZAIChunk>(payload, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    "Z.ai sent a malformed stream chunk.",
                    ex);
            }

            if (chunk is null)
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    "Z.ai sent an empty stream chunk.");
            }

            if (chunk.Error is not null)
            {
                var streamCode = chunk.Error.Code is { } element ? element.ToString() : null;
                throw new LariException(
                    IsContextOverflow(streamCode, chunk.Error.Message)
                        ? LariErrorCategory.ContextLimitExceeded
                        : LariErrorCategory.ProviderError,
                    $"Z.ai stream error: {chunk.Error.Message ?? "unknown error"}");
            }

            responseId ??= chunk.Id;
            modelId ??= chunk.Model;

            if (chunk.Usage is not null)
            {
                finalUsage = chunk.Usage;
            }

            var choice = chunk.Choices.FirstOrDefault();
            if (choice is null)
            {
                continue;
            }

            ThrowIfFailed(choice.FinishReason);

            var text = choice.Delta.Content;
            var finishReason = MapFinishReason(choice.FinishReason);
            lastFinishReason = finishReason ?? lastFinishReason;

            var update = new ChatResponseUpdate
            {
                ResponseId = chunk.Id,
                ModelId = chunk.Model ?? _options.Model,
                Role = choice.Delta.Role is not null ? new ChatRole(choice.Delta.Role) : null,
                FinishReason = finishReason
            };

            if (!string.IsNullOrEmpty(text))
            {
                update.Contents.Add(new TextContent(text));
            }

            if (!string.IsNullOrEmpty(choice.Delta.ReasoningContent))
            {
                update.Contents.Add(new TextReasoningContent(choice.Delta.ReasoningContent));
            }

            if (choice.Delta.ToolCalls is { Count: > 0 })
            {
                foreach (var tcDelta in choice.Delta.ToolCalls)
                {
                    if (!toolCallBuilders.TryGetValue(tcDelta.Index, out var builder))
                    {
                        builder = new ToolCallBuilder();
                        toolCallBuilders[tcDelta.Index] = builder;
                    }

                    if (!string.IsNullOrEmpty(tcDelta.Id)) builder.Id = tcDelta.Id;
                    if (!string.IsNullOrEmpty(tcDelta.Function?.Name)) builder.Name = tcDelta.Function?.Name;
                    if (!string.IsNullOrEmpty(tcDelta.Function?.Arguments))
                    {
                        builder.Arguments.Append(tcDelta.Function.Arguments);
                    }
                }
            }

            if (update.Contents.Count > 0 || finishReason != null)
            {
                yield return update;
            }
        }

        if (!sawDoneMarker)
        {
            throw new LariException(
                LariErrorCategory.ProviderError,
                "The Z.ai stream ended before the [DONE] marker; the response is incomplete.");
        }

        // Final tool calls
        if (toolCallBuilders.Count > 0)
        {
            var toolUpdate = new ChatResponseUpdate { ResponseId = responseId, ModelId = modelId ?? _options.Model };
            foreach (var b in toolCallBuilders.Values)
            {
                if (!TryReadArguments(b.Arguments.ToString(), lastFinishReason, out var args))
                {
                    continue;
                }

                toolUpdate.Contents.Add(new FunctionCallContent(b.Id ?? Guid.NewGuid().ToString(), b.Name ?? "unknown", args));
            }
            if (toolUpdate.Contents.Count > 0)
            {
                yield return toolUpdate;
            }
        }

        // Yield a final update with usage when available
        if (finalUsage is not null)
        {
            var usageDetails = MapUsage(finalUsage)!;
            var usageUpdate = new ChatResponseUpdate
            {
                ResponseId = responseId,
                ModelId = modelId ?? _options.Model
            };
            usageUpdate.Contents.Add(new UsageContent(usageDetails));
            yield return usageUpdate;
        }
    }

    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata)
            ? Metadata
            : serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc/>
    public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LariModelInfo> models =
        [
            new(
                _options.Model,
                _options.Model,
                SupportedParameters: ["temperature", "top_p", "max_tokens"])
        ];
        return Task.FromResult(models);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    // --- Private helpers ---

    private static void ConfigureHttpClient(HttpClient client, ZAIOptions options)
    {
        if (client.BaseAddress is null)
        {
            client.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
        }

        if (client.DefaultRequestHeaders.Authorization is null)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
    }

    private ZAIRequest BuildRequest(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, bool stream)
    {
        var messages = new List<ZAIMessageBody>();

        foreach (var m in chatMessages)
        {
            if (m.Contents.Any(c => c is DataContent or UriContent))
            {
                throw new NotSupportedException("The Z.ai chat client sends text only: images and files cannot be attached to it.");
            }

            var text = string.IsNullOrWhiteSpace(m.Text) ? null : m.Text;

            var body = new ZAIMessageBody(m.Role.Value, text);

            var toolCalls = m.Contents.OfType<FunctionCallContent>().ToArray();
            if (toolCalls.Length > 0)
            {
                body = body with
                {
                    ToolCalls = toolCalls.Select(tc => new ZAIToolCall(
                        tc.CallId,
                        "function",
                        new ZAIToolCallFunction(tc.Name, JsonSerializer.Serialize(tc.Arguments ?? new Dictionary<string, object?>()))
                    )).ToArray()
                };
            }

            var toolResultContents = m.Contents.OfType<FunctionResultContent>().ToArray();
            if (m.Role == ChatRole.Tool && toolResultContents.Length > 0)
            {
                foreach (var result in toolResultContents)
                {
                    messages.Add(new ZAIMessageBody("tool", result.Result?.ToString())
                    {
                        ToolCallId = result.CallId
                    });
                }
                continue;
            }

            messages.Add(body);
        }

        // Z.ai has a JSON mode (response_format json_object) but no schema parameter. A schema request is therefore
        // served by the documented fallback: JSON mode plus an instruction that carries the schema. The runtime still
        // validates the final answer, so a model that drifts from the schema fails the run instead of passing silently.
        ZAIResponseFormat? responseFormat = null;
        if (StructuredOutputErrors.TryGetRequest(options, out var structured))
        {
            responseFormat = new ZAIResponseFormat("json_object");
            if (structured.Schema is { } schema)
            {
                var instruction = new ZAIMessageBody(
                    "system",
                    "Reply with a single JSON value and nothing else (no code fence, no commentary) that follows this JSON Schema"
                    + (string.IsNullOrWhiteSpace(structured.SchemaName) ? string.Empty : $" named \"{structured.SchemaName}\"")
                    + ":\n" + schema.GetRawText());
                var at = 0;
                while (at < messages.Count && messages[at].Role == "system")
                {
                    at++;
                }

                messages.Insert(at, instruction);
            }
        }

        var request = new ZAIRequest(options?.ModelId ?? _options.Model, messages)
        {
            ResponseFormat = responseFormat,
            Stream = stream,
            MaxTokens = options?.MaxOutputTokens,
            Temperature = options?.Temperature,
            TopP = options?.TopP,
            TopK = options?.TopK,
            ToolChoice = BuildToolChoice(options?.ToolMode, options?.Tools),
            // GLM's thinking mode is a plain on/off switch, not an effort
            // level; any requested reasoning effort other than None enables it.
            Thinking = options?.Reasoning is { Effort: not (null or ReasoningEffort.None) }
                ? new ZAIThinking(Type: "enabled")
                : null
        };

        if (options?.Tools is { Count: > 0 })
        {
            request = request with
            {
                Tools = options.Tools.OfType<AIFunction>().Select(f => new ZAITool(
                    "function",
                    new ZAIFunction(
                        f.Name,
                        f.Description,
                        f.JsonSchema
                    ))).ToList()
            };
        }

        return request;
    }

    private static object? BuildToolChoice(
        ChatToolMode? toolMode,
        IEnumerable<AITool>? tools)
    {
        if (tools?.OfType<AIFunction>().Any() != true)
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

    private async Task<HttpResponseMessage> SendRequestAsync(ZAIRequest request, CancellationToken cancellationToken)
    {
        var maxRetries = Math.Clamp(_options.MaxRetries, 0, 5);
        var baseDelay = TimeSpan.FromMilliseconds(Math.Max(0, _options.RetryBaseDelayMs));
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await SendOnceAsync(request, cancellationToken);
            }
            catch (HttpRequestException) when (attempt < maxRetries && !cancellationToken.IsCancellationRequested)
            {
                // No answer at all (the connection failed): nothing was read, so the same request goes again.
                await WaitAsync(attempt + 1, baseDelay, retryAfter: null, cancellationToken);
                continue;
            }

            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var retryAfter = ModelCallRetryPolicy.ReadRetryAfter(response.Headers.RetryAfter);
            if (attempt < maxRetries
                && ModelCallRetryPolicy.IsTransientStatus(response.StatusCode)
                && (retryAfter is not { } asked || asked <= ModelCallRetryPolicy.MaximumRetryAfter))
            {
                response.Dispose();
                await WaitAsync(attempt + 1, baseDelay, retryAfter, cancellationToken);
                continue;
            }

            await ThrowForErrorAsync(response, retryAfter, cancellationToken);
        }
    }

    private static Task WaitAsync(int repeat, TimeSpan baseDelay, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        var delay = ModelCallRetryPolicy.DelayBefore(repeat, baseDelay, retryAfter, Random.Shared.NextDouble());
        return delay > TimeSpan.Zero ? Task.Delay(delay, cancellationToken) : Task.CompletedTask;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(ZAIRequest request, CancellationToken cancellationToken)
    {
        using var content = JsonContent.Create(request, options: JsonOptions);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = content };

        // Return as soon as the headers arrive. The default (ResponseContentRead) buffers the
        // whole SSE body first, so no stream chunk could be yielded before completion.
        return await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
    }

    private async Task ThrowForErrorAsync(HttpResponseMessage response, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        using (response)
        {
            var category = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => LariErrorCategory.Unauthorized,
                HttpStatusCode.Forbidden => LariErrorCategory.Unauthorized,
                HttpStatusCode.BadRequest => LariErrorCategory.InvalidRequest,
                HttpStatusCode.TooManyRequests => LariErrorCategory.RateLimited,
                // The server could not serve the call now: the runtime may repeat it or switch to a reserve model.
                HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout => LariErrorCategory.ModelUnavailable,
                _ => LariErrorCategory.InternalError
            };

            var errorContent = OutboundHttp.Redact(await ReadErrorPrefixAsync(response.Content, cancellationToken), _options.ApiKey);
            if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge
                || (response.StatusCode == HttpStatusCode.BadRequest && IsContextOverflow(errorContent)))
            {
                category = LariErrorCategory.ContextLimitExceeded;
            }

            // The upstream error body is embedded into the exception message,
            // which can propagate to logs/UI/model context — bound it so a
            // huge or malicious body (e.g. an unrelated HTML error page from a
            // proxy in front of the API) can't balloon downstream consumers.
            const int maxErrorContentLength = 2_000;
            if (errorContent.Length > maxErrorContentLength)
            {
                errorContent = $"{errorContent[..maxErrorContentLength]}... [truncated]";
            }

            throw new LariException(category, $"Z.ai API returned error {response.StatusCode}: {errorContent}") { RetryAfter = retryAfter };
        }
    }

    // Only the start of an error body is used, so no more than that is read from the connection.
    private static async Task<string> ReadErrorPrefixAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[64 * 1024];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    // Z.ai documents business code 1261 ("Prompt too long"); other overflow answers only say it in the message.
    private const string PromptTooLongCode = "1261";

    private static bool IsContextOverflow(string? code, string? message)
        => code == PromptTooLongCode || ContextOverflowMessage.Matches(message);

    private static bool IsContextOverflow(string errorBody)
    {
        try
        {
            using var document = JsonDocument.Parse(errorBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                return IsContextOverflow(
                    error.TryGetProperty("code", out var code) ? code.ToString() : null,
                    error.TryGetProperty("message", out var message) ? message.ToString() : null);
            }
        }
        catch (JsonException)
        {
            // Not JSON (a proxy error page): the text is all there is.
        }

        return ContextOverflowMessage.Matches(errorBody);
    }

    private UsageDetails? MapUsage(ZAIUsage? usage)
    {
        if (usage is null) return null;

        // prompt_tokens includes cached tokens. Report only the uncached input here and the cached part
        // separately, so pricing does not charge cached tokens twice. The API names no cache write count.
        var cachedTokens = usage.PromptDetails?.CachedTokens;
        // completion_tokens already includes the reasoning tokens, which are billed as output; the count is informational.
        var reasoningTokens = usage.CompletionDetails?.ReasoningTokens;
        return new UsageDetails
        {
            ReasoningTokenCount = reasoningTokens is > 0 ? reasoningTokens : null,
            InputTokenCount = cachedTokens is > 0 ? Math.Max(0, usage.PromptTokens - cachedTokens.Value) : usage.PromptTokens,
            OutputTokenCount = usage.CompletionTokens,
            TotalTokenCount = usage.TotalTokens,
            CachedInputTokenCount = cachedTokens
        };
    }

    /// <summary>
    /// False for a call whose arguments were cut off by the output limit: it must not run. Arguments that cannot be read for any
    /// other reason fail the answer, so a tool never runs with its defaults in place of what the model asked.
    /// </summary>
    private static bool TryReadArguments(string? text, ChatFinishReason? finishReason, out IDictionary<string, object?>? arguments)
    {
        arguments = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        try
        {
            arguments = JsonSerializer.Deserialize<IDictionary<string, object?>>(text, JsonOptions);
            return true;
        }
        catch (JsonException ex)
        {
            if (finishReason == ChatFinishReason.Length)
            {
                return false;
            }

            throw new LariException(LariErrorCategory.ProviderError, "Z.ai sent tool call arguments that are not a JSON object.", ex);
        }
    }

    // "network_error" is Z.ai's word for an inference that failed: what arrived is not an answer.
    private static void ThrowIfFailed(string? finishReason)
    {
        if (finishReason is "error" or "network_error")
        {
            throw new LariException(LariErrorCategory.ProviderError, $"Z.ai ended the answer with the '{finishReason}' finish reason.");
        }
    }

    private static ChatFinishReason? MapFinishReason(string? reason) => reason switch
    {
        "stop" => ChatFinishReason.Stop,
        "length" or "model_context_window_exceeded" => ChatFinishReason.Length,
        "tool_calls" => ChatFinishReason.ToolCalls,
        "content_filter" or "sensitive" => ChatFinishReason.ContentFilter,
        _ => null
    };

    private sealed class ToolCallBuilder
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public StringBuilder Arguments { get; } = new();
    }
}
