using Lari.AI.Core.Shared.Http;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Transport;
using Microsoft.Extensions.AI;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Lari.AI.Providers.OpenRouter.Chat;

/// <summary>
/// <see cref="IChatClient"/> implementation for the OpenRouter API.
/// OpenRouter exposes an OpenAI-compatible Chat Completions endpoint.
/// Supports streaming text, cancellation, usage reporting, and stable error normalization.
/// </summary>
public sealed class OpenRouterChatClient : IChatClient, ILariKindModelProvider
{
    private const int MaxRateLimitRetries = 2;
    private static readonly TimeSpan MaxRateLimitRetryDelay = TimeSpan.FromSeconds(60);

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
    private readonly OpenRouterOptions _options;
    private readonly bool _ownsHttpClient;

    /// <summary>
    /// Creates a client and configures its <see cref="HttpClient"/>: base address from <see cref="OpenRouterOptions.BaseUrl"/>,
    /// the bearer key and the optional <c>HTTP-Referer</c> and <c>X-Title</c> headers (a base address or header the supplied client
    /// already has is kept), and sets its request timeout.
    /// </summary>
    /// <param name="options">The client settings; <see cref="OpenRouterOptions.TimeoutSeconds"/> must be from 1 to 3600.</param>
    /// <param name="httpClient">The client to use and configure. When <see langword="null"/> the client creates its own over a shared handler that never follows redirects, and disposes it with itself.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is outside 1 to 3600 seconds.</exception>
    public OpenRouterChatClient(OpenRouterOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient(SharedHandler, disposeHandler: false);

        ConfigureHttpClient(_httpClient, options);
    }

    /// <summary>Provider metadata: provider name <c>openrouter</c>, the configured base URL and the configured default model.</summary>
    public ChatClientMetadata Metadata => new(
        providerName: "openrouter",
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

        var completion = await response.Content.ReadFromJsonAsync<OpenRouterCompletion>(
            JsonOptions, cancellationToken)
            ?? throw new LariException(LariErrorCategory.InternalError, "OpenRouter returned an empty response body.");

        var choice = completion.Choices.FirstOrDefault();
        var messageText = ExtractResponseText(choice?.Message?.Content);
        var finishReason = MapFinishReason(choice?.FinishReason);

        var chatMessage = new ChatMessage(ChatRole.Assistant, messageText);

        if (!string.IsNullOrEmpty(choice?.Message?.Reasoning) || choice?.Message?.ReasoningDetails is not null)
        {
            chatMessage.Contents.Add(new TextReasoningContent(choice?.Message?.Reasoning ?? string.Empty)
            {
                ProtectedData = choice?.Message?.ReasoningDetails?.GetRawText()
            });
        }

        if (choice?.Message?.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in choice.Message.ToolCalls)
            {
                chatMessage.Contents.Add(new FunctionCallContent(
                    tc.Id,
                    tc.Function.Name,
                    string.IsNullOrWhiteSpace(tc.Function.Arguments)
                        ? null
                        : JsonSerializer.Deserialize<IDictionary<string, object?>>(tc.Function.Arguments)));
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

        // ... (SendRequestAsync and logic remain the same, just adding tool mapping in the loop)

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
        OpenRouterUsage? finalUsage = null;
        var toolCallBuilders = new Dictionary<int, ToolCallBuilder>();
        var sawDoneMarker = false;

        while (true)
        {
            // Cancellation must surface to the consumer; ending the enumeration here would
            // look like a successful, complete response.
            cancellationToken.ThrowIfCancellationRequested();

            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    "The OpenRouter stream was interrupted before it completed.",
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

            OpenRouterChunk? chunk;
            try
            {
                chunk = JsonSerializer.Deserialize<OpenRouterChunk>(payload, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    "OpenRouter sent a malformed stream chunk.",
                    ex);
            }

            if (chunk is null)
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    "OpenRouter sent an empty stream chunk.");
            }

            if (chunk.Error is not null)
            {
                throw new LariException(
                    IsContextOverflow(chunk.Error) ? LariErrorCategory.ContextLimitExceeded : LariErrorCategory.ProviderError,
                    $"OpenRouter stream error: {chunk.Error.Message ?? "unknown error"}");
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

            if (choice.FinishReason is "error")
            {
                throw new LariException(
                    LariErrorCategory.ProviderError,
                    "OpenRouter ended the stream with an error finish reason.");
            }

            var text = choice.Delta.Content;
            var finishReason = MapFinishReason(choice.FinishReason);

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

            var reasoningText = choice.Delta.Reasoning ?? choice.Delta.ReasoningContent;
            if (!string.IsNullOrEmpty(reasoningText) || choice.Delta.ReasoningDetails is not null)
            {
                update.Contents.Add(new TextReasoningContent(reasoningText ?? string.Empty)
                {
                    ProtectedData = choice.Delta.ReasoningDetails?.GetRawText()
                });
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
                "The OpenRouter stream ended before the [DONE] marker; the response is incomplete.");
        }

        // Final tool calls
        if (toolCallBuilders.Count > 0)
        {
            var toolUpdate = new ChatResponseUpdate { ResponseId = responseId, ModelId = modelId ?? _options.Model };
            foreach (var b in toolCallBuilders.Values)
            {
                IDictionary<string, object?>? args = null;
                var argsStr = b.Arguments.ToString();
                if (!string.IsNullOrWhiteSpace(argsStr))
                {
                    try { args = JsonSerializer.Deserialize<IDictionary<string, object?>>(argsStr, JsonOptions); }
                    catch { /* skip malformed */ }
                }

                toolUpdate.Contents.Add(new FunctionCallContent(b.Id ?? Guid.NewGuid().ToString(), b.Name ?? "unknown", args));
            }
            yield return toolUpdate;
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
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    // --- Private helpers ---

    private static void ConfigureHttpClient(HttpClient client, OpenRouterOptions options)
    {
        if (options.TimeoutSeconds is <= 0 or > 3600)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.TimeoutSeconds),
                "OpenRouter request timeout must be between 1 and 3600 seconds.");
        }

