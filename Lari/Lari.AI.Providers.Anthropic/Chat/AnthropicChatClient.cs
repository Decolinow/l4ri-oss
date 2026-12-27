using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Runs.Ports;
using System.Text.Json.Nodes;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Shared.Http;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>Client for the Anthropic Messages API.</summary>
public sealed partial class AnthropicChatClient : IChatClient, ILariModelProvider, ITokenCounterSource
{
    private const int MaxSseLineCharacters = 1_000_000;
    private const string SchemaEnforcementFailed = "schema_enforcement_failed";
    private const string SchemaEnforcementFailedNote = "lari.anthropic.schema_enforcement_failed";
    // One page of at most 1,000 models; real pages are far below this.
    private const long MaxModelListBytes = 16_000_000;
    private const string ServerSideFallbackBeta = "server-side-fallback-2026-07-01";
    private const string CompactionBeta = "compact-2026-01-12";
    private const string ContextEditingBeta = "context-management-2025-06-27";
    private const string CompactionEdit = "compact_20260112";

    // They replace the API's summary prompt, so they are complete. A tool call during the summary would leave it empty.
    private const string CompactionInstructions = "Summarize the conversation so far so the work can continue from the summary alone: "
        + "the goal, the decisions, the facts, names and ids, what tools did and returned, and what is still open. "
        + "Write the summary inside <summary></summary> tags. Do not call any tool.";
    private const string ClearToolUsesEdit = "clear_tool_uses_20250919";
    // Conventions shared with the runtime.
    private const string ServerEditsServiceKey = "lari.context.server_edits";
    private const string MidSystemServiceKey = "lari.system.mid_conversation";
    private const string MidEffortServiceKey = "lari.system.mid_effort";
    // Additional properties of a mid-conversation system message.
    private const string SystemEffortKey = "lari.system.effort";
    private const string SystemClearAtKey = "lari.system.clear_at";
    private const string EffortPerMessageBeta = "mid-conversation-output-config-2026-07-01";
    private const string ClearAtBeta = "mid-conversation-system-clear-at-2026-08-21";
    private static readonly string[] EffortPerMessageModelPrefixes =
        ["claude-fable-5-1", "claude-fable-5-2", "claude-mythos-5-1", "claude-mythos-5-2", "claude-opus-5", "claude-sonnet-5-5", "claude-sonnet-5-6", "claude-haiku-5-5"];
    private const string CompactionOptionKey = "lari.context.server_compaction";
    private const string ClearToolUsesOptionKey = "lari.context.clear_tool_uses";
    private const string CompactionBlockKey = "lari.context.compaction";
    private const string FallbackModelNote = "lari.anthropic.fallback_model";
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
    // Conventions shared with the runtime (ThinkingReplay).
    private const string DeferredToolsServiceKey = "lari.tools.deferred";
    private const string DeferLoadingKey = "lari.tool.defer_loading";
    private const string ToolAdditionsKey = "lari.tool.additions";
    private const string ToolChangesBeta = "inline-tools-2026-09-15";
    private const string SearchDeferredKey = "lari.tool.search_deferred";
    private const string ToolSearchType = "tool_search_tool_bm25_20251119";
    private const string ToolSearchName = "tool_search_tool_bm25";
    // The models that have the server-side tool search tool.
    private static readonly string[] ToolSearchModelPrefixes =
        ["claude-fable-5", "claude-mythos-5", "claude-mythos-preview", "claude-opus-5", "claude-opus-4-5", "claude-opus-4-6",
         "claude-opus-4-7", "claude-opus-4-8", "claude-sonnet-5", "claude-sonnet-4-6", "claude-haiku-4-5", "claude-haiku-5-5"];
    // The models that take mid-conversation system messages, and with them tool changes.
    private static readonly string[] ToolChangeModelPrefixes =
        ["claude-fable-5", "claude-mythos-5", "claude-opus-5", "claude-opus-4-8", "claude-sonnet-5-5", "claude-sonnet-5-6", "claude-haiku-5-5"];

