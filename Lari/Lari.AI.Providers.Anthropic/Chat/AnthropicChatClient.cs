using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>Client for the Anthropic Messages API.</summary>
public sealed class AnthropicChatClient : IChatClient, ILariModelProvider
{
    private static readonly SocketsHttpHandler SharedHandler = new() { AllowAutoRedirect = false };
    private readonly AnthropicOptions _options;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly AnthropicModelCatalogCache? _catalog;
    private readonly string _catalogKey;
    private readonly ILogger _logger;
    private readonly AnthropicRetryEnvironment _retryEnvironment;
    private static readonly ConcurrentDictionary<string, byte> LoggedOnce = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] EffortOrder = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>Creates a client for the Anthropic Messages API.</summary>
    /// <param name="options">Key, model, base URL, API version, token ceiling and retry settings.</param>
    /// <param name="client">HTTP client to use; when null the client builds its own (10-minute timeout, no redirects) and disposes it with itself. A supplied client is not disposed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">Blank key or model, a base URL that is not https (http only for loopback with <see cref="AnthropicOptions.AllowInsecureLoopback"/>, no user info, query or fragment), or an API version not in <c>yyyy-MM-dd</c> form.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Non-positive <see cref="AnthropicOptions.MaxOutputTokens"/>, <see cref="AnthropicOptions.MaxRetries"/> outside 0 to 5, or a negative retry delay.</exception>
    public AnthropicChatClient(AnthropicOptions options, HttpClient? client = null)
        : this(options, client, ownsClient: client is null)
    {
    }

    internal AnthropicChatClient(AnthropicOptions options, HttpClient? client, bool ownsClient, AnthropicModelCatalogCache? catalog = null, ILogger? logger = null, AnthropicRetryEnvironment? retryEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ApiKey) || string.IsNullOrWhiteSpace(options.Model))
            throw new ArgumentException("Anthropic API key and model are required.", nameof(options));
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && options.AllowInsecureLoopback && IsLoopbackHost(uri)))
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Anthropic base URL must be an https URL (http only for a loopback host with AllowInsecureLoopback).", nameof(options));
        if (options.MaxOutputTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxOutputTokens must be positive.");
        if (options.MaxRetries is < 0 or > 5)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRetries must be between 0 and 5.");
        if (options.RetryBaseDelayMs < 0 || options.RetryMaxDelayMs < 0 || options.MaxRetryAfterSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Retry delays must not be negative.");
        if (!DateOnly.TryParseExact(options.ApiVersion, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ArgumentException("Anthropic API version must use the yyyy-MM-dd format.", nameof(options));
        _options = options;
        _ownsClient = ownsClient;
        _catalog = catalog;
        _logger = logger ?? NullLogger.Instance;
        _retryEnvironment = retryEnvironment ?? AnthropicRetryEnvironment.Default;
        _catalogKey = AnthropicModelCatalogCache.KeyFor(options.BaseUrl, options.WorkspaceId, options.ApiKey);
        _client = client ?? new HttpClient(SharedHandler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    /// <inheritdoc/>
    /// <remarks>Sends one non-streaming <c>messages</c> request, retrying transient failures as configured by the options. Thinking blocks are returned as reasoning content with their signature packed into <c>ProtectedData</c>. Provider notes (cache, routing, stop details) are returned in <c>AdditionalProperties</c> under <c>lari.anthropic.*</c> keys.</remarks>
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(chatMessages, options);
        var notes = request.Notes;
        using var response = await SendAsync(request.Body, new RetryState(notes), cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = json.RootElement;
        var output = new ChatMessage(ChatRole.Assistant, string.Empty);
        var sawThinking = false;
        foreach (var block in root.GetProperty("content").EnumerateArray())
        {
            var type = block.GetProperty("type").GetString();
            if (type is "thinking" or "redacted_thinking") sawThinking = true;
            if (type == "thinking")
            {
                var text = block.GetProperty("thinking").GetString() ?? string.Empty;
                output.Contents.Add(new TextReasoningContent(text)
                {
                    ProtectedData = ThinkingEnvelope.Pack([ThinkingBlock(text, block.TryGetProperty("signature", out var sig) ? sig.GetString() : null)])
                });
            }
            else if (type == "redacted_thinking")
            {
                var protectedBlock = new Dictionary<string, object?> { ["type"] = "redacted_thinking", ["data"] = block.GetProperty("data").GetString() };
                output.Contents.Add(new TextReasoningContent(string.Empty) { ProtectedData = ThinkingEnvelope.Pack([protectedBlock]) });
            }
            else if (type == "text") output.Contents.Add(new TextContent(block.GetProperty("text").GetString() ?? string.Empty));
            else if (type == "tool_use") output.Contents.Add(new FunctionCallContent(block.GetProperty("id").GetString()!, block.GetProperty("name").GetString()!, JsonSerializer.Deserialize<IDictionary<string, object?>>(block.GetProperty("input"))));
            else NoteSkippedBlock(type, notes);
        }
        var usage = root.TryGetProperty("usage", out var usageElement) ? ReadUsage(usageElement, null) : null;
        if (root.TryGetProperty("usage", out var routingUsage)) ReadRouting(routingUsage, notes);
        if (request.CachingActive && CacheWasInactive(usage))
            notes["lari.anthropic.cache_inactive"] = "below_minimum_or_changed_prefix";
        var stop = root.TryGetProperty("stop_reason", out var s) ? s.GetString() : null;
        if (root.TryGetProperty("stop_details", out var stopDetails) && StopDetails(stopDetails) is { } detailsText)
            notes["lari.anthropic.stop_details"] = detailsText;
        if (stop == "max_tokens" && sawThinking
            && !output.Contents.Any(content => content is TextContent { Text.Length: > 0 } or FunctionCallContent))
            notes["lari.anthropic.truncated_by_thinking"] = true;
        return new ChatResponse(output)
        {
            ResponseId = root.GetProperty("id").GetString(),
            ModelId = root.GetProperty("model").GetString(),
            Usage = usage,
            FinishReason = MapFinishReason(stop),
            AdditionalProperties = notes.Count > 0 ? notes : null
        };
    }

    private BuiltRequest BuildRequest(IEnumerable<ChatMessage> chatMessages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);
        var messages = chatMessages.ToList();
        var systemMessages = messages.Where(m => m.Role == ChatRole.System).ToList();
        if (systemMessages.Any(message => message.Contents.Any(content => content is not TextContent)))
            throw new NotSupportedException("Anthropic system messages support text content only.");
        var system = string.Join("\n", systemMessages.Select(m => m.Text));
        var bodyMessages = new List<object>();
        // True while the last assistant turn is an open tool round that carries no thinking block to replay.
        var openToolRoundWithoutThinking = false;
        var messageBreakpoints = new List<string>();
        foreach (var message in messages.Where(m => m.Role != ChatRole.System))
        {
            if (message.Role != ChatRole.User && message.Role != ChatRole.Assistant && message.Role != ChatRole.Tool)
                throw new NotSupportedException($"Anthropic message role {message.Role} is not supported.");
            var blocks = new List<object>();
            var toolResults = new List<object>();
            foreach (var content in message.Contents)
            {
                if (content is TextContent text)
                {
                    // The API rejects empty and whitespace-only text blocks.
                    if (!string.IsNullOrWhiteSpace(text.Text))
                        blocks.Add(new { type = "text", text = text.Text });
                }
                else if (content is FunctionCallContent call)
                {
                    if (message.Role != ChatRole.Assistant)
                        throw new NotSupportedException("Anthropic tool calls must be sent in an assistant-role message.");
                    blocks.Add(new { type = "tool_use", id = call.CallId, name = call.Name, input = AnthropicToolInput.Canonical(call.Arguments) });
                }
                else if (content is FunctionResultContent result)
                {
                    if (message.Role != ChatRole.Tool)
                        throw new NotSupportedException("Anthropic tool results must be sent in a tool-role message.");
                    var resultText = result.Result switch
                    {
                        null => string.Empty,
                        string textResult => textResult,
                        _ => JsonSerializer.Serialize(result.Result)
                    };
                    if (resultText.Length == 0 && result.Exception is { } failure)
                        resultText = Truncate(string.IsNullOrWhiteSpace(failure.Message) ? "The tool call failed." : failure.Message, 500);
                    toolResults.Add(new { type = "tool_result", tool_use_id = result.CallId, content = resultText, is_error = result.Exception is not null });
                }
                else if (content is TextReasoningContent reasoning)
                {
                    // Only this provider's own opaque blocks are replayed, in their original position and order.
                    // Reasoning text from other providers, or without the signed blocks, is dropped.
                    if (message.Role == ChatRole.Assistant && ThinkingEnvelope.TryUnpack(reasoning.ProtectedData, out var thinking))
                        blocks.AddRange(thinking);
                }
                else if (content is DataContent data)
                {
                    if (message.Role != ChatRole.User)
                        throw new NotSupportedException("Anthropic image and PDF attachments must be sent in a user-role message.");
                    blocks.Add(MapDataContent(data));
                }
                else if (content is UriContent uri)
                {
                    if (message.Role != ChatRole.User)
                        throw new NotSupportedException("Anthropic image URLs must be sent in a user-role message.");
                    blocks.Add(MapUriContent(uri));
                }
                else throw new NotSupportedException($"Anthropic content type {content.GetType().Name} is not supported.");
            }
            // Anthropic requires tool results before any other blocks in the user message.
            // Keep the order of parallel results; repeated Insert(0) silently reversed it.
            if (toolResults.Count > 0) blocks.InsertRange(0, toolResults);
            // An assistant turn with thinking must start with its thinking blocks. The runtime stores the turn as
            // text, then reasoning, then tool calls, so the signed blocks are moved to the front (stable order) when the turn does not already start with one: a turn kept in the API order, with thinking between tool calls, is replayed as it came.
            if (message.Role == ChatRole.Assistant && blocks.Count > 0 && !IsThinkingBlock(blocks[0]) && blocks.Any(IsThinkingBlock))
                blocks = [.. blocks.Where(IsThinkingBlock), .. blocks.Where(block => !IsThinkingBlock(block))];
            if (blocks.Count == 0)
                continue;
            if (_options.PromptCaching && _options.CacheMode == AnthropicCacheMode.Explicit && _options.CacheControlSupported
                && message.AdditionalProperties is { } messageProperties
                && messageProperties.TryGetValue(CacheBreakpointKey, out var requestedBreakpoint))
            {
                var breakpointTtl = requestedBreakpoint?.ToString();
                if (breakpointTtl is not ("5m" or "1h"))
                    throw LocalError(LariErrorCategory.InvalidRequest, "invalid_cache_breakpoint",
                        $"The cache breakpoint of a message must be \"5m\" or \"1h\", not \"{breakpointTtl}\".");
                blocks[^1] = WithCacheControl(blocks[^1], breakpointTtl);
                messageBreakpoints.Add(breakpointTtl);
            }
            bodyMessages.Add(new { role = message.Role == ChatRole.Assistant ? "assistant" : "user", content = blocks });
            if (message.Role == ChatRole.Assistant)
                openToolRoundWithoutThinking = message.Contents.Any(c => c is FunctionCallContent) && !blocks.Any(IsThinkingBlock);
        }
        if (bodyMessages.Count == 0)
            throw new LariException(LariErrorCategory.InvalidRequest, "Anthropic Messages API requires at least one non-empty user or assistant message.");
        var maxTokens = options?.MaxOutputTokens ?? _options.MaxOutputTokens;
        if (maxTokens <= 0) throw new LariException(LariErrorCategory.InvalidRequest, "Anthropic max output tokens must be positive.");
        var model = string.IsNullOrWhiteSpace(options?.ModelId) ? _options.Model : options!.ModelId!;
        var tools = options?.Tools?.OfType<AIFunction>().Select(f =>
        {
            var tool = new Dictionary<string, object?> { ["name"] = f.Name };
            if (!string.IsNullOrEmpty(f.Description)) tool["description"] = f.Description;
            tool["input_schema"] = f.JsonSchema;
            return tool;
        }).ToArray();
        var capabilities = GetCapabilities(model);
        var notes = new AdditionalPropertiesDictionary();
        var body = new Dictionary<string, object?> { ["model"] = model, ["max_tokens"] = maxTokens, ["messages"] = bodyMessages };
        var cachingActive = _options.PromptCaching;
        if (cachingActive && !_options.CacheControlSupported)
        {
            cachingActive = false;
            if (LoggedOnce.TryAdd("cache-control-unsupported", 0))
                _logger.LogInformation("Anthropic prompt caching is enabled but CacheControlSupported is false: cache_control is omitted.");
        }
        var explicitCaching = cachingActive && _options.CacheMode == AnthropicCacheMode.Explicit;
        var cacheTtl = _options.CacheTtl == AnthropicCacheTtl.OneHour ? "1h" : "5m";
        var breakpoints = new List<string>();
        if (cachingActive && !explicitCaching) body["cache_control"] = CacheControl(cacheTtl);
        if (!string.IsNullOrEmpty(system))
        {
            if (explicitCaching)
            {
                body["system"] = new object[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = system, ["cache_control"] = CacheControl(cacheTtl) } };
                breakpoints.Add(cacheTtl);
            }
            else body["system"] = system;
        }
        if (tools is { Length: > 0 } && options?.ToolMode is not NoneChatToolMode)
        {
            if (explicitCaching && _options.CacheTools)
            {
                tools[^1]["cache_control"] = CacheControl(cacheTtl);
                breakpoints.Insert(0, cacheTtl);
            }
            body["tools"] = tools;
            var required = options?.ToolMode as RequiredChatToolMode;
            if (required is not null && capabilities.ForcedToolChoice == false)
            {
                if (_options.ForcedToolChoicePolicy == AnthropicForcedToolChoicePolicy.Fail)
                    throw LocalError(LariErrorCategory.InvalidRequest, "forced_tool_choice_unsupported",
                        $"Model {model} does not support forced tool choice; use automatic tool choice or another model.");
                if (LoggedOnce.TryAdd("forced-tool-choice:" + model, 0))
                    _logger.LogWarning("Anthropic model {Model} does not support forced tool choice; the required tool mode is downgraded to auto.", model);
                notes["lari.anthropic.tool_choice_downgraded"] = "required->auto";
                required = null;
            }
            var toolChoice = new Dictionary<string, object?>();
            if (required is { RequiredFunctionName: { Length: > 0 } requiredName })
            {
                toolChoice["type"] = "tool";
                toolChoice["name"] = requiredName;
            }
            else toolChoice["type"] = required is not null ? "any" : "auto";
            if (options?.AllowMultipleToolCalls == false) toolChoice["disable_parallel_tool_use"] = true;
            body["tool_choice"] = toolChoice;
        }
        var (thinkingSent, thinkingActive) = ApplyThinking(body, options, capabilities, model, maxTokens, notes);
        if (thinkingActive && maxTokens < 1024 && LoggedOnce.TryAdd("small-max-tokens:" + model, 0))
            _logger.LogWarning("Anthropic thinking is active for {Model} but max_tokens is {MaxTokens}; thinking tokens count against max_tokens, so the answer can be cut off before any text.", model, maxTokens);

        // Manual thinking demands that the open tool round starts with a thinking block. When the runtime cleared the signed
        // payload on purpose (a skill added tools, a compaction rewrote the prefix) there is none to send, so thinking is off for
        // this one request instead of the API refusing it. Adaptive thinking has no such rule.
        if (openToolRoundWithoutThinking && body.TryGetValue("thinking", out var thinkingParameter) && thinkingParameter is not null
            && JsonSerializer.SerializeToNode(thinkingParameter)?["type"]?.GetValue<string>() == "enabled")
        {
            body["thinking"] = new { type = "disabled" };
            thinkingSent = false;
            notes["lari.anthropic.thinking_off_open_tool_round"] = true;
        }

        ApplyStructuredOutput(body, options, capabilities, model);

        if (options?.StopSequences is { Count: > 0 } stopSequences)
            body["stop_sequences"] = stopSequences;

        if (!thinkingSent) AddLegacySamplingParameters(body, options);
        else if (options is { } sampling && (sampling.Temperature is not null || sampling.TopP is not null || sampling.TopK is not null))
            _logger.LogInformation("Anthropic sampling parameters (temperature, top_p, top_k) were dropped because thinking is configured.");

        breakpoints.AddRange(messageBreakpoints);
        ValidateBreakpoints(breakpoints);
        if (cachingActive) HintMinimumCacheableLength(model, system, tools, bodyMessages);
        if (_options.LogRequestFingerprints)
            _logger.LogInformation("Anthropic request fingerprint (hashes and lengths only): {Fingerprint}", AnthropicRequestFingerprint.Describe(body));
        return new BuiltRequest(body, notes, cachingActive);
    }

    private static bool IsThinkingBlock(object block)
        => block is Dictionary<string, JsonElement> fields
            && fields.TryGetValue("type", out var type) && type.GetString() is "thinking" or "redacted_thinking";

    private const string CacheBreakpointKey = "lari.anthropic.cache_breakpoint";

    private static Dictionary<string, object?> CacheControl(string ttl)
    {
        var control = new Dictionary<string, object?> { ["type"] = "ephemeral" };
        if (ttl == "1h") control["ttl"] = "1h";
        return control;
    }

    private static object WithCacheControl(object block, string ttl)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(block)!.AsObject();
        node["cache_control"] = System.Text.Json.JsonSerializer.SerializeToNode(CacheControl(ttl));
        return node;
    }

    /// <summary>At most four explicit breakpoints, and a 1-hour breakpoint never after a 5-minute one (tools, system, messages).</summary>
    private static void ValidateBreakpoints(IReadOnlyList<string> breakpoints)
    {
        if (breakpoints.Count > 4)
            throw LocalError(LariErrorCategory.InvalidRequest, "too_many_cache_breakpoints",
                $"Anthropic allows at most 4 cache breakpoints; {breakpoints.Count} were requested.");
        var sawFiveMinutes = false;
        foreach (var ttl in breakpoints)
        {
            if (ttl == "1h" && sawFiveMinutes)
                throw LocalError(LariErrorCategory.InvalidRequest, "cache_ttl_order",
                    "A 1-hour cache breakpoint must not come after a 5-minute one (order: tools, system, messages).");
            if (ttl == "5m") sawFiveMinutes = true;
        }
    }

    /// <summary>
    /// The adapter does not count tokens. It estimates the cacheable prefix as characters / 3 and, when that is
    /// clearly (below half) under the model's minimum, logs once per model per hour.
    /// </summary>
    private void HintMinimumCacheableLength(string model, string system, Dictionary<string, object?>[]? tools, List<object> bodyMessages)
    {
        if (AnthropicCacheRules.MinimumCacheableTokens(model) is not { } minimum) return;
        long characters = system.Length;
        if (tools is { Length: > 0 }) characters += System.Text.Json.JsonSerializer.Serialize(tools).Length;
        for (var i = 0; i < bodyMessages.Count - 1; i++) characters += System.Text.Json.JsonSerializer.Serialize(bodyMessages[i]).Length;
        if (characters / 3 >= minimum / 2) return;
        if (LoggedOnce.TryAdd($"cache-minimum:{model}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600}", 0))
            _logger.LogInformation("Prompt caching is enabled but the prompt is probably below the {Minimum}-token minimum for {Model}.", minimum, model);
    }

    private static bool CacheWasInactive(UsageDetails? usage)
        => usage is not null && (usage.CachedInputTokenCount ?? 0) == 0
            && (usage.AdditionalCounts?.GetValueOrDefault("cache_write_input_tokens") ?? 0) == 0;

    /// <summary>
    /// Shapes the thinking part of the request from the model capabilities (cached list, then rule table).
    /// Unknown capabilities (null) never block: the request is sent as asked and the API answers.
    /// </summary>
    /// <returns><c>Sent</c>: a thinking configuration that suppresses sampling was sent; <c>Active</c>: the model will think.</returns>
    private (bool Sent, bool Active) ApplyThinking(Dictionary<string, object?> body, ChatOptions? options,
        AnthropicModelCapabilities capabilities, string model, int maxTokens, AdditionalPropertiesDictionary notes)
    {
        var defaultOn = AnthropicModelRules.IsClaude5(model);
        if (_options.ThinkingBudgetTokens is { } budget)
        {
            if (capabilities.ThinkingEnabled == false)
                throw LocalError(LariErrorCategory.InvalidRequest, "thinking_budget_unsupported",
                    $"Model {model} does not accept a manual thinking budget; use adaptive reasoning.");
            if (budget < 1024 || budget >= maxTokens)
                throw new LariException(LariErrorCategory.InvalidRequest, "Anthropic thinking budget must be at least 1024 and below max_tokens.");
            body["thinking"] = new { type = "enabled", budget_tokens = budget };
            return (true, true);
        }

        var reasoning = options?.Reasoning;
        if (reasoning?.Effort == ReasoningEffort.None)
        {
            // "No reasoning" must not mean "model default" on default-on models.
            if (capabilities.ThinkingDisabled == false)
            {
                notes["lari.anthropic.thinking_disabled_unsupported"] = true;
                return (false, true);
            }
            body["thinking"] = new { type = "disabled" };
            return (false, false);
        }

        if (reasoning is not null && (reasoning.Effort is not null || reasoning.Output is not null))
        {
            var thinking = new Dictionary<string, object?> { ["type"] = "adaptive" };
            if (reasoning.Output is { } output)
                thinking["display"] = output == ReasoningOutput.None ? "omitted" : "summarized";
            body["thinking"] = thinking;
            if (reasoning.Effort is { } effort)
            {
                var wanted = MapEffort(effort);
                var level = ClampEffort(wanted, capabilities.EffortLevels);
                if (level != wanted) notes["lari.anthropic.effort_adjusted"] = $"{wanted}->{level}";
                body["output_config"] = new Dictionary<string, object?> { ["effort"] = level };
            }
            return (true, true);
        }

        if (reasoning is null && !string.IsNullOrWhiteSpace(_options.DefaultEffort))
        {
            var level = _options.DefaultEffort.Trim().ToLowerInvariant();
            if (capabilities.EffortLevels.Contains(level))
                body["output_config"] = new Dictionary<string, object?> { ["effort"] = level };
        }
        return (false, defaultOn);
    }

    /// <summary>
    /// Sends a JSON Schema response format as <c>output_config.format</c>. The API enforces the schema itself, so the
    /// <c>Strict</c> flag has no counterpart. A model that reports no structured-output support, and a request for
    /// plain JSON (the API has no such mode), are refused before anything is sent. The schema is sent without the keywords the API
    /// rejects (<see cref="ProviderSafeSchema"/>); the caller still validates the answer against its full schema.
    /// </summary>
    private static void ApplyStructuredOutput(Dictionary<string, object?> body, ChatOptions? options,
        AnthropicModelCapabilities capabilities, string model)
    {
        if (!StructuredOutputErrors.TryGetRequest(options, out var request))
            return;
        if (request.Schema is not { } schema)
            throw StructuredOutputErrors.Unsupported("anthropic",
                "the Messages API has no plain JSON mode; give the response format a JSON Schema.");
        if (capabilities.StructuredOutputs == false)
            throw StructuredOutputErrors.Unsupported("anthropic",
                $"model {model} does not support structured outputs.");
        var config = body.TryGetValue("output_config", out var existing) && existing is Dictionary<string, object?> current
            ? current
            : new Dictionary<string, object?>();
        config["format"] = new Dictionary<string, object?> { ["type"] = "json_schema", ["schema"] = ProviderSafeSchema.Sanitize(schema, ProviderSchemaDialect.Anthropic) };
        body["output_config"] = config;
    }

    private static string ClampEffort(string wanted, IReadOnlySet<string> accepted)
    {
        if (accepted.Count == 0 || accepted.Contains(wanted)) return wanted;
        var index = Array.IndexOf(EffortOrder, wanted);
        if (index < 0) return wanted;
        for (var i = index - 1; i >= 0; i--)
            if (accepted.Contains(EffortOrder[i])) return EffortOrder[i];
        for (var i = index + 1; i < EffortOrder.Length; i++)
            if (accepted.Contains(EffortOrder[i])) return EffortOrder[i];
        return wanted;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static LariException LocalError(LariErrorCategory category, string code, string message)
    {
        var error = new LariException(category, message);
        error.Data["anthropic.error_code"] = code;
        return error;
    }

    private sealed record BuiltRequest(Dictionary<string, object?> Body, AdditionalPropertiesDictionary Notes, bool CachingActive);

    private void AddLegacySamplingParameters(Dictionary<string, object?> body, ChatOptions? options)
    {
        if (options is null || (options.Temperature is null && options.TopP is null && options.TopK is null)) return;

        var version = DateOnly.ParseExact(_options.ApiVersion, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var samplingRemoved = DateOnly.ParseExact(AnthropicOptions.DefaultApiVersion, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (version >= samplingRemoved)
            throw new LariException(LariErrorCategory.InvalidRequest,
                $"Anthropic API version {_options.ApiVersion} no longer supports temperature, top_p, or top_k. Use API version {AnthropicOptions.LegacySamplingApiVersion} for legacy sampling parameters.");

        if (options.Temperature is { } temperature) body["temperature"] = temperature;
        if (options.TopP is { } topP) body["top_p"] = topP;
        if (options.TopK is { } topK) body["top_k"] = topK;
    }

    private static object MapDataContent(DataContent data)
    {
        var mediaType = data.MediaType.ToLowerInvariant();
        if (IsImageMediaType(mediaType))
            return new { type = "image", source = new { type = "base64", media_type = mediaType, data = Convert.ToBase64String(data.Data.Span) } };
        if (mediaType == "application/pdf")
            return new { type = "document", source = new { type = "base64", media_type = mediaType, data = Convert.ToBase64String(data.Data.Span) } };
        throw new NotSupportedException($"Anthropic Messages API does not support the attached media type '{data.MediaType}'.");
    }

    private static object MapUriContent(UriContent uri)
    {
        var mediaType = uri.MediaType.ToLowerInvariant();
        if (!IsImageMediaType(mediaType))
            throw new NotSupportedException($"Anthropic URL content is supported only for images, not '{uri.MediaType}'.");
        if (uri.Uri.Scheme != Uri.UriSchemeHttps && uri.Uri.Scheme != Uri.UriSchemeHttp)
            throw new NotSupportedException("Anthropic image URLs must use HTTP or HTTPS.");
        return new { type = "image", source = new { type = "url", url = uri.Uri.ToString() } };
    }

    private static bool IsImageMediaType(string mediaType)
        => mediaType is "image/jpeg" or "image/png" or "image/gif" or "image/webp";

    private static string MapEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => "high"
    };

    private Task<HttpResponseMessage> SendAsync(Dictionary<string, object?> body, RetryState retry, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Post, "v1/messages", body, retry, cancellationToken);

    /// <summary>
    /// Sends one request, retrying transient failures (see <see cref="TryPlanRetry"/>). The request message is
    /// rebuilt for every attempt because a sent <see cref="HttpRequestMessage"/> cannot be reused.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Dictionary<string, object?>? body, RetryState retry, CancellationToken cancellationToken)
    {
        for (;;)
        {
            using var request = new HttpRequestMessage(method, BuildEndpointUri(path));
            request.Headers.Add("x-api-key", _options.ApiKey);
            request.Headers.Add("anthropic-version", _options.ApiVersion);
            if (!string.IsNullOrWhiteSpace(_options.WorkspaceId))
                request.Headers.Add("anthropic-workspace-id", _options.WorkspaceId);
            if (body is not null) request.Content = JsonContent.Create(body);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (Exception ex) when (IsTransientTransportFailure(ex, cancellationToken) && retry.Used < _options.MaxRetries)
            {
                var delay = PlanRetry(retry, "a connection error", null);
                await _retryEnvironment.Delay(delay, cancellationToken);
                continue;
            }
            if (response.IsSuccessStatusCode)
            {
                if (retry.Used > 0) retry.Notes["lari.anthropic.retry_count"] = retry.Used;
                return response;
            }
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                // The Location value can be a tenant-controlled host: it is never followed, logged or reported.
                response.Dispose();
                var redirect = new LariException(LariErrorCategory.ProviderError, "Anthropic API returned an unexpected redirect.");
                redirect.Data["anthropic.error_code"] = "unexpected_redirect";
                throw redirect;
            }
            AnthropicErrorInfo info;
            try
            {
                info = await AnthropicErrorInfo.ReadAsync(response, cancellationToken);
            }
            finally
            {
                response.Dispose();
            }
            // A signed thinking block is bound to the exact prefix it was produced for (system, tools and every earlier message).
            // When the host changed any of them between two model rounds (injected memory or context, a changed tool list) the API
            // refuses the replayed block; the documented recovery is to send the turn without its thinking blocks, so the request is
            // repeated once without them and the model thinks again.
            if (body is not null && !retry.ThinkingDropped && IsThinkingBindingMismatch(info) && TryDropThinkingBlocks(body))
            {
                retry.ThinkingDropped = true;
                retry.Notes["lari.anthropic.thinking_blocks_dropped"] = true;
                AnthropicDiagnostics.RecordThinkingBlocksDropped(AnthropicDiagnostics.ReasonBindingMismatch);
                _logger.LogWarning("Anthropic refused a replayed thinking block (bound to a different conversation); the request is repeated without the thinking blocks.");
                continue;
            }
            if (!TryPlanRetry(retry, info, out var wait)) throw info.ToException();
            await _retryEnvironment.Delay(wait, cancellationToken);
        }
    }

    private static bool IsThinkingBindingMismatch(AnthropicErrorInfo info)
        => info.HttpStatus == 400
            && info.Message is { } message
            && message.Contains("thinking", StringComparison.OrdinalIgnoreCase)
            && (message.Contains("different conversation", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Invalid `signature`", StringComparison.OrdinalIgnoreCase)
                || message.Contains("prefix_mismatch", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Removes every thinking and redacted_thinking block from the assistant messages of the request body. An assistant message
    /// that held nothing else is removed (the API rejects an empty content list). While a tool round is open (the last assistant
    /// message carries a tool call) the API demands that message to start with a thinking block when thinking is on, so the
    /// repeated request turns thinking off instead of failing with a second, different 400.
    /// </summary>
    internal static bool TryDropThinkingBlocks(Dictionary<string, object?> body)
    {
        if (!body.TryGetValue("messages", out var messages) || messages is null) return false;
        if (JsonSerializer.SerializeToNode(messages) is not System.Text.Json.Nodes.JsonArray array) return false;
        var changed = false;
        for (var position = array.Count - 1; position >= 0; position--)
        {
            if (array[position] is not System.Text.Json.Nodes.JsonObject message
                || message["role"]?.GetValue<string>() != "assistant"
                || message["content"] is not System.Text.Json.Nodes.JsonArray content) continue;
            for (var index = content.Count - 1; index >= 0; index--)
            {
                if (content[index] is System.Text.Json.Nodes.JsonObject block && block["type"]?.GetValue<string>() is "thinking" or "redacted_thinking")
                {
                    content.RemoveAt(index);
                    changed = true;
                }
            }
            if (content.Count == 0) array.RemoveAt(position);
        }
        if (!changed) return false;
        body["messages"] = array;
        var lastAssistant = array.OfType<System.Text.Json.Nodes.JsonObject>().LastOrDefault(m => m["role"]?.GetValue<string>() == "assistant");
        if (body.ContainsKey("thinking")
            && lastAssistant?["content"] is System.Text.Json.Nodes.JsonArray lastContent
            && lastContent.OfType<System.Text.Json.Nodes.JsonObject>().Any(block => block["type"]?.GetValue<string>() == "tool_use"))
        {
            body["thinking"] = new { type = "disabled" };
        }
        return true;
    }

    internal static bool IsLoopbackHost(Uri uri)
        => uri.IsLoopback
            || uri.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static bool IsTransientTransportFailure(Exception ex, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && (ex is HttpRequestException { StatusCode: null } || ex is OperationCanceledException);

    /// <summary>
    /// Decides whether a failed attempt is retried and how long to wait. Retried: 500, 502, 503, 504, 408, 529
    /// and 429 rate limits, plus streamed <c>overloaded_error</c>, <c>api_error</c>, <c>timeout_error</c> and
    /// <c>rate_limit_error</c>. Never retried: 400, 401, 402, 403, 404, 413, 422, 3xx, the spend-cap 429 and
    /// any <c>ProviderQuotaExceeded</c>. A <c>retry-after</c> above <c>MaxRetryAfterSeconds</c> ends the retries.
    /// </summary>
    private bool TryPlanRetry(RetryState state, AnthropicErrorInfo info, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (state.Used >= _options.MaxRetries || !IsRetryable(info)) return false;
        if (info.RetryAfter is { } retryAfter && retryAfter.TotalSeconds > _options.MaxRetryAfterSeconds) return false;
        delay = PlanRetry(state, info.HttpStatus is { } status ? $"HTTP {status}" : $"stream error {info.Type}", info, info.RetryAfter);
        return true;
    }

    private TimeSpan PlanRetry(RetryState state, string reason, AnthropicErrorInfo? info, TimeSpan? fixedDelay = null)
    {
        var delay = fixedDelay ?? TimeSpan.FromMilliseconds(
            _retryEnvironment.Random() * Math.Min(_options.RetryMaxDelayMs, _options.RetryBaseDelayMs * Math.Pow(2, state.Used)));
        state.Used++;
        _logger.LogInformation("Anthropic request retry {Attempt}/{Max} after {Reason} in {DelayMs} ms (request id {RequestId})",
            state.Used, _options.MaxRetries, reason, (long)delay.TotalMilliseconds, info?.RequestId ?? "unknown");
        return delay;
    }

    private static bool IsRetryable(AnthropicErrorInfo info)
    {
        if (AnthropicErrorInfo.Classify(info.HttpStatus, info.Type, info.Code, info.Message).Category == LariErrorCategory.ProviderQuotaExceeded)
            return false;
        if (info.HttpStatus is { } status)
            return status is 500 or 502 or 503 or 504 or 408 or 529
                || (status == 429 && info.Code != AnthropicErrorInfo.SpendLimitCode);
        return info.Type is "overloaded_error" or "api_error" or "timeout_error" or "rate_limit_error";
    }

    private sealed class RetryState(AdditionalPropertiesDictionary notes)
    {
        public int Used { get; set; }
        public TimeSpan? PendingDelay { get; set; }
        /// <summary>The replayed thinking blocks were already dropped once for this request.</summary>
        public bool ThinkingDropped { get; set; }
        public AdditionalPropertiesDictionary Notes { get; } = notes;
    }

    private Uri BuildEndpointUri(string path)
    {
        var baseUri = new Uri(_options.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var relativePath = basePath.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? path.StartsWith("v1/", StringComparison.Ordinal) ? path[3..] : path
            : path;
        return new Uri(baseUri, relativePath);
    }

    /// <inheritdoc/>
    /// <remarks>Streams server-sent events. A failed attempt is restarted with the retry backoff only while nothing has been yielded to the caller; a stream with no line for <see cref="AnthropicOptions.StreamIdleTimeoutSeconds"/> is abandoned.</remarks>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(chatMessages, options);
        request.Body["stream"] = true;
        var retry = new RetryState(request.Notes);
        for (;;)
        {
            // A stream is only restarted while nothing has been yielded to the caller; the attempt asks for
            // a restart through retry.PendingDelay instead of throwing.
            await foreach (var update in StreamAttemptAsync(request, retry, cancellationToken).ConfigureAwait(false))
                yield return update;
            if (retry.PendingDelay is not { } delay) yield break;
            retry.PendingDelay = null;
            await _retryEnvironment.Delay(delay, cancellationToken);
        }
    }

    private async IAsyncEnumerable<ChatResponseUpdate> StreamAttemptAsync(BuiltRequest request, RetryState retry, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var notes = request.Notes;
        using var response = await SendAsync(request.Body, retry, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var state = new StreamState { CachingActive = request.CachingActive };

        // Idle timeout: a stalled stream hangs until cancelled otherwise. The timer is re-armed before every
        // read and on every received line (ping events and comments included).
        var idleTimeout = TimeSpan.FromSeconds(_options.StreamIdleTimeoutSeconds);
        using var idle = idleTimeout > TimeSpan.Zero ? new CancellationTokenSource(idleTimeout, _retryEnvironment.Time) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle?.Token ?? CancellationToken.None);
        void Rearm() => idle?.CancelAfter(idleTimeout);

        await using var events = ReadSseEventsAsync(reader, Rearm, linked.Token).GetAsyncEnumerator(linked.Token);
        Exception? failure = null;
        while (!state.Complete && !state.RetryRequested)
        {
            // yield return cannot appear in a try block with a catch clause: the processing runs inside the try,
            // the updates it produced are yielded after it, and a failure is rethrown only after the partial
            // usage (billed by the provider whether or not the stream finished) has been yielded.
            try
            {
                Rearm();
                if (!await events.MoveNextAsync()) break;
                ProcessStreamEvent(events.Current, state, retry, notes);
            }
            catch (OperationCanceledException) when (idle is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
            {
                failure = LocalError(LariErrorCategory.ModelUnavailable, "stream_idle_timeout",
                    $"Anthropic stream was idle for {_options.StreamIdleTimeoutSeconds} seconds.");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            foreach (var pending in state.Pending) yield return pending;
            state.Pending.Clear();
            if (failure is not null) break;
        }

        if (state.RetryRequested)
        {
            retry.PendingDelay = state.RetryDelay;
            yield break;
        }
        if (failure is null && !state.Complete)
            failure = new LariException(LariErrorCategory.ProviderError, "Anthropic stream ended before message_stop.");
        if (failure is not null)
        {
            if (state.Usage is not null)
                yield return PartialUsage(state, notes);
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
        if (state.Usage is not null)
        {
            var update = new ChatResponseUpdate { ResponseId = state.ResponseId, ModelId = state.ModelId };
            update.Contents.Add(new UsageContent(state.Usage)
            {
                AdditionalProperties = state.Routing.Count > 0 ? new AdditionalPropertiesDictionary(state.Routing) : null
            });
            yield return WithNotes(update, notes);
        }
    }

    /// <summary>
    /// The usage captured so far. It is a lower bound: output tokens are those of the last reported
    /// <c>message_delta</c> (or <c>message_start</c>), so text generated after it is not counted.
    /// </summary>
    private static ChatResponseUpdate PartialUsage(StreamState state, AdditionalPropertiesDictionary notes)
    {
        var update = new ChatResponseUpdate { ResponseId = state.ResponseId, ModelId = state.ModelId };
        update.Contents.Add(new UsageContent(state.Usage!)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary(state.Routing) { ["lari.usage.partial"] = true }
        });
        update.AdditionalProperties = new AdditionalPropertiesDictionary(notes) { ["lari.usage.partial"] = true };
        return update;
    }

    private void ProcessStreamEvent(string payload, StreamState st, RetryState retry, AdditionalPropertiesDictionary notes)
    {
        JsonDocument frame;
        try { frame = JsonDocument.Parse(payload); }
        catch (JsonException ex) { throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent an invalid stream event.", ex); }
        using (frame)
        {
            var item = frame.RootElement;
            if (!item.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
                return;
            var type = typeElement.GetString();
            if (type == "error")
            {
                var errorInfo = AnthropicErrorInfo.FromStreamEvent(item);
                if (!st.HasContent && TryPlanRetry(retry, errorInfo, out var streamDelay))
                {
                    st.RetryRequested = true;
                    st.RetryDelay = streamDelay;
                    return;
                }
                throw errorInfo.ToException();
            }
            if (type is not ("message_start" or "ping")) st.HasContent = true;
            if (type == "message_start")
            {
                var message = item.GetProperty("message");
                st.ResponseId = message.GetProperty("id").GetString();
                st.ModelId = message.GetProperty("model").GetString();
                if (message.TryGetProperty("usage", out var initialUsage))
                {
                    st.Usage = ReadUsage(initialUsage, st.Usage);
                    ApplyRouting(initialUsage, st, notes);
                }
            }
            else if (type == "content_block_start")
            {
                var block = item.GetProperty("content_block");
                var blockType = block.GetProperty("type").GetString();
                var index = item.GetProperty("index").GetInt32();
                if (blockType is "thinking" or "redacted_thinking") st.SawThinking = true;
                if (blockType == "tool_use")
                {
                    st.SawOutput = true;
                    st.Calls.Add(index, new ToolCall(block.GetProperty("id").GetString()!, block.GetProperty("name").GetString()!));
                }
                else if (blockType == "thinking")
                    st.Thinking[index] = new ThinkingState();
                else if (blockType == "redacted_thinking")
                {
                    var protectedBlock = new Dictionary<string, object?> { ["type"] = "redacted_thinking", ["data"] = block.GetProperty("data").GetString() };
                    var sealedUpdate = new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant };
                    sealedUpdate.Contents.Add(new TextReasoningContent(string.Empty) { ProtectedData = ThinkingEnvelope.Pack([protectedBlock]) });
                    st.Pending.Add(sealedUpdate);
                }
                else if (blockType != "text")
                {
                    st.Skipped.Add(index);
                    NoteSkippedBlock(blockType, notes);
                }
            }
            else if (type == "content_block_delta")
            {
                if (st.Skipped.Contains(item.GetProperty("index").GetInt32())) return;
                var delta = item.GetProperty("delta");
                var deltaType = delta.GetProperty("type").GetString();
                if (deltaType == "text_delta")
                {
                    var text = delta.GetProperty("text").GetString() ?? string.Empty;
                    if (text.Length > 0)
                    {
                        st.SawOutput = true;
                        var update = new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant };
                        update.Contents.Add(new TextContent(text));
                        st.Pending.Add(update);
                    }
                }
                else if (deltaType == "input_json_delta")
                {
                    if (!st.Calls.TryGetValue(item.GetProperty("index").GetInt32(), out var call))
                        throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent tool arguments without a tool block.");
                    call.Arguments.Append(delta.GetProperty("partial_json").GetString());
                }
                else if (deltaType is "thinking_delta" or "signature_delta")
                {
                    if (!st.Thinking.TryGetValue(item.GetProperty("index").GetInt32(), out var state))
                        throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent thinking data without a thinking block.");
                    if (deltaType == "signature_delta") state.Signature = delta.GetProperty("signature").GetString();
                    else
                    {
                        var thought = delta.GetProperty("thinking").GetString() ?? string.Empty;
                        state.Text.Append(thought);
                        if (thought.Length > 0)
                        {
                            var update = new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant };
                            update.Contents.Add(new TextReasoningContent(thought));
                            st.Pending.Add(update);
                        }
                    }
                }
            }
            else if (type == "content_block_stop")
            {
                var index = item.GetProperty("index").GetInt32();
                if (st.Skipped.Remove(index)) return;
                if (st.Thinking.Remove(index, out var finished))
                {
                    var block = ThinkingBlock(finished.Text.ToString(), finished.Signature);
                    var sealedUpdate = new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant };
                    sealedUpdate.Contents.Add(new TextReasoningContent(string.Empty) { ProtectedData = ThinkingEnvelope.Pack([block]) });
                    st.Pending.Add(sealedUpdate);
                }
                else if (st.Calls.Remove(index, out var call))
                {
                    IDictionary<string, object?>? arguments;
                    try { arguments = JsonSerializer.Deserialize<IDictionary<string, object?>>(call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString()); }
                    catch (JsonException)
                    {
                        // Cut-off JSON is a truncation when the stop reason says so; the stop reason arrives
                        // with the following message_delta, so the verdict is deferred until then.
                        st.InvalidCall = call;
                        return;
                    }
                    var update = new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant };
                    update.Contents.Add(new FunctionCallContent(call.Id, call.Name, arguments));
                    st.Pending.Add(update);
                }
            }
            else if (type == "message_delta")
            {
                if (item.TryGetProperty("usage", out var deltaUsage))
                {
                    st.Usage = ReadUsage(deltaUsage, st.Usage);
                    ApplyRouting(deltaUsage, st, notes);
                }
                var delta = item.GetProperty("delta");
                var stopReason = delta.TryGetProperty("stop_reason", out var stop) ? stop.GetString() : null;
                var reason = MapFinishReason(stopReason);
                if (st.CachingActive && stopReason is not null && CacheWasInactive(st.Usage))
                    notes["lari.anthropic.cache_inactive"] = "below_minimum_or_changed_prefix";
                if (stopReason == "max_tokens" && st.SawThinking && !st.SawOutput)
                    notes["lari.anthropic.truncated_by_thinking"] = true;
                if (delta.TryGetProperty("stop_details", out var details) && StopDetails(details) is { } detailsText)
                    notes["lari.anthropic.stop_details"] = detailsText;
                if (stopReason is "max_tokens" or "model_context_window_exceeded")
                {
                    // A tool call cut off by the output ceiling is reported as truncation, never as a call.
                    var cut = st.InvalidCall ?? st.Calls.Values.FirstOrDefault();
                    if (cut is not null)
                    {
                        notes["lari.anthropic.truncated_tool_call"] = cut.Name;
                        st.Calls.Clear();
                        st.InvalidCall = null;
                    }
                    st.Truncated = true;
                }
                else if (st.InvalidCall is not null)
                    throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent invalid tool arguments.");
                if (reason is not null)
                    st.Pending.Add(WithNotes(new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, FinishReason = reason }, notes));
            }
            else if (type == "message_stop")
            {
                if (st.InvalidCall is not null) throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent invalid tool arguments.");
                if (st.Truncated) st.Thinking.Clear();
                if (st.Calls.Count > 0) throw new LariException(LariErrorCategory.ProviderError, "Anthropic ended the stream with incomplete tool calls.");
                if (st.Thinking.Count > 0) throw new LariException(LariErrorCategory.ProviderError, "Anthropic ended the stream with an incomplete thinking block.");
                st.Complete = true;
            }
        }
    }

    private void ApplyRouting(JsonElement usage, StreamState st, AdditionalPropertiesDictionary notes)
    {
        ReadRouting(usage, st.Routing);
        foreach (var (key, value) in st.Routing) notes[key] = value;
    }

    private void NoteSkippedBlock(string? blockType, AdditionalPropertiesDictionary notes)
    {
        var name = blockType is not null && System.Text.RegularExpressions.Regex.IsMatch(blockType, "^[a-z_0-9]{1,64}$") ? blockType : "unknown";
        if (LoggedOnce.TryAdd("skipped-block:" + name, 0))
            _logger.LogWarning("Anthropic returned a content block of the unsupported type {BlockType}; it was skipped.", name);
        var known = notes.TryGetValue("lari.anthropic.skipped_blocks", out var value) ? value as string : null;
        if (known is null) notes["lari.anthropic.skipped_blocks"] = name;
        else if (!known.Split(',').Contains(name)) notes["lari.anthropic.skipped_blocks"] = known + "," + name;
    }

    /// <summary>The refusal category of <c>stop_details</c>, sanitized and at most 200 characters.</summary>
    private static string? StopDetails(JsonElement details)
    {
        string? text = null;
        if (details.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "category", "type" })
                if (details.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String) { text = value.GetString(); break; }
        }
        else if (details.ValueKind == JsonValueKind.String) text = details.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : clean.Length <= 200 ? clean : clean[..200];
    }

    private sealed class StreamState
    {
        public Dictionary<int, ToolCall> Calls { get; } = new();
        public Dictionary<int, ThinkingState> Thinking { get; } = new();
        public HashSet<int> Skipped { get; } = new();
        public List<ChatResponseUpdate> Pending { get; } = new();
        public UsageDetails? Usage { get; set; }
        public string? ResponseId { get; set; }
        public string? ModelId { get; set; }
        public bool Complete { get; set; }
        public bool SawThinking { get; set; }
        public bool SawOutput { get; set; }
        public bool HasContent { get; set; }
        public bool Truncated { get; set; }
        public bool RetryRequested { get; set; }
        public TimeSpan RetryDelay { get; set; }
        public ToolCall? InvalidCall { get; set; }
        public Dictionary<string, object?> Routing { get; } = new();
        public bool CachingActive { get; init; }
    }

    private static ChatResponseUpdate WithNotes(ChatResponseUpdate update, AdditionalPropertiesDictionary notes)
    {
        if (notes.Count == 0) return update;
        update.AdditionalProperties = new AdditionalPropertiesDictionary(notes);
        return update;
    }

    private static async IAsyncEnumerable<string> ReadSseEventsAsync(
        StreamReader reader,
        Action onLine,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var data = new StringBuilder();
        long totalBytes = 0;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            onLine();
            totalBytes += Encoding.UTF8.GetByteCount(line) + 1;
            if (totalBytes > 50_000_000 || line.Length > 1_000_000)
                throw new LariException(LariErrorCategory.ProviderError, "Anthropic stream exceeded the allowed size.");
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return data.ToString();
                    data.Clear();
                }
                continue;
            }
            if (line[0] == ':' || !line.StartsWith("data:", StringComparison.Ordinal)) continue;
            if (data.Length > 0) data.Append('\n');
            var valueStart = line.Length > 5 && line[5] == ' ' ? 6 : 5;
            data.Append(line.AsSpan(valueStart));
        }

        // SSE dispatches a pending event at EOF even when the peer omits the final blank line.
        if (data.Length > 0) yield return data.ToString();
    }

    /// <summary>
    /// Lists available models from <c>GET /v1/models</c>, following pagination. Retired models are dropped;
    /// deprecated ones are listed only with <see cref="AnthropicOptions.IncludeDeprecatedModels"/> (the
    /// configured model is always listed). The result is cached per credential.
    /// </summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await GetCatalogAsync(cancellationToken);
        return catalog
            .Select(model => model.Info)
            .Where(info => !string.Equals(info.Lifecycle, "retired", StringComparison.OrdinalIgnoreCase))
            .Where(info => _options.IncludeDeprecatedModels
                || !string.Equals(info.Lifecycle, "deprecated", StringComparison.OrdinalIgnoreCase)
                || string.Equals(info.Id, _options.Model, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Capabilities of a model: the cached model list first, then the rule table. Never triggers a list call.
    /// </summary>
    internal AnthropicModelCapabilities GetCapabilities(string modelId)
        => _catalog?.TryGetCapabilities(_catalogKey, modelId) ?? AnthropicModelRules.For(modelId);

    private async Task<IReadOnlyList<AnthropicCatalogModel>> GetCatalogAsync(CancellationToken cancellationToken)
    {
        var ttl = TimeSpan.FromMinutes(Math.Max(0, _options.ModelCatalogCacheMinutes));
        if (_catalog is null || ttl == TimeSpan.Zero)
            return await FetchCatalogAsync(cancellationToken);
        if (_catalog.TryGet(_catalogKey, ttl) is { } fresh) return fresh;
        if (_catalog.RecentFailure(_catalogKey) is { } recent)
        {
            if (_catalog.TryGet(_catalogKey, ttl, allowStale: true) is { } staleEntry) return staleEntry;
            throw new LariException(recent.Category, recent.Message) { RetryAfter = recent.RetryAfter };
        }
        try
        {
            var models = await FetchCatalogAsync(cancellationToken);
            _catalog.Store(_catalogKey, models);
            return models;
        }
        catch (LariException ex)
        {
            _catalog.RecordFailure(_catalogKey, ex);
            if (_catalog.TryGet(_catalogKey, ttl, allowStale: true) is { } staleEntry) return staleEntry;
            throw;
        }
    }

    private async Task<IReadOnlyList<AnthropicCatalogModel>> FetchCatalogAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 1000;
        const int maxPages = 100;
        var models = new List<AnthropicCatalogModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        for (var page = 0; page < maxPages; page++)
        {
            var path = $"v1/models?limit={pageSize}" + (after is null ? string.Empty : $"&after_id={Uri.EscapeDataString(after)}");
            using var response = await SendAsync(HttpMethod.Get, path, null, new RetryState(new AdditionalPropertiesDictionary()), cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = json.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new LariException(LariErrorCategory.ProviderError, "Anthropic returned an invalid model list.");
            foreach (var item in data.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idElement) || idElement.GetString() is not { Length: > 0 } id || !seen.Add(id))
                    continue;
                var name = item.TryGetProperty("display_name", out var display) && display.GetString() is { Length: > 0 } text ? text : id;
                var contextLength = item.TryGetProperty("max_input_tokens", out var contextElement)
                    && contextElement.ValueKind == JsonValueKind.Number
                    ? contextElement.GetInt64()
                    : (long?)null;
                var capabilities = AnthropicModelCapabilities.FromModelItem(item).FillFrom(AnthropicModelRules.For(id));
                models.Add(new AnthropicCatalogModel(
                    new LariModelInfo(id, name, ContextLength: contextLength,
                        SupportedParameters: capabilities.ToSupportedParameters(),
                        Lifecycle: capabilities.Lifecycle,
                        DeprecatedAt: capabilities.DeprecatedAt,
                        RetiresAt: capabilities.RetiresAt,
                        Capabilities: capabilities.ToFlags()),
                    capabilities));
            }
            var hasMore = root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True;
            var last = root.TryGetProperty("last_id", out var lastElement) ? lastElement.GetString() : null;
            if (!hasMore) return models;
            if (string.IsNullOrEmpty(last) || last == after)
                throw new LariException(LariErrorCategory.ProviderError, "Anthropic returned an invalid model list cursor.");
            after = last;
        }
        throw new LariException(LariErrorCategory.ProviderError,
            $"Anthropic model listing exceeded the maximum of {maxPages} pages.");
    }

    private static UsageDetails ReadUsage(JsonElement value, UsageDetails? previous)
    {
        var input = Number(value, "input_tokens") ?? previous?.InputTokenCount ?? 0;
        var output = Number(value, "output_tokens") ?? previous?.OutputTokenCount ?? 0;
        var read = Number(value, "cache_read_input_tokens") ?? previous?.CachedInputTokenCount ?? 0;
        var write = Number(value, "cache_creation_input_tokens") ?? previous?.AdditionalCounts?.GetValueOrDefault("cache_write_input_tokens") ?? 0;
        var reasoning = value.TryGetProperty("output_tokens_details", out var outputDetails)
            ? Number(outputDetails, "thinking_tokens") ?? previous?.ReasoningTokenCount
            : previous?.ReasoningTokenCount;
        var counts = new AdditionalPropertiesDictionary<long> { ["cache_write_input_tokens"] = write };
        if (value.TryGetProperty("cache_creation", out var cacheCreation) && cacheCreation.ValueKind == JsonValueKind.Object)
        {
            if (Number(cacheCreation, "ephemeral_5m_input_tokens") is { } fiveMinute)
                counts["cache_write_5m_input_tokens"] = fiveMinute;
            if (Number(cacheCreation, "ephemeral_1h_input_tokens") is { } oneHour)
                counts["cache_write_1h_input_tokens"] = oneHour;
        }
        else if (previous?.AdditionalCounts is { } before)
        {
            // A message_delta can carry the cache_creation total without the 5m/1h split of message_start.
            // Keep the carried split unless it no longer fits the new total.
            var hasSplit = before.TryGetValue("cache_write_5m_input_tokens", out var carried5m) | before.TryGetValue("cache_write_1h_input_tokens", out var carried1h);
            if (hasSplit && carried5m + carried1h <= write)
            {
                if (before.ContainsKey("cache_write_5m_input_tokens")) counts["cache_write_5m_input_tokens"] = carried5m;
                if (before.ContainsKey("cache_write_1h_input_tokens")) counts["cache_write_1h_input_tokens"] = carried1h;
            }
        }
        return new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            CachedInputTokenCount = read,
            ReasoningTokenCount = reasoning,
            TotalTokenCount = input + output + read + write,
            AdditionalCounts = counts
        };
    }

    /// <summary>
    /// Copies <c>service_tier</c>, <c>inference_geo</c> and <c>speed</c> of a usage object (strings, only when
    /// reported) into <paramref name="into"/> as <c>lari.anthropic.*</c> properties.
    /// </summary>
    private void ReadRouting(JsonElement usage, IDictionary<string, object?> into)
    {
        if (usage.ValueKind != JsonValueKind.Object) return;
        foreach (var name in new[] { "service_tier", "inference_geo", "speed" })
        {
            if (!usage.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
                continue;
            into["lari.anthropic." + name] = text;
            // The documented price is 1.1 times on all token prices outside the global geo; LARI has no multiplier yet.
            if (name == "inference_geo" && text is not ("global" or "not_available"))
                _logger.LogInformation("Anthropic reported inference_geo {Geo}; the price multiplier for non-global inference is not applied to the computed cost.", text);
        }
    }

    private static long? Number(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty(name, out var item)
            && item.ValueKind == JsonValueKind.Number
                ? item.GetInt64()
                : null;

    private static ChatFinishReason? MapFinishReason(string? reason) => reason switch
    {
        "end_turn" or "stop_sequence" => ChatFinishReason.Stop,
        "max_tokens" or "model_context_window_exceeded" => ChatFinishReason.Length,
        "tool_use" => ChatFinishReason.ToolCalls,
        "refusal" => ChatFinishReason.ContentFilter,
        null or "" => null,
        _ => new ChatFinishReason(reason)
    };

    private sealed record ToolCall(string Id, string Name)
    {
        public StringBuilder Arguments { get; } = new();
    }

    private sealed class ThinkingState
    {
        public StringBuilder Text { get; } = new();
        public string? Signature { get; set; }
    }

    private static Dictionary<string, object?> ThinkingBlock(string text, string? signature) =>
        new() { ["type"] = "thinking", ["thinking"] = text, ["signature"] = signature };

    /// <summary>
    /// The provider's signed reasoning turn, packed into one opaque value so it round-trips through
    /// <see cref="TextReasoningContent.ProtectedData"/> in order and unmodified.
    /// </summary>
    private static class ThinkingEnvelope
    {
        private const string Prefix = "anthropic-thinking:v1:";

        public static string Pack(IReadOnlyList<Dictionary<string, object?>> blocks) =>
            Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(blocks));

        public static bool TryUnpack(string? value, out List<object> blocks)
        {
            blocks = [];
            if (value is null || !value.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            try
            {
                // The runtime concatenates the envelopes of a turn with several thinking blocks.
                foreach (var part in value.Split(Prefix, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parsed = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(Convert.FromBase64String(part));
                    if (parsed is null) { blocks = []; return false; }
                    foreach (var block in parsed)
                    {
                        var kind = block.TryGetValue("type", out var t) ? t.GetString() : null;
                        if (kind is not ("thinking" or "redacted_thinking")) { blocks = []; return false; }
                        blocks.Add(block);
                    }
                }
                return blocks.Count > 0;
            }
            catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
            {
                blocks = [];
                return false;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see cref="ChatClientMetadata"/> (provider <c>anthropic</c>, base URL, default model) or this instance when it is assignable to the requested type; the service key is ignored.</remarks>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(ChatClientMetadata)
            ? new ChatClientMetadata("anthropic", new Uri(_options.BaseUrl), _options.Model)
            : serviceType.IsInstanceOfType(this) ? this : null;
    /// <inheritdoc/>
    /// <remarks>Disposes the HTTP client only when this client created it.</remarks>
    public void Dispose() { if (_ownsClient) _client.Dispose(); }
}