        client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);

        if (client.BaseAddress is null)
        {
            client.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
        }

        if (client.DefaultRequestHeaders.Authorization is null)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }

        if (!string.IsNullOrWhiteSpace(options.SiteUrl)
            && !client.DefaultRequestHeaders.Contains("HTTP-Referer"))
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("HTTP-Referer", options.SiteUrl);
        }

        if (!string.IsNullOrWhiteSpace(options.SiteName)
            && !client.DefaultRequestHeaders.Contains("X-Title"))
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Title", options.SiteName);
        }
    }

    private OpenRouterRequest BuildRequest(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, bool stream)
    {
        var messages = new List<OpenRouterMessageBody>();

        foreach (var m in chatMessages)
        {
            var content = BuildMessageContent(m);

            // Standard message body
            var body = new OpenRouterMessageBody(m.Role.Value, content);

            // Handle tool calls (Assistant -> Tool)
            var toolCalls = m.Contents.OfType<FunctionCallContent>().ToArray();
            if (toolCalls.Length > 0)
            {
                body = body with
                {
                    ToolCalls = toolCalls.Select(tc => new OpenRouterToolCall(
                        tc.CallId,
                        "function",
                        new OpenRouterToolCallFunction(tc.Name, JsonSerializer.Serialize(tc.Arguments ?? new Dictionary<string, object?>()))
                    )).ToArray()
                };
            }

            // Round-trip a prior assistant turn's reasoning verbatim; some
            // models (e.g. OpenAI o-series via OpenRouter) reject a
            // continuation that includes tool calls without it.
            var reasoningContent = m.Contents.OfType<TextReasoningContent>().FirstOrDefault();
            if (reasoningContent is not null)
            {
                body = body with
                {
                    Reasoning = reasoningContent.Text is { Length: > 0 } ? reasoningContent.Text : null,
                    ReasoningDetails = ParseReasoningDetails(reasoningContent.ProtectedData)
                };
            }

            // Handle tool results (Tool -> Assistant)
            var toolResults = m.Contents.OfType<FunctionResultContent>().ToArray();
            if (m.Role == ChatRole.Tool && toolResults.Length > 0)
            {
                // OpenRouter/OpenAI tool results are messages with role 'tool' and a 'tool_call_id'
                foreach (var result in toolResults)
                {
                    messages.Add(new OpenRouterMessageBody("tool", result.Result?.ToString())
                    {
                        ToolCallId = result.CallId
                    });
                }
                continue; // Skip the default body as we added specialized tool bodies
            }

            messages.Add(body);
        }

        var tools = options?.Tools?.OfType<AIFunction>()
            .Select(f => new OpenRouterTool(
                "function",
                new OpenRouterFunction(
                    f.Name,
                    f.Description,
                    f.JsonSchema
                )))
            .ToArray();

        OpenRouterRequestReasoning? reasoningRequest = null;
        if (options?.Reasoning is { Effort: not (null or ReasoningEffort.None) } reasoning)
        {
            reasoningRequest = new OpenRouterRequestReasoning(Effort: MapEffort(reasoning.Effort!.Value), Enabled: true);
        }

        return new OpenRouterRequest(
            Model: options?.ModelId ?? _options.Model,
            Messages: messages)
        {
            Stream = stream,
            MaxTokens = options?.MaxOutputTokens,
            Temperature = options?.Temperature,
            TopP = options?.TopP,
            TopK = options?.TopK,
            Tools = tools?.Length > 0 ? tools : null,
            ToolChoice = BuildToolChoice(options?.ToolMode, tools),
            Reasoning = reasoningRequest,
            ResponseFormat = BuildResponseFormat(options)
        };
    }

    private static object? BuildMessageContent(ChatMessage message)
    {
        var hasMedia = message.Contents.Any(c => c is DataContent or UriContent);
        if (!hasMedia)
        {
            return string.IsNullOrWhiteSpace(message.Text) ? null : message.Text;
        }

        var parts = new List<object>();
        foreach (var item in message.Contents)
        {
            switch (item)
            {
                case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
                    parts.Add(new { type = "text", text = text.Text });
                    break;
                case DataContent data when !data.Data.IsEmpty:
                    var mediaType = string.IsNullOrWhiteSpace(data.MediaType) ? "application/octet-stream" : data.MediaType;
                    var dataUri = $"data:{mediaType};base64,{Convert.ToBase64String(data.Data.Span)}";
                    parts.Add(new { type = "image_url", image_url = new { url = dataUri } });
                    break;
                case UriContent uri when uri.Uri is not null:
                    parts.Add(new { type = "image_url", image_url = new { url = uri.Uri.AbsoluteUri } });
                    break;
            }
        }

        return parts.Count > 0 ? parts : null;
    }

    private static string ExtractResponseText(object? content) => content switch
    {
        null => string.Empty,
        string text => text,
        JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonElement element when element.ValueKind == JsonValueKind.Array => string.Concat(
            element.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                .Select(p => p.GetProperty("text").GetString())),
        _ => content.ToString() ?? string.Empty
    };

    /// <summary>
    /// OpenRouter takes the OpenAI shape: <c>json_schema</c> with the schema, or <c>json_object</c> for plain JSON.
    /// Nothing is added unless the options carry a JSON response format. Whether the routed model honors it is
    /// up to OpenRouter (see the <c>structured_outputs</c> entry of the model's supported parameters).
    /// </summary>
    private static object? BuildResponseFormat(ChatOptions? options)
    {
        if (!StructuredOutputErrors.TryGetRequest(options, out var request))
        {
            return null;
        }

        if (request.Schema is not { } schema)
        {
            return new Dictionary<string, object?> { ["type"] = "json_object" };
        }

        var jsonSchema = new Dictionary<string, object?>
        {
            ["name"] = request.SchemaName,
            ["strict"] = request.Strict,
            ["schema"] = schema
        };
        if (!string.IsNullOrWhiteSpace(request.SchemaDescription))
        {
            jsonSchema["description"] = request.SchemaDescription;
        }

        return new Dictionary<string, object?> { ["type"] = "json_schema", ["json_schema"] = jsonSchema };
    }

    private static object? BuildToolChoice(
        ChatToolMode? toolMode,
        IReadOnlyList<OpenRouterTool>? tools)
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

    private static string MapEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        // High and ExtraHigh both map to OpenRouter's highest available level.
        _ => "high"
    };

    private static JsonElement? ParseReasoningDetails(string? protectedData)
    {
        if (string.IsNullOrEmpty(protectedData))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(protectedData);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendRequestAsync(
        OpenRouterRequest requestBody,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(requestBody, JsonOptions);
        for (var attempt = 0; ; attempt++)
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                // Streaming responses must be returned as soon as the headers arrive.
                // PostAsync uses ResponseContentRead, which buffers the complete SSE
                // body before this method can start reading individual data lines.
                using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
                {
                    Content = content
                };
                response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new LariException(LariErrorCategory.Cancelled, "The request to OpenRouter was cancelled.");
            }
            catch (HttpRequestException ex)
            {
                throw new LariException(LariErrorCategory.ModelUnavailable,
                    "Could not connect to OpenRouter.", ex);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests
                && attempt < MaxRateLimitRetries)
            {
                var retryDelay = GetRateLimitRetryDelay(response.Headers.RetryAfter, attempt);
                response.Dispose();
                try
                {
                    await Task.Delay(retryDelay, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new LariException(LariErrorCategory.Cancelled, "The request to OpenRouter was cancelled.");
                }

                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                await ThrowForErrorResponseAsync(response, requestBody.Model, _options.ApiKey, cancellationToken);
            }

            return response;
        }
    }

    private static TimeSpan GetRateLimitRetryDelay(RetryConditionHeaderValue? retryAfter, int attempt)
    {
        var requestedDelay = retryAfter?.Delta
            ?? (retryAfter?.Date is { } retryAt ? retryAt - DateTimeOffset.UtcNow : null);
        if (requestedDelay is { } delay && delay >= TimeSpan.Zero)
        {
            return delay <= MaxRateLimitRetryDelay ? delay : MaxRateLimitRetryDelay;
        }

        return attempt == 0 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(5);
    }

    private static async Task ThrowForErrorResponseAsync(
        HttpResponseMessage response,
        string model,
        string apiKey,
        CancellationToken cancellationToken)
    {
        OpenRouterErrorDetail? error = null;
        try
        {
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            error = JsonSerializer.Deserialize<OpenRouterErrorResponse>(
                responseBody, JsonOptions)?.Error;
        }
        catch (JsonException)
        {
            // Best-effort: OpenRouter or an intermediary can return a non-JSON error body.
        }

        // The text is the provider's (or an intermediary's) and ends up in logs, the UI and the model context, so it is bounded.
        const int maxDetailCharacters = 2_000;
        var detail = error?.Message is { } text ? OutboundHttp.Redact(text, apiKey) : null;
        if (detail is { Length: > maxDetailCharacters })
        {
            detail = $"{detail[..maxDetailCharacters]}... [truncated]";
        }

        var category = response.StatusCode switch
        {
            HttpStatusCode.RequestEntityTooLarge => LariErrorCategory.ContextLimitExceeded,
            HttpStatusCode.Unauthorized => LariErrorCategory.Unauthorized,
            HttpStatusCode.Forbidden => LariErrorCategory.Unauthorized,
            HttpStatusCode.PaymentRequired => LariErrorCategory.ProviderQuotaExceeded,
            HttpStatusCode.TooManyRequests => LariErrorCategory.RateLimited,
            HttpStatusCode.ServiceUnavailable => LariErrorCategory.ModelUnavailable,
            HttpStatusCode.GatewayTimeout => LariErrorCategory.ModelUnavailable,
            HttpStatusCode.BadGateway => LariErrorCategory.ModelUnavailable,
            HttpStatusCode.BadRequest => IsContextOverflow(error)
                ? LariErrorCategory.ContextLimitExceeded
                : LariErrorCategory.InvalidRequest,
            HttpStatusCode.NotFound => LariErrorCategory.InvalidRequest,
            _ => LariErrorCategory.InternalError
        };

        var message = response.StatusCode == HttpStatusCode.NotFound
            ? detail is not null
                ? $"OpenRouter could not use model '{model}' (HTTP 404): {detail}"
                : $"OpenRouter could not find model '{model}' (HTTP 404). Verify OPENROUTER_MODEL against https://openrouter.ai/models."
            : detail is not null
                ? $"OpenRouter error ({(int)response.StatusCode}): {detail}"
                : $"OpenRouter returned HTTP {(int)response.StatusCode}.";

        response.Dispose();
        throw new LariException(category, message);
    }

    // The typed "error_type" decides when OpenRouter sends one. Otherwise the text does, including the upstream body that
    // hides behind a message such as "Provider returned error".
    private static bool IsContextOverflow(OpenRouterErrorDetail? error)
    {
        if (error is null)
        {
            return false;
        }

        return MetadataText(error, "error_type") switch
        {
            "context_length_exceeded" => true,
            "rate_limit_exceeded" or "token_limit_exceeded" or "max_tokens_exceeded" or "string_too_long" => false,
            _ => ContextOverflowMessage.Matches(error.Message) || ContextOverflowMessage.Matches(MetadataText(error, "raw"))
        };
    }

    private static string? MetadataText(OpenRouterErrorDetail error, string name)
    {
        if (error.Metadata is not { ValueKind: JsonValueKind.Object } metadata || !metadata.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
    }

    private static ChatFinishReason? MapFinishReason(string? reason) =>
        reason switch
        {
            "stop" => ChatFinishReason.Stop,
            "length" or "model_context_window_exceeded" => ChatFinishReason.Length,
            "tool_calls" or "function_call" => ChatFinishReason.ToolCalls,
            "content_filter" => ChatFinishReason.ContentFilter,
            null or "" => null,
            _ => new ChatFinishReason(reason)
        };

    private static UsageDetails? MapUsage(OpenRouterUsage? usage)
    {
        if (usage is null)
        {
            return null;
        }

        // OpenRouter's prompt_tokens includes the cached tokens and the tokens written to the cache. Report only the plain input here,
        // the cached part as the cache read and the written part as the cache write, so pricing does not charge any of them twice.
        var cachedTokens = usage.PromptDetails?.CachedTokens;
        var writtenTokens = usage.PromptDetails?.CacheWriteTokens;
        var uncachedInput = Math.Max(0, usage.PromptTokens - Math.Max(0, cachedTokens ?? 0) - Math.Max(0, writtenTokens ?? 0));

        // completion_tokens already includes the reasoning tokens, which are billed as output; the count is informational.
        var reasoningTokens = usage.CompletionDetails?.ReasoningTokens;
        var details = new UsageDetails
        {
            InputTokenCount = uncachedInput,
            OutputTokenCount = usage.CompletionTokens,
            TotalTokenCount = usage.TotalTokens,
            CachedInputTokenCount = cachedTokens,
            ReasoningTokenCount = reasoningTokens is > 0 ? reasoningTokens : null
        };
        if (writtenTokens is > 0)
        {
            (details.AdditionalCounts ??= [])["cache_write_input_tokens"] = writtenTokens.Value;
        }

        // The counts are integers, so the dollars travel in billionths.
        if (usage.Cost is { } cost && cost >= 0 && cost < 1_000_000_000m)
        {
            (details.AdditionalCounts ??= [])["reported_cost_usd_nanos"] = (long)Math.Round(cost * 1_000_000_000m);
        }

        return details;
    }

    /// <summary>
    /// Lists the chat models of the catalog (<c>GET {BaseUrl}/models</c>) with context length, the prompt and completion prices as
    /// OpenRouter states them (a price that is not a number is left empty) and the supported parameters. A failed answer throws
    /// <see cref="HttpRequestException"/>; an answer without data yields an empty list.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The models in the order OpenRouter returned them.</returns>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var modelsEndpoint = $"{_options.BaseUrl.TrimEnd('/')}/models";
        using var response = await _httpClient.GetAsync(modelsEndpoint, cancellationToken);
        response.EnsureSuccessStatusCode();

        var models = await response.Content.ReadFromJsonAsync<OpenRouterModelsResponse>(JsonOptions, cancellationToken);

        if (models?.Data == null) return Array.Empty<LariModelInfo>();

        return models.Data.Select(m => new LariModelInfo(
            m.Id,
            m.Name,
            m.Description,
            m.ContextLength,
            ParsePrice(m.Pricing?.Prompt),
            ParsePrice(m.Pricing?.Completion),
            m.SupportedParameters,
            Capabilities: m.Architecture?.InputModalities is { } modalities
                ? new Dictionary<string, bool> { ["image_input"] = modalities.Contains("image", StringComparer.OrdinalIgnoreCase) }
                : null
        )).ToList();
    }

    /// <summary>Reads an OpenRouter price string (a plain or exponent decimal such as <c>0.000003</c>) independent of the host culture; <see langword="null"/> when blank or not a number.</summary>
    internal static decimal? ParsePrice(string? value)
        => decimal.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var price) ? price : null;

    /// <summary>
    /// Lists the models of one kind: <c>chat</c> (the default list), <c>embedding</c> (<c>/embeddings/models</c>), or
    /// <c>image</c>, <c>speech</c> and <c>video</c> (the <c>output_modalities</c> filter of <c>/models</c>, and
    /// <c>/videos/models</c>). A kind OpenRouter does not list yields an empty list.
    /// </summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(string kind, CancellationToken cancellationToken = default)
    {
        var path = kind switch
        {
            "chat" => null,
            "embedding" => "/embeddings/models",
            "image" => "/models?output_modalities=image",
            "speech" => "/models?output_modalities=audio",
            "video" => "/videos/models",
            _ => string.Empty
        };
        if (path is null)
        {
            return await ListModelsAsync(cancellationToken);
        }

        if (path.Length == 0)
        {
            return [];
        }

        using var response = await _httpClient.GetAsync(_options.BaseUrl.TrimEnd('/') + path, cancellationToken);
        response.EnsureSuccessStatusCode();
        var models = await response.Content.ReadFromJsonAsync<OpenRouterModelsResponse>(JsonOptions, cancellationToken);
        return models?.Data is null
            ? []
            : models.Data
                .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                .Select(model => new LariModelInfo(model.Id, string.IsNullOrWhiteSpace(model.Name) ? model.Id : model.Name, model.Description, model.ContextLength, Kind: kind))
                .ToList();
    }

    private sealed class ToolCallBuilder
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public System.Text.StringBuilder Arguments { get; } = new();
    }
}