    /// <summary>Creates a client for the Anthropic Messages API.</summary>
    /// <param name="options">Key, model, base URL, API version, token ceiling and retry settings.</param>
    /// <param name="client">HTTP client to use; when null the client builds its own (10-minute timeout, no redirects) and disposes it with itself. A supplied client is not disposed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">Blank key or model, a base URL that is not https (http only for loopback with <see cref="AnthropicOptions.AllowInsecureLoopback"/>, no user info, query or fragment), or an API version not in <c>yyyy-MM-dd</c> form.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Negative <see cref="AnthropicOptions.MaxOutputTokens"/>, <see cref="AnthropicOptions.MaxRetries"/> outside 0 to 5, or a negative retry delay.</exception>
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
        if (options.MaxOutputTokens < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxOutputTokens must not be negative (0 uses the model's maximum).");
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
    /// <remarks>Sends one non-streaming <c>messages</c> request, retrying transient failures as configured by the options. A call marked with <c>lari.call.batch</c> goes through the Message Batches API instead: the request is submitted, polled until it ends (up to 24 hours; cancelling the call cancels the batch) and reported at the batch service tier. Thinking blocks are returned as reasoning content with their signature packed into <c>ProtectedData</c>. Provider notes (cache, routing, stop details) are returned in <c>AdditionalProperties</c> under <c>lari.anthropic.*</c> keys.</remarks>
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(chatMessages, options);
        if (PricingServiceTiers.IsBatchCall(options?.AdditionalProperties))
            return await GetBatchResponseAsync(request, cancellationToken);
        var contents = new List<AIContent>();
        UsageDetails? usage = null;
        var thread = PlanThread(request);
        for (var continuation = 0; ; continuation++)
        {
            var firstBlock = request.Turn?.Count ?? 0;
            using var response = await SendAsync(thread?.Body ?? request.Body, new RetryState(request.Notes) { Beta = request.Beta, FullBody = thread?.Full }, cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var answer = ReadMessage(json.RootElement, request);
            if (request.Turn is null)
            {
                RememberThread(thread, answer.ResponseId, answer.Messages[0].Contents);
                return answer;
            }
            contents.AddRange(answer.Messages[0].Contents);
            usage = AddUsage(usage, answer.Usage);
            if (answer.FinishReason?.Value == "pause_turn" && continuation < MaxPauseContinuations)
            {
                ContinuePausedTurn(request, firstBlock);
                continue;
            }

            if (!request.HandedOver && TurnReplay(request.Turn, request.Container) is { } replay) contents.Add(replay);
            ChargeContainer(usage, request);
            answer.Messages[0].Contents = contents;
            answer.Usage = usage;
            return answer;
        }
    }

    private ChatResponse ReadMessage(JsonElement root, BuiltRequest request)
    {
        var notes = request.Notes;
        var output = new ChatMessage(ChatRole.Assistant, string.Empty);
        var sawThinking = false;
        if (root.TryGetProperty("container", out var container) && container.ValueKind == JsonValueKind.Object)
            request.Container = container.GetProperty("id").GetString();
        foreach (var block in root.GetProperty("content").EnumerateArray())
        {
            var type = block.GetProperty("type").GetString();
            request.Turn?.Add(JsonNode.Parse(block.GetRawText())!.AsObject());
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
            else if (type == "compaction")
            {
                if (CompactionContent(block) is { } summary) output.Contents.Add(summary);
            }
            else if (type == "fallback")
            {
                // A model declined here and another took over: its signed blocks and calls before this point are not replayed or run.
                foreach (var stale in output.Contents.Where(content => content is FunctionCallContent).ToList())
                    output.Contents.Remove(stale);
                output.Contents.Add(new TextReasoningContent(string.Empty) { ProtectedData = ThinkingEnvelope.Pack([RawBlock(block)]) });
                NoteFallbackModel(block, notes);
                request.HandedOver = true;
            }
            else if (IsToolSearchCall(block, type) || type == "tool_search_tool_result")
                output.Contents.Add(SealedContent(CopyBlock(block)));
            else if (request.Turn is null || !IsServerBlock(type)) NoteSkippedBlock(type, notes);
        }
        if (root.TryGetProperty("usage", out var iterationUsage) && RanFallbackModel(iterationUsage))
            notes[FallbackModelNote] = root.GetProperty("model").GetString();
        var usage = root.TryGetProperty("usage", out var usageElement) ? ReadUsage(usageElement, null) : null;
        if (root.TryGetProperty("usage", out var routingUsage)) ReadRouting(routingUsage, notes);
        NoteContextEdits(root, notes);
        if (request.CachingActive && CacheWasInactive(usage))
            notes["lari.anthropic.cache_inactive"] = "below_minimum_or_changed_prefix";
        var stop = root.TryGetProperty("stop_reason", out var s) ? s.GetString() : null;
        if (root.TryGetProperty("stop_details", out var stopDetails) && StopDetails(stopDetails) is { } detailsText)
            notes["lari.anthropic.stop_details"] = detailsText;
        if (stop == "max_tokens" && sawThinking
            && !output.Contents.Any(content => content is TextContent { Text.Length: > 0 } or FunctionCallContent))
            notes["lari.anthropic.truncated_by_thinking"] = true;
        // Only the last block can be cut by the output ceiling. A tool call there may hold partial arguments, so it is reported, never run.
        if (stop is "max_tokens" or "model_context_window_exceeded" && output.Contents.LastOrDefault() is FunctionCallContent cut)
        {
            output.Contents.Remove(cut);
            notes["lari.anthropic.truncated_tool_call"] = cut.Name;
        }
        // A strict turn cut by a ceiling may have lost part of an earlier call too, so none of them runs.
        if (request.Strict && stop is "max_tokens" or "model_context_window_exceeded")
        {
            foreach (var call in output.Contents.OfType<FunctionCallContent>().ToList())
            {
                output.Contents.Remove(call);
                notes["lari.anthropic.truncated_tool_call"] = call.Name;
            }
        }
        // A refused answer, or one that does not match the schema, is missing or unfinished: a tool call of such a turn is never run.
        if (stop is "refusal" or SchemaEnforcementFailed)
        {
            foreach (var call in output.Contents.OfType<FunctionCallContent>().ToList())
                output.Contents.Remove(call);
            if (stop == SchemaEnforcementFailed) notes[SchemaEnforcementFailedNote] = true;
        }
        // With a response format the JSON is in the last text block; an earlier one can hold unfinished JSON.
        else if (stop == "end_turn" && request.Body.TryGetValue("output_config", out var outputConfig)
            && outputConfig is Dictionary<string, object?> configured && configured.ContainsKey("format")
            && output.Contents.OfType<TextContent>().LastOrDefault(content => content.Text.Length > 0) is { } answer)
        {
            foreach (var earlier in output.Contents.OfType<TextContent>().Where(content => !ReferenceEquals(content, answer)).ToList())
                output.Contents.Remove(earlier);
        }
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
        var requestedModel = string.IsNullOrWhiteSpace(options?.ModelId) ? _options.Model : options!.ModelId!;
        // Neither the fallbacks field nor a fallback block is accepted in a batch or by a host other than Anthropic's own.
        var fallbackSupported = IsFirstPartyHost() && !PricingServiceTiers.IsBatchCall(options?.AdditionalProperties);
        var replayedFallback = false;
        // With mid-conversation system messages only the leading ones make the system field; the later ones stay in their place.
        var midSystem = SupportsMidSystem(requestedModel) && !PricingServiceTiers.IsBatchCall(options?.AdditionalProperties);
        var systemMessages = midSystem
            ? messages.TakeWhile(m => m.Role == ChatRole.System).ToList()
            : messages.Where(m => m.Role == ChatRole.System && m.Contents.Count > 0).ToList();
        if (messages.Where(m => m.Role == ChatRole.System).Any(message => message.Contents.Any(content => content is not TextContent)))
            throw new NotSupportedException("Anthropic system messages support text content only.");
        var system = string.Join("\n", systemMessages.Select(m => m.Text));
        var bodyMessages = new List<object>();
        var requestedCodeExecution = UsesCodeExecution(options, string.IsNullOrWhiteSpace(options?.ModelId) ? _options.Model : options!.ModelId!);
        var advisorTool = AdvisorTool(options, requestedModel);
        var (replayed, pendingContainer) = requestedCodeExecution || advisorTool is not null ? PlanReplay(messages) : (new Dictionary<ChatMessage, Replay>(), null);
        // True while the last assistant turn is an open tool round that carries no thinking block to replay.
        var openToolRoundWithoutThinking = false;
        var messageBreakpoints = new List<string>();
        var toolChanges = SupportsToolChanges(requestedModel);
        var declaredTools = options?.Tools?.OfType<AIFunction>().ToList() ?? [];
        var deferredNames = declaredTools.Where(IsDeferred).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var offeredNames = new HashSet<string>(StringComparer.Ordinal);
        var toolSearch = SupportsToolSearch(requestedModel) && declaredTools.Any(IsSearchDeferred);
        // Offers waiting for their place: a system message must follow a user message and end the list or precede an assistant one.
        var pendingAdditions = new List<object>();
        var pendingSystem = new List<ChatMessage>();
        void FlushAdditions()
        {
            var content = new List<object>();
            if (toolChanges) content.AddRange(pendingAdditions);
            var separate = new List<Dictionary<string, object?>>();
            foreach (var update in pendingSystem)
            {
                var text = update.Text;
                if (update.AdditionalProperties?.GetValueOrDefault(SystemEffortKey)?.ToString() is { } effortName)
                {
                    if (SupportsPerMessageEffort(requestedModel) && Enum.TryParse<ReasoningEffort>(effortName, out var effort))
                        separate.Add(new() { ["role"] = "system", ["content"] = Array.Empty<object>(), ["output_config"] = new Dictionary<string, object?> { ["effort"] = ClampEffort(MapEffort(effort), GetCapabilities(requestedModel).EffortLevels) } });
                }
                else if (update.AdditionalProperties?.GetValueOrDefault(SystemClearAtKey)?.ToString() is { } clearAt)
                    separate.Add(new() { ["role"] = "system", ["content"] = text, ["clear_at"] = clearAt });
                else if (!string.IsNullOrWhiteSpace(text))
                    content.Add(new { type = "text", text });
            }

            if (content.Count > 0) bodyMessages.Add(new { role = "system", content = content.ToArray() });
            bodyMessages.AddRange(separate);
            pendingAdditions.Clear();
            pendingSystem.Clear();
        }
        var compactionTrigger = ServerEditTrigger(options, CompactionOptionKey, requestedModel);
        // A request can ask not to write the cache (a one-off prompt).
        var cachingRequested = _options.PromptCaching
            && !(options?.AdditionalProperties is { } requestProperties
                && requestProperties.TryGetValue(ChatRequestOptions.PromptCaching, out var requestCaching)
                && requestCaching is false);
        foreach (var message in messages.Skip(systemMessages.Count == 0 || !midSystem ? 0 : systemMessages.Count))
        {
            if (message.Role == ChatRole.System)
            {
                if (midSystem) pendingSystem.Add(message);
                continue;
            }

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
                    foreach (var name in ToolAdditions(result))
                    {
                        if (deferredNames.Contains(name) && offeredNames.Add(name))
                            pendingAdditions.Add(new { type = "tool_addition", tool = new { type = "tool_reference", name } });
                    }
                }
                else if (content is TextReasoningContent reasoning)
                {
                    // A summary the API wrote is sent back only while compaction is asked for; without it the API refuses the block.
                    if (compactionTrigger is not null && message.Role == ChatRole.Assistant && CompactionBlock(reasoning) is { } compacted)
                        blocks.Add(compacted);
                    // Only this provider's own opaque blocks are replayed, in their original position and order.
                    // Reasoning text from other providers, or without the signed blocks, is dropped.
                    if (message.Role == ChatRole.Assistant && ThinkingEnvelope.TryUnpack(reasoning.ProtectedData, out var thinking))
                    {
                        // What a model signed before another one took over is left out; the fallback block itself keeps its place.
                        var handover = thinking.FindLastIndex(IsFallbackBlock);
                        for (var index = thinking.Count - 1; index >= 0; index--)
                            if (IsFallbackBlock(thinking[index]) ? !fallbackSupported : index < handover)
                                thinking.RemoveAt(index);
                        replayedFallback |= thinking.Exists(IsFallbackBlock);
                        blocks.AddRange(thinking);
                    }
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
            // A turn that used server tools is repeated block by block, in the order the API produced it.
            var replay = replayed.GetValueOrDefault(message);
            if (replay is not null) blocks = [.. blocks.Where(IsCompactionBlock), .. ReplayBlocks(message, replay, toolSearch, advisorTool is not null)];
            // Anthropic requires tool results before any other blocks in the user message.
            // Keep the order of parallel results; repeated Insert(0) silently reversed it.
            if (toolResults.Count > 0) blocks.InsertRange(0, toolResults);
            // An assistant turn with thinking must start with its thinking blocks. The runtime stores the turn as
            // text, then reasoning, then tool calls, so the signed blocks are moved to the front (stable order) when the turn does not already start with one: a turn kept in the API order, with thinking between tool calls, is replayed as it came.
            if (replay is null && message.Role == ChatRole.Assistant) blocks = ReplayableBlocks(blocks, toolSearch);
            // Tool search blocks move with them, so their order against the thinking blocks is kept.
            if (replay is null && message.Role == ChatRole.Assistant && blocks.Count > 0 && !IsSignedTurnBlock(blocks[0]) && blocks.Any(IsSignedTurnBlock))
                blocks = [.. blocks.Where(MovesToFront), .. blocks.Where(block => !MovesToFront(block))];
            if (blocks.Count == 0)
                continue;
            if (cachingRequested && _options.CacheMode == AnthropicCacheMode.Explicit && _options.CacheControlSupported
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
            if (message.Role == ChatRole.Assistant) FlushAdditions();
            bodyMessages.Add(new { role = message.Role == ChatRole.Assistant ? "assistant" : "user", content = blocks });
            if (message.Role == ChatRole.Assistant)
                openToolRoundWithoutThinking = message.Contents.Any(c => c is FunctionCallContent) && !blocks.Any(IsThinkingBlock);
        }
        FlushAdditions();
        if (bodyMessages.Count == 0)
            throw new LariException(LariErrorCategory.InvalidRequest, "Anthropic Messages API requires at least one non-empty user or assistant message.");
        var model = requestedModel;
        var capabilities = GetCapabilities(model);
        // No caller limit and no configured one: the Messages API still needs max_tokens, so the largest output the model allows is sent.
        var maxTokens = options?.MaxOutputTokens
            ?? (_options.MaxOutputTokens > 0
                ? _options.MaxOutputTokens
                : capabilities.MaxOutputTokens is > 0 and var modelMax ? (int)Math.Min(modelMax, int.MaxValue) : AnthropicOptions.FallbackMaxOutputTokens);
        if (maxTokens <= 0) throw new LariException(LariErrorCategory.InvalidRequest, "Anthropic max output tokens must be positive.");
        // A model without tool changes never sees a withheld tool that no message offered. A request whose tools are all
        // withheld is refused by the API, so then none is.
        if (!toolChanges) declaredTools.RemoveAll(f => IsDeferred(f) && !offeredNames.Contains(f.Name));
        var withhold = toolChanges && declaredTools.Any(f => !IsDeferred(f));
        var strictBudget = new AnthropicToolSchemas.Budget();
        var strictAllowed = IsFirstPartyHost();
        var tools = declaredTools.Select(f =>
        {
            var tool = new Dictionary<string, object?> { ["name"] = f.Name };
            if (!string.IsNullOrEmpty(f.Description)) tool["description"] = f.Description;
            tool["input_schema"] = f.JsonSchema;
            if ((withhold && IsDeferred(f)) || (toolSearch && IsSearchDeferred(f))) tool["defer_loading"] = true;
            // Programmatic calls are not accepted with parallel tool use turned off, nor on a strict tool.
            else if (requestedCodeExecution && options?.AllowMultipleToolCalls != false && AllowsCodeCaller(f))
                tool["allowed_callers"] = new[] { "direct", CodeCaller };
            if (!tool.ContainsKey("allowed_callers") && TakeStrict(f, strictAllowed, strictBudget) is { } strictSchema)
            {
                tool["input_schema"] = strictSchema;
                tool["strict"] = true;
            }
            return tool;
        }).ToArray();
        if (requestedCodeExecution)
            tools = [new Dictionary<string, object?> { ["type"] = CodeExecutionType, ["name"] = "code_execution" }, .. tools];
        if (advisorTool is not null)
            tools = [advisorTool, .. tools];
        // The search tool is never withheld, so a request whose other tools all are is still accepted.
        if (toolSearch)
            tools = [new Dictionary<string, object?> { ["type"] = ToolSearchType, ["name"] = ToolSearchName }, .. tools];
        var notes = new AdditionalPropertiesDictionary();
        var body = new Dictionary<string, object?> { ["model"] = model, ["max_tokens"] = maxTokens, ["messages"] = bodyMessages };
        var cachingActive = cachingRequested;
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
        // The API refuses a history with tool blocks when the request defines no tools: a call that may use none still sends them.
        var forbidden = options?.ToolMode is NoneChatToolMode;
        var hasToolBlocks = messages.Any(m => m.Contents.Any(c => c is FunctionCallContent or FunctionResultContent));
        if (tools is { Length: > 0 } && (!forbidden || hasToolBlocks || advisorTool is not null))
        {
            if (explicitCaching && _options.CacheTools)
            {
                // The API refuses cache_control on a withheld tool.
                (tools.LastOrDefault(tool => !tool.ContainsKey("defer_loading")) ?? tools[^1])["cache_control"] = CacheControl(cacheTtl);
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
            else toolChoice["type"] = forbidden ? "none" : required is not null ? "any" : "auto";
            if (options?.AllowMultipleToolCalls == false && !forbidden) toolChoice["disable_parallel_tool_use"] = true;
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
        ApplyTaskBudget(body, options, model, notes);

        if (options?.StopSequences is { Count: > 0 } stopSequences)
            body["stop_sequences"] = stopSequences;

        AddSamplingParameters(body, options, model, thinkingSent, notes);
        AddContextManagement(body, compactionTrigger, ServerEditTrigger(options, ClearToolUsesOptionKey, model));

        breakpoints.AddRange(messageBreakpoints);
        ValidateBreakpoints(breakpoints);
        if (cachingActive) HintMinimumCacheableLength(model, system, tools, bodyMessages);
        if (_options.LogRequestFingerprints)
            _logger.LogInformation("Anthropic request fingerprint (hashes and lengths only): {Fingerprint}", AnthropicRequestFingerprint.Describe(body));
        if (fallbackSupported && _options.ServerSideFallback && AnthropicModelRules.SupportsServerSideFallback(model))
            body["fallbacks"] = "default";
        var beta = replayedFallback || body.ContainsKey("fallbacks") ? ServerSideFallbackBeta : null;
        if (pendingContainer is not null) body["container"] = pendingContainer;
        return new BuiltRequest(body, notes, cachingActive, beta, strictBudget.Any)
        {
            Turn = requestedCodeExecution || advisorTool is not null ? [] : null,
            Container = pendingContainer,
            StartsContainer = pendingContainer is null
        };
    }

    /// <summary>
    /// Whether tools can be declared and withheld for the model: the first-party API (a gateway may refuse the beta header) and a
    /// model that takes mid-conversation system messages.
    /// </summary>
    private bool SupportsToolChanges(string? model)
        => _options.MidConversationToolChanges && TakesSystemMessages(model);

    private bool TakesSystemMessages(string? model)
    {
        var id = string.IsNullOrWhiteSpace(model) ? _options.Model : model;
        return new Uri(_options.BaseUrl).Host.Equals(new Uri(AnthropicOptions.DefaultBaseUrl).Host, StringComparison.OrdinalIgnoreCase)
            && ToolChangeModelPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether the model can search withheld tools itself: the first-party API and a model that has the tool.</summary>
    private bool SupportsToolSearch(string? model)
    {
        var id = string.IsNullOrWhiteSpace(model) ? _options.Model : model;
        return new Uri(_options.BaseUrl).Host.Equals(new Uri(AnthropicOptions.DefaultBaseUrl).Host, StringComparison.OrdinalIgnoreCase)
            && ToolSearchModelPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private bool SupportsMidSystem(string? model)
        => _options.MidConversationSystemMessages && TakesSystemMessages(model);

    private bool SupportsPerMessageEffort(string? model)
    {
        var id = string.IsNullOrWhiteSpace(model) ? _options.Model : model;
        return SupportsMidSystem(id) && EffortPerMessageModelPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SystemMessageBetas(Dictionary<string, object?> body)
    {
        if (!body.TryGetValue("messages", out var value) || value is not IEnumerable<object> list) yield break;
        var systems = list.OfType<Dictionary<string, object?>>().ToList();
        if (systems.Any(message => message.ContainsKey("output_config"))) yield return EffortPerMessageBeta;
        if (systems.Any(message => message.ContainsKey("clear_at"))) yield return ClearAtBeta;
    }

    private static bool IsSearchDeferred(AIFunction function)
        => function.AdditionalProperties.TryGetValue(SearchDeferredKey, out var value) && value is true;

    private static string? BlockString(object block, string name)
        => block is Dictionary<string, JsonElement> fields && fields.TryGetValue(name, out var value) ? value.GetString() : null;

    private static bool IsSealedBlock(object block)
        => BlockString(block, "type") is "thinking" or "redacted_thinking" or "server_tool_use" or "tool_search_tool_result";

    private static bool MovesToFront(object block) => IsSignedTurnBlock(block) || IsSealedBlock(block);

    // A search call and its result go back together or not at all: the API refuses one without the other, and both in a
    // request that has no search tool.
    private static List<object> ReplayableBlocks(List<object> blocks, bool toolSearch)
    {
        var calls = blocks.Where(block => BlockString(block, "type") == "server_tool_use").Select(block => BlockString(block, "id")).ToHashSet();
        var results = blocks.Where(block => BlockString(block, "type") == "tool_search_tool_result").Select(block => BlockString(block, "tool_use_id")).ToHashSet();
        return blocks.Where(block => BlockString(block, "type") switch
        {
            "server_tool_use" => toolSearch && results.Contains(BlockString(block, "id")),
            "tool_search_tool_result" => toolSearch && calls.Contains(BlockString(block, "tool_use_id")),
            _ => true
        }).ToList();
    }

    private static TextReasoningContent SealedContent(Dictionary<string, object?> block)
        => new(string.Empty) { ProtectedData = ThinkingEnvelope.Pack([block]) };

    private static Dictionary<string, object?> CopyBlock(JsonElement block)
        => block.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value.Clone());

    private static bool IsToolSearchCall(JsonElement block, string? type)
        => type == "server_tool_use" && block.TryGetProperty("name", out var name)
            && name.GetString()?.StartsWith("tool_search_tool", StringComparison.Ordinal) == true;

    private static bool IsDeferred(AIFunction function)
        => function.AdditionalProperties.TryGetValue(DeferLoadingKey, out var value) && value is true;

    private static IEnumerable<string> ToolAdditions(FunctionResultContent result)
    {
        if (result.AdditionalProperties?.TryGetValue(ToolAdditionsKey, out var value) != true) return [];
        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Select(item => item.GetString() ?? string.Empty),
            IEnumerable<string> names => names,
            _ => []
        };
    }

    /// <summary>Whether a request body (or the one request of a batch) declares withheld tools.</summary>
    private static bool UsesToolChanges(Dictionary<string, object?> body)
    {
        if (body.TryGetValue("requests", out var requests) && requests is IEnumerable<Dictionary<string, object?>> batch)
            return batch.Any(request => request.TryGetValue("params", out var inner) && inner is Dictionary<string, object?> fields && UsesToolChanges(fields));
        return body.TryGetValue("tools", out var tools) && tools is Dictionary<string, object?>[] declared
            && declared.Any(tool => tool.ContainsKey("defer_loading"))
            // Tool search withholds tools without the beta; a tool_addition message still needs it.
            && (!declared.Any(tool => tool.TryGetValue("type", out var type) && type is ToolSearchType)
                || (body.TryGetValue("messages", out var sent) && sent is IEnumerable<object> list
                    && list.Any(message => (message is System.Text.Json.Nodes.JsonObject node ? node["role"]?.ToString() : message.GetType().GetProperty("role")?.GetValue(message)) is "system")));
    }

    private static bool IsThinkingBlock(object block)
        => block is Dictionary<string, JsonElement> fields
            && fields.TryGetValue("type", out var type) && type.GetString() is "thinking" or "redacted_thinking";

    private static bool IsFallbackBlock(object block)
        => block is Dictionary<string, JsonElement> fields
            && fields.TryGetValue("type", out var type) && type.GetString() == "fallback";

    // The blocks whose position the API checks: they are kept ahead of the text and tool calls of the turn.
    private static bool IsSignedTurnBlock(object block) => IsThinkingBlock(block) || IsFallbackBlock(block) || IsCompactionBlock(block);

    private static bool IsCompactionBlock(object block)
        => block is Dictionary<string, JsonElement> fields
            && fields.TryGetValue("type", out var type) && type.GetString() == "compaction";

    /// <summary>
    /// Whether the API can compact and edit the context for the model: the first-party API (a gateway may refuse the beta
    /// headers) and a model both features list (checked 2026-12-23).
    /// </summary>
    private bool SupportsServerContextEdits(string? model)
    {
        var id = string.IsNullOrWhiteSpace(model) ? _options.Model : model;
        return IsFirstPartyHost() && ServerEditModelPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] ServerEditModelPrefixes =
        ["claude-fable-5", "claude-mythos-", "claude-opus-5", "claude-opus-4-6", "claude-opus-4-7", "claude-opus-4-8",
            "claude-sonnet-5", "claude-sonnet-4-6", "claude-haiku-5-5"];

    private int? ServerEditTrigger(ChatOptions? options, string key, string model)
        => options?.AdditionalProperties?.TryGetValue(key, out var value) == true && value is int trigger && SupportsServerContextEdits(model)
            ? trigger
            : null;

    private static void AddContextManagement(Dictionary<string, object?> body, int? compactionTrigger, int? clearingTrigger)
    {
        var edits = new List<Dictionary<string, object?>>();
        // Clearing breaks the cached prefix, so it must free enough to be worth it.
        if (clearingTrigger is { } clearing)
            edits.Add(new() { ["type"] = ClearToolUsesEdit, ["trigger"] = new { type = "input_tokens", value = clearing }, ["clear_at_least"] = new { type = "input_tokens", value = 5_000 } });
        if (compactionTrigger is { } compaction)
            edits.Add(new() { ["type"] = CompactionEdit, ["trigger"] = new { type = "input_tokens", value = compaction }, ["instructions"] = CompactionInstructions });
        if (edits.Count > 0) body["context_management"] = new Dictionary<string, object?> { ["edits"] = edits };
    }

    /// <summary>The beta headers the context edits of a request body (or of the one request of a batch) need.</summary>
    private static IEnumerable<string> ContextManagementBetas(Dictionary<string, object?> body)
    {
        if (body.TryGetValue("requests", out var requests) && requests is IEnumerable<Dictionary<string, object?>> batch)
            return batch.SelectMany(request => request.TryGetValue("params", out var inner) && inner is Dictionary<string, object?> fields
                ? ContextManagementBetas(fields)
                : []);
        if (!body.TryGetValue("context_management", out var value) || value is not Dictionary<string, object?> management
            || management["edits"] is not List<Dictionary<string, object?>> edits)
            return [];
        return edits.Select(edit => Equals(edit["type"], CompactionEdit) ? CompactionBeta : ContextEditingBeta);
    }

    // A summary the API could not write has no content: it stands for nothing and is not kept.
    private static TextReasoningContent? CompactionContent(JsonElement block)
        => block.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String && content.GetString() is { Length: > 0 }
            ? new TextReasoningContent(string.Empty)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [CompactionBlockKey] = block.GetRawText() }
            }
            : null;

    private static Dictionary<string, JsonElement>? CompactionBlock(TextReasoningContent reasoning)
        => reasoning.AdditionalProperties?.TryGetValue(CompactionBlockKey, out var value) == true && value?.ToString() is { Length: > 0 } json
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)
            : null;

    private static void NoteContextEdits(JsonElement root, AdditionalPropertiesDictionary notes)
    {
        if (!root.TryGetProperty("context_management", out var management) || management.ValueKind != JsonValueKind.Object
            || !management.TryGetProperty("applied_edits", out var edits) || edits.ValueKind != JsonValueKind.Array) return;
        var cleared = edits.EnumerateArray().Sum(edit => Number(edit, "cleared_tool_uses") ?? 0);
        if (cleared > 0) notes["lari.anthropic.cleared_tool_uses"] = cleared;
    }

    private bool IsFirstPartyHost()
        => Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var uri)
            && uri.Host.Equals(new Uri(AnthropicOptions.DefaultBaseUrl).Host, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, object?> RawBlock(JsonElement block)
        => block.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value.Clone());

    private static void NoteFallbackModel(JsonElement block, AdditionalPropertiesDictionary notes)
    {
        if (block.TryGetProperty("to", out var to) && to.TryGetProperty("model", out var model) && model.GetString() is { Length: > 0 } id)
            notes[FallbackModelNote] = id;
    }

    // A turn served by sticky routing has no fallback block: the usage iterations are the signal.
    private static bool RanFallbackModel(JsonElement usage)
        => usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("iterations", out var iterations)
            && iterations.ValueKind == JsonValueKind.Array
            && iterations.EnumerateArray().Any(item => item.TryGetProperty("type", out var type) && type.GetString() == "fallback_message");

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
                // The closest thing to "no reasoning" the model accepts: its lowest effort level.
                if (EffortOrder.FirstOrDefault(capabilities.EffortLevels.Contains) is { } lowest)
                {
                    var config = body.TryGetValue("output_config", out var existing) && existing is Dictionary<string, object?> current
                        ? current
                        : new Dictionary<string, object?>();
                    config["effort"] = lowest;
                    body["output_config"] = config;
                    notes["lari.anthropic.thinking_disabled_effort_lowered"] = lowest;
                }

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

    /// <summary>
    /// Sends <c>output_config.task_budget</c> when the caller asked for one and the model accepts it. <c>remaining</c> is sent only
    /// after the caller compacted the history. A batch request cannot carry the beta header, so it has no budget.
    /// </summary>
    private static void ApplyTaskBudget(Dictionary<string, object?> body, ChatOptions? options, string model, AdditionalPropertiesDictionary notes)
    {
        if (options?.AdditionalProperties is not { } properties
            || !properties.TryGetValue(ChatRequestOptions.TaskBudgetTokens, out var total) || total is null
            || PricingServiceTiers.IsBatchCall(properties))
            return;
        if (!AnthropicModelRules.SupportsTaskBudget(model))
        {
            notes["lari.anthropic.task_budget_unsupported"] = true;
            return;
        }
        var budget = new Dictionary<string, object?> { ["type"] = "tokens", ["total"] = Convert.ToInt64(total) };
        if (properties.TryGetValue(ChatRequestOptions.TaskBudgetRemaining, out var remaining) && remaining is not null)
            budget["remaining"] = Convert.ToInt64(remaining);
        var config = body.TryGetValue("output_config", out var existing) && existing is Dictionary<string, object?> current
            ? current
            : new Dictionary<string, object?>();
        config["task_budget"] = budget;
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

    private sealed record BuiltRequest(Dictionary<string, object?> Body, AdditionalPropertiesDictionary Notes, bool CachingActive, string? Beta, bool Strict)
    {
        /// <summary>The content blocks of the turn as the API sent them; null when the request has no code execution or advisor.</summary>
        public List<JsonObject>? Turn { get; init; }
        public string? Container { get; set; }
        /// <summary>The request names no container, so code it runs starts one.</summary>
        public bool StartsContainer { get; init; }
        /// <summary>Another model took over during the turn, so its blocks are not recorded for replay.</summary>
        public bool HandedOver { get; set; }
        /// <summary>The server loop stopped with <c>pause_turn</c> and the request has to be sent again.</summary>
        public bool Paused { get; set; }
        public int Continuations { get; set; }
        /// <summary>Usage of the responses before the current one.</summary>
        public UsageDetails? CarriedUsage { get; set; }
    }

    /// <summary>
    /// Sends <c>temperature</c>, <c>top_p</c> and <c>top_k</c> only where the API takes them. A sampling setting is a preference of
    /// the agent, so one that cannot be sent is left out (and noted on the response) instead of failing the request.
    /// </summary>
    private void AddSamplingParameters(Dictionary<string, object?> body, ChatOptions? options, string model, bool thinkingSent,
        AdditionalPropertiesDictionary notes)
    {
        if (options is null || (options.Temperature is null && options.TopP is null && options.TopK is null)) return;

        var reason = thinkingSent
            ? "thinking is configured"
            : AnthropicModelRules.SamplingRefusal(model, _options.ApiVersion);
        if (reason is not null)
        {
            notes["lari.anthropic.sampling_dropped"] = reason;
            // With thinking this is expected on every request; a model that never takes them is worth one warning.
            if (thinkingSent)
                _logger.LogInformation("Anthropic sampling parameters (temperature, top_p, top_k) were dropped because thinking is configured.");
            else if (LoggedOnce.TryAdd($"sampling-dropped:{model}:{reason}", 0))
                _logger.LogWarning("Anthropic sampling parameters (temperature, top_p, top_k) were dropped for {Model} because {Reason}.", model, reason);
            return;
        }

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
            var betas = new List<string>();
            // A thread keeps the betas it was created with, so a continuation derives them from the full request.
            var described = retry.FullBody ?? body;
            if (retry.Beta is not null) betas.Add(retry.Beta);
            if (described is not null && UsesToolChanges(described)) betas.Add(ToolChangesBeta);
            if (described is not null) betas.AddRange(ContextManagementBetas(described));
            if (described is not null) betas.AddRange(SystemMessageBetas(described));
            if (retry.FullBody is not null) betas.Add(MessageThreadsBeta);
            if (body?.GetValueOrDefault("output_config") is Dictionary<string, object?> outputConfig && outputConfig.ContainsKey("task_budget"))
                betas.Add("task-budgets-2026-03-13");
            if (described is not null && UsesAdvisor(described)) betas.Add(AdvisorBeta);
            if (betas.Count > 0) request.Headers.Add("anthropic-beta", string.Join(",", betas));
            if (body is not null) request.Content = JsonContent.Create(body);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (Exception ex) when (IsTransientTransportFailure(ex, cancellationToken) && retry.Used < _options.MaxRetries && !retry.RejectedOnly)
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
            if (body is not null && !retry.ThinkingDropped && IsThinkingBindingMismatch(info) && TryDropThinkingBlocks(body, CanDisableThinking(body)))
            {
                retry.ThinkingDropped = true;
                retry.Notes["lari.anthropic.thinking_blocks_dropped"] = true;
                AnthropicDiagnostics.RecordThinkingBlocksDropped(AnthropicDiagnostics.ReasonBindingMismatch);
                _logger.LogWarning("Anthropic refused a replayed thinking block (bound to a different conversation); the request is repeated without the thinking blocks.");
                continue;
            }
            // The API can no longer continue the thread (expired, or the fixed fields differ): the whole conversation starts a new one.
            if (body is not null && retry.FullBody is { } whole && info.HttpStatus is 404 or 400
                && body.GetValueOrDefault("thread") is Dictionary<string, object?> current && current["type"] is "continue")
            {
                var stream = body.GetValueOrDefault("stream");
                body = new Dictionary<string, object?>(whole);
                if (stream is not null) body["stream"] = stream;
                continue;
            }
            if (!TryPlanRetry(retry, info, out var wait)) throw info.ToException(body?.TryGetValue("model", out var model) == true ? model as string : null);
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
    /// repeated request turns thinking off instead of failing with a second, different 400. A model that refuses
    /// <c>thinking: {type: disabled}</c> keeps its adaptive setting.
    /// </summary>
    internal static bool TryDropThinkingBlocks(Dictionary<string, object?> body, bool canDisableThinking = true)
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
        if (canDisableThinking && body.ContainsKey("thinking")
            && lastAssistant?["content"] is System.Text.Json.Nodes.JsonArray lastContent
            && lastContent.OfType<System.Text.Json.Nodes.JsonObject>().Any(block => block["type"]?.GetValue<string>() == "tool_use"))
        {
            body["thinking"] = new { type = "disabled" };
        }
        return true;
    }

    private bool CanDisableThinking(Dictionary<string, object?> body)
        => GetCapabilities(body.TryGetValue("model", out var model) && model is string id ? id : _options.Model).ThinkingDisabled != false;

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
        if (state.RejectedOnly && info.HttpStatus is not (429 or 529)) return false;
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
        /// <summary>The full request behind a thread request; null without threads.</summary>
        public Dictionary<string, object?>? FullBody { get; init; }
        /// <summary>Retry only an answer that says the request was not accepted: it creates work that is billed.</summary>
        public bool RejectedOnly { get; init; }
        public AdditionalPropertiesDictionary Notes { get; } = notes;
        /// <summary>The <c>anthropic-beta</c> header of the request, when it needs one.</summary>
        public string? Beta { get; init; }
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
    /// <remarks>A batch call (see <see cref="GetResponseAsync"/>) yields its whole answer when the batch ends. Otherwise streams server-sent events. A failed attempt is restarted with the retry backoff only while nothing has been yielded to the caller; a stream with no line for <see cref="AnthropicOptions.StreamIdleTimeoutSeconds"/> is abandoned.</remarks>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(chatMessages, options);
        if (PricingServiceTiers.IsBatchCall(options?.AdditionalProperties))
        {
            foreach (var update in (await GetBatchResponseAsync(request, cancellationToken)).ToChatResponseUpdates())
                yield return update;
            yield break;
        }

        request.Body["stream"] = true;
        var eagerTools = _options.EagerToolInputStreaming
            ? StreamToolInputsEagerly(request.Body)
            : new HashSet<string>(StringComparer.Ordinal);
        var thread = PlanThread(request);
        var sent = thread is null ? request : request with { Body = thread.Body };
        var retry = new RetryState(request.Notes) { Beta = request.Beta, FullBody = thread?.Full };
        var answered = new List<AIContent>();
        string? responseId = null;
        for (;;)
        {
            var firstBlock = request.Turn?.Count ?? 0;
            // A stream is only restarted while nothing has been yielded to the caller; the attempt asks for
            // a restart through retry.PendingDelay instead of throwing.
            await foreach (var update in StreamAttemptAsync(sent, eagerTools, retry, cancellationToken).ConfigureAwait(false))
            {
                if (thread is not null)
                {
                    responseId ??= update.ResponseId;
                    answered.AddRange(update.Contents);
                }

                yield return update;
            }

            if (request.Paused)
            {
                request.Paused = false;
                request.Continuations++;
                ContinuePausedTurn(request, firstBlock);
                retry = new RetryState(request.Notes) { Beta = request.Beta };
                continue;
            }
            if (retry.PendingDelay is not { } delay)
            {
                RememberThread(thread, responseId, answered);
                yield break;
            }

            retry.PendingDelay = null;
            await _retryEnvironment.Delay(delay, cancellationToken);
        }
    }

    /// <summary>The schema to send as strict, or <c>null</c> when the tool goes without <c>strict</c>.</summary>
    private JsonElement? TakeStrict(AIFunction function, bool firstParty, AnthropicToolSchemas.Budget budget)
    {
        var marked = AnthropicToolSchemas.StrictMark(function);
        if (!firstParty || marked == false || (marked is null && !_options.StrictTools)) return null;
        var schema = budget.TryTake(function);
        if (schema is null && marked == true && LoggedOnce.TryAdd("strict:" + function.Name, 0))
            _logger.LogWarning("Tool {Tool} is marked strict but its schema is not closed or is outside the subset the API accepts; it is sent without strict.", function.Name);
        return schema;
    }

    /// <summary>
    /// Asks for tool arguments as they are written. Only for closed schemas on Anthropic's host: the arguments are then not
    /// validated by the API, and a closed schema is what lets the runtime's argument check refuse an unreadable input.
    /// </summary>
    private HashSet<string> StreamToolInputsEagerly(Dictionary<string, object?> body)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!IsFirstPartyHost() || !body.TryGetValue("tools", out var value) || value is not Dictionary<string, object?>[] tools)
            return names;
        foreach (var tool in tools)
        {
            // Server tools carry no schema.
            if (!tool.TryGetValue("input_schema", out var declared) || declared is not JsonElement schema || !AnthropicToolSchemas.IsClosed(schema)) continue;
            tool["eager_input_streaming"] = true;
            names.Add((string)tool["name"]!);
        }
        return names;
    }

    private async IAsyncEnumerable<ChatResponseUpdate> StreamAttemptAsync(BuiltRequest request, HashSet<string> eagerTools, RetryState retry, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var notes = request.Notes;
        using var response = await SendAsync(request.Body, retry, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var state = new StreamState { CachingActive = request.CachingActive, Strict = request.Strict, EagerTools = eagerTools, Request = request };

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
        if (request.Paused && failure is null)
        {
            request.CarriedUsage = AddUsage(request.CarriedUsage, state.Usage);
            yield break;
        }
        state.Usage = AddUsage(request.CarriedUsage, state.Usage);
        ChargeContainer(state.Usage, request);
        if (failure is null && request.Turn is not null && !request.HandedOver && TurnReplay(request.Turn, request.Container) is { } replay)
            yield return new ChatResponseUpdate { ResponseId = state.ResponseId, ModelId = state.ModelId, Role = ChatRole.Assistant, Contents = [replay] };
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
                ReadStreamContainer(message, st);
                st.ResponseId = message.GetProperty("id").GetString();
                st.ModelId = message.GetProperty("model").GetString();
                if (message.TryGetProperty("usage", out var initialUsage))
                {
                    if (RanFallbackModel(initialUsage)) notes[FallbackModelNote] = st.ModelId;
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
                var serverBlock = st.Request?.Turn is not null && IsServerBlock(blockType);
                if (st.Request?.Turn is { } turn && (serverBlock || blockType is "text" or "thinking" or "redacted_thinking" or "tool_use"))
                {
                    var captured = JsonNode.Parse(block.GetRawText())!.AsObject();
                    turn.Add(captured);
                    st.Captured[index] = captured;
                }
                if (blockType == "server_tool_use" && serverBlock)
                    st.ServerInputs[index] = new StringBuilder();
                if (serverBlock && blockType != "tool_search_tool_result" && !IsToolSearchCall(block, blockType)) { }
                else if (blockType == "tool_use")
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
                else if (blockType == "fallback")
                {
                    // Another model takes over. What the declined one asked for is not run; the block is replayed in its place.
                    st.Calls.Clear();
                    st.ReadyCalls.Clear();
                    st.InvalidCall = null;
                    NoteFallbackModel(block, notes);
                    if (st.Request is not null) st.Request.HandedOver = true;
                    if (notes.TryGetValue(FallbackModelNote, out var servedBy) && servedBy is string served) st.ModelId = served;
                    var marker = new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant };
                    marker.Contents.Add(new TextReasoningContent(string.Empty) { ProtectedData = ThinkingEnvelope.Pack([RawBlock(block)]) });
                    st.Pending.Add(WithNotes(marker, notes));
                }
                else if (blockType == "compaction")
                    st.Compactions[index] = RawBlock(block);
                else if (IsToolSearchCall(block, blockType))
                    st.Searches[index] = (CopyBlock(block), new StringBuilder());
                else if (blockType == "tool_search_tool_result")
                {
                    var sealedUpdate = new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant };
                    sealedUpdate.Contents.Add(SealedContent(CopyBlock(block)));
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
                    if (st.Captured.TryGetValue(item.GetProperty("index").GetInt32(), out var captured))
                        captured["text"] = (Text(captured, "text") ?? string.Empty) + text;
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
                    var partial = item.GetProperty("index").GetInt32();
                    var isSearch = st.Searches.TryGetValue(partial, out var search);
                    var isServer = st.ServerInputs.TryGetValue(partial, out var serverInput);
                    if (isSearch) search.Input.Append(delta.GetProperty("partial_json").GetString());
                    if (isServer) serverInput!.Append(delta.GetProperty("partial_json").GetString());
                    if (isSearch || isServer)
                    {
                        return;
                    }
                    if (!st.Calls.TryGetValue(item.GetProperty("index").GetInt32(), out var call))
                        throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent tool arguments without a tool block.");
                    call.Arguments.Append(delta.GetProperty("partial_json").GetString());
                }
                else if (deltaType == "compaction_delta")
                {
                    if (!st.Compactions.TryGetValue(item.GetProperty("index").GetInt32(), out var summary))
                        throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent compaction data without a compaction block.");
                    foreach (var property in delta.EnumerateObject().Where(property => property.Name != "type"))
                        summary[property.Name] = property.Value.Clone();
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
                if (st.ServerInputs.Remove(index, out var input) && input.Length > 0)
                {
                    try { st.Captured[index]["input"] = JsonNode.Parse(input.ToString()); }
                    catch (JsonException) { }
                }
                if (st.Compactions.Remove(index, out var compacted))
                {
                    if (CompactionContent(JsonSerializer.SerializeToElement(compacted)) is { } summary)
                        st.Pending.Add(new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant, Contents = [summary] });
                    return;
                }
                if (st.Searches.Remove(index, out var searched))
                {
                    if (searched.Input.Length > 0)
                    {
                        try { searched.Block["input"] = JsonSerializer.Deserialize<JsonElement>(searched.Input.ToString()); }
                        // Cut off: the call has no result either and is not replayed.
                        catch (JsonException) { return; }
                    }
                    var sealedUpdate = new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant };
                    sealedUpdate.Contents.Add(SealedContent(searched.Block));
                    st.Pending.Add(sealedUpdate);
                    return;
                }
                if (st.Thinking.Remove(index, out var finished))
                {
                    if (st.Captured.TryGetValue(index, out var captured))
                    {
                        captured["thinking"] = finished.Text.ToString();
                        captured["signature"] = finished.Signature;
                    }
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
                    if (st.Captured.TryGetValue(index, out var captured))
                        captured["input"] = JsonSerializer.SerializeToNode(arguments);
                    // Held until the stop reason says the turn may run its tools.
                    st.ReadyCalls.Add(new FunctionCallContent(call.Id, call.Name, arguments));
                }
            }
            else if (type == "message_delta")
            {
                NoteContextEdits(item, notes);
                if (item.TryGetProperty("usage", out var deltaUsage))
                {
                    st.Usage = ReadUsage(deltaUsage, st.Usage);
                    ApplyRouting(deltaUsage, st, notes);
                    if (RanFallbackModel(deltaUsage) && !notes.ContainsKey(FallbackModelNote)) notes[FallbackModelNote] = st.ModelId;
                }
                var delta = item.GetProperty("delta");
                ReadStreamContainer(delta, st);
                var stopReason = delta.TryGetProperty("stop_reason", out var stop) ? stop.GetString() : null;
                var reason = MapFinishReason(stopReason);
                if (st.CachingActive && stopReason is not null && CacheWasInactive(st.Usage))
                    notes["lari.anthropic.cache_inactive"] = "below_minimum_or_changed_prefix";
                if (stopReason == "max_tokens" && st.SawThinking && !st.SawOutput)
                    notes["lari.anthropic.truncated_by_thinking"] = true;
                if (delta.TryGetProperty("stop_details", out var details) && StopDetails(details) is { } detailsText)
                    notes["lari.anthropic.stop_details"] = detailsText;
                if (stopReason == "refusal")
                {
                    // A refusal can leave a tool block open: nothing of the turn runs.
                    st.Calls.Clear();
                    st.InvalidCall = null;
                    st.Truncated = true;
                }
                else if (stopReason is "max_tokens" or "model_context_window_exceeded")
                {
                    if (st.Strict && st.ReadyCalls.Count > 0)
                    {
                        notes["lari.anthropic.truncated_tool_call"] = st.ReadyCalls[^1].Name;
                        st.ReadyCalls.Clear();
                    }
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
                else if (stopReason == SchemaEnforcementFailed)
                {
                    // Unfinished blocks are discarded instead of failing the stream: the usage is billed and the reason is reported.
                    notes[SchemaEnforcementFailedNote] = true;
                    st.Calls.Clear();
                    st.InvalidCall = null;
                    st.Truncated = true;
                }
                else if (stopReason == "tool_use" && st.InvalidCall is { } unreadable && st.EagerTools.Contains(unreadable.Name))
                {
                    // The model reads the argument check's refusal and writes the call again.
                    st.ReadyCalls.Add(new FunctionCallContent(unreadable.Id, unreadable.Name,
                        new Dictionary<string, object?> { ["INVALID_JSON"] = unreadable.Arguments.ToString() }));
                    st.InvalidCall = null;
                }
                else if (st.InvalidCall is not null)
                    throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent invalid tool arguments.");
                if (stopReason is "refusal" or SchemaEnforcementFailed) st.ReadyCalls.Clear();
                ReleaseCalls(st);
                if (stopReason == "pause_turn" && st.Request is { Turn: not null, Continuations: < MaxPauseContinuations } paused)
                    paused.Paused = true;
                else if (reason is not null)
                    st.Pending.Add(WithNotes(new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, FinishReason = reason }, notes));
            }
            else if (type == "message_stop")
            {
                if (st.InvalidCall is not null) throw new LariException(LariErrorCategory.ProviderError, "Anthropic sent invalid tool arguments.");
                if (st.Truncated) st.Thinking.Clear();
                if (st.Calls.Count > 0) throw new LariException(LariErrorCategory.ProviderError, "Anthropic ended the stream with incomplete tool calls.");
                if (st.Thinking.Count > 0) throw new LariException(LariErrorCategory.ProviderError, "Anthropic ended the stream with an incomplete thinking block.");
                ReleaseCalls(st);
                st.Complete = true;
            }
        }
    }

    private static void ReleaseCalls(StreamState st)
    {
        foreach (var call in st.ReadyCalls)
            st.Pending.Add(new ChatResponseUpdate { ResponseId = st.ResponseId, ModelId = st.ModelId, Role = ChatRole.Assistant, Contents = [call] });
        st.ReadyCalls.Clear();
    }

    private static void ReadStreamContainer(JsonElement owner, StreamState st)
    {
        if (st.Request is not null && owner.TryGetProperty("container", out var container) && container.ValueKind == JsonValueKind.Object)
            st.Request.Container = container.GetProperty("id").GetString();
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
        public List<FunctionCallContent> ReadyCalls { get; } = new();
        public Dictionary<int, ThinkingState> Thinking { get; } = new();
        public HashSet<int> Skipped { get; } = new();
        public Dictionary<int, Dictionary<string, object?>> Compactions { get; } = new();
        public Dictionary<int, (Dictionary<string, object?> Block, StringBuilder Input)> Searches { get; } = new();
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
        public bool Strict { get; init; }
        public HashSet<string> EagerTools { get; init; } = new();
        public BuiltRequest? Request { get; init; }
        public Dictionary<int, JsonObject> Captured { get; } = new();
        public Dictionary<int, StringBuilder> ServerInputs { get; } = new();
    }

    private static ChatResponseUpdate WithNotes(ChatResponseUpdate update, AdditionalPropertiesDictionary notes)
    {
        if (notes.Count == 0) return update;
        update.AdditionalProperties = new AdditionalPropertiesDictionary(notes);
        return update;
    }

    // StreamReader.ReadLineAsync builds the whole line before the caller can look at it, so the limit is applied while reading.
    private sealed class BoundedLineReader(StreamReader reader, int maxCharacters)
    {
        private readonly char[] _buffer = new char[4096];
        private readonly StringBuilder _line = new();
        private int _start;
        private int _end;
        private bool _afterCarriageReturn;

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken);
                    if (_end == 0)
                    {
                        if (_line.Length == 0) return null;
                        return Take();
                    }
                }

                // The line feed of a CR LF pair may arrive with the next read.
                if (_afterCarriageReturn)
                {
                    _afterCarriageReturn = false;
                    if (_buffer[_start] == '\n')
                    {
                        _start++;
                        continue;
                    }
                }

                var rest = _buffer.AsSpan(_start, _end - _start);
                var end = rest.IndexOfAny('\r', '\n');
                var taken = end < 0 ? rest.Length : end;
                if (_line.Length + taken > maxCharacters)
                    throw new LariException(LariErrorCategory.ProviderError, "Anthropic stream exceeded the allowed size.");
                _line.Append(rest[..taken]);
                _start += taken;
                if (end < 0) continue;
                _afterCarriageReturn = _buffer[_start] == '\r';
                _start++;
                return Take();
            }
        }

        private string Take()
        {
            var line = _line.ToString();
            _line.Clear();
            return line;
        }
    }

    private static async IAsyncEnumerable<string> ReadSseEventsAsync(
        StreamReader reader,
        Action onLine,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var data = new StringBuilder();
        var lines = new BoundedLineReader(reader, MaxSseLineCharacters);
        long totalBytes = 0;
        while (await lines.ReadLineAsync(cancellationToken) is { } line)
        {
            onLine();
            totalBytes += Encoding.UTF8.GetByteCount(line) + 1;
            if (totalBytes > 50_000_000)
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
            var body = await BoundedBodyReader.TryReadAsync(response.Content, MaxModelListBytes, cancellationToken)
                ?? throw new LariException(LariErrorCategory.ProviderError, "Anthropic returned a model list that is too large.");
            using var stream = new MemoryStream(body);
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
        // The top-level counts leave out what writing a compaction summary used; it is billed, so it is added back.
        long Carried(string name) => previous?.AdditionalCounts?.GetValueOrDefault(name) ?? 0;
        var extraInput = CompactionUsage(value, "input_tokens") ?? Carried("compaction_input_tokens");
        var extraOutput = CompactionUsage(value, "output_tokens") ?? Carried("compaction_output_tokens");
        var extraRead = CompactionUsage(value, "cache_read_input_tokens") ?? Carried("compaction_cache_read_input_tokens");
        var extraWrite = CompactionUsage(value, "cache_creation_input_tokens") ?? Carried("compaction_cache_write_input_tokens");
        var input = (Number(value, "input_tokens") ?? (previous?.InputTokenCount - Carried("compaction_input_tokens")) ?? 0) + extraInput;
        var output = (Number(value, "output_tokens") ?? (previous?.OutputTokenCount - Carried("compaction_output_tokens")) ?? 0) + extraOutput;
        var read = (Number(value, "cache_read_input_tokens") ?? (previous?.CachedInputTokenCount - Carried("compaction_cache_read_input_tokens")) ?? 0) + extraRead;
        var write = (Number(value, "cache_creation_input_tokens") ?? (Carried("cache_write_input_tokens") - Carried("compaction_cache_write_input_tokens"))) + extraWrite;
        var reasoning = value.TryGetProperty("output_tokens_details", out var outputDetails)
            ? Number(outputDetails, "thinking_tokens") ?? previous?.ReasoningTokenCount
            : previous?.ReasoningTokenCount;
        var counts = new AdditionalPropertiesDictionary<long> { ["cache_write_input_tokens"] = write };
        var codeRuns = value.TryGetProperty("server_tool_use", out var serverTools) && serverTools.ValueKind == JsonValueKind.Object
            ? Number(serverTools, CodeExecutionRequestsKey) ?? Carried(CodeExecutionRequestsKey)
            : Carried(CodeExecutionRequestsKey);
        if (codeRuns > 0) counts[CodeExecutionRequestsKey] = codeRuns;
        ReadAdvisorUsage(value, previous, counts);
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
        if (extraInput + extraOutput + extraRead + extraWrite > 0)
        {
            counts["compaction_input_tokens"] = extraInput;
            counts["compaction_output_tokens"] = extraOutput;
            counts["compaction_cache_read_input_tokens"] = extraRead;
            counts["compaction_cache_write_input_tokens"] = extraWrite;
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

    private static long? CompactionUsage(JsonElement usage, string name)
        => usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("iterations", out var iterations) && iterations.ValueKind == JsonValueKind.Array
            ? iterations.EnumerateArray()
                .Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "compaction")
                .Sum(item => Number(item, name) ?? 0)
            : null;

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
                        if (kind is not ("thinking" or "redacted_thinking" or "fallback" or "server_tool_use" or "tool_search_tool_result")) { blocks = []; return false; }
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
    /// <remarks>Returns <see cref="ChatClientMetadata"/> (provider <c>anthropic</c>, base URL, default model) or this instance when it is assignable to the requested type; <see cref="ITokenCounterSource"/> is returned only with <see cref="AnthropicOptions.ExactTokenCounting"/>; the service key is ignored, except that <c>lari.tools.deferred</c> and <c>lari.context.server_edits</c> return a <c>Func&lt;string?, bool&gt;</c> saying whether a model can have declared tools withheld, or its context compacted and edited by the API.</remarks>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(Func<string?, bool>) && serviceKey is DeferredToolsServiceKey
            ? (Func<string?, bool>)SupportsToolChanges
            : serviceType == typeof(Func<string?, bool>) && serviceKey is ServerEditsServiceKey
            ? (Func<string?, bool>)SupportsServerContextEdits
            : serviceType == typeof(Func<string?, bool>) && serviceKey is MidSystemServiceKey
            ? (Func<string?, bool>)SupportsMidSystem
            : serviceType == typeof(Func<string?, bool>) && serviceKey is MidEffortServiceKey
            ? (Func<string?, bool>)SupportsPerMessageEffort
            : serviceType == typeof(ChatClientMetadata)
            ? new ChatClientMetadata("anthropic", new Uri(_options.BaseUrl), _options.Model)
            : serviceType == typeof(ITokenCounterSource) && !_options.ExactTokenCounting ? null
            : serviceType.IsInstanceOfType(this) ? this : null;
    /// <inheritdoc/>
    /// <remarks>Disposes the HTTP client only when this client created it.</remarks>
    public void Dispose() { if (_ownsClient) _client.Dispose(); }
}
