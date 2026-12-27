using Amazon;
using Amazon.Bedrock;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.Runtime.Documents;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Models;
using Lari.AI.Providers.Amazon.Pricing;
using Microsoft.Extensions.AI;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Lari.AI.Providers.Amazon.Chat;

/// <summary>
/// <see cref="IChatClient"/> over the Amazon Bedrock Converse API (<c>Converse</c> and <c>ConverseStream</c>). Request fields that depend on the model
/// (reasoning, caching, sampling, tool choice) are shaped by <see cref="BedrockRequestShaper"/> from <see cref="BedrockModelRules"/>. Failures are thrown as
/// <see cref="LariException"/>. Models are listed through the Bedrock control-plane client.
/// </summary>
public sealed class BedrockChatClient : IChatClient, ILariKindModelProvider
{
    /// <summary>
    /// <see cref="UsageDetails.AdditionalCounts"/> key carrying Converse cache-write input tokens.
    /// </summary>
    internal const string CacheWriteInputTokensCountKey = "cache_write_input_tokens";

    /// <summary>The part of the cache-write tokens written with the one-hour TTL (Converse <c>usage.cacheDetails</c>), which the cost calculation prices separately.</summary>
    internal const string CacheWrite1hInputTokensCountKey = "cache_write_1h_input_tokens";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly BedrockOptions _options;
    private readonly BedrockRequestShaper _shaper;
    private readonly AmazonBedrockRuntimeClient _runtimeClient;
    private readonly AmazonBedrockClient _bedrockClient;
    private readonly bool _ownsRuntimeClient;
    private readonly bool _ownsBedrockClient;

    /// <summary>
    /// Creates the client. Without explicit clients it builds a runtime and a control-plane client for <see cref="BedrockOptions.Region"/>, using the Bedrock API key,
    /// the explicit access key pair, the named profile or the default AWS credential chain, in that order of precedence.
    /// </summary>
    /// <param name="options">Region, model, credentials and request settings. Must not be <see langword="null"/>.</param>
    /// <param name="runtimeClient">Runtime client to use instead of a freshly built one; it is not disposed by this instance.</param>
    /// <param name="bedrockClient">Control-plane client to use instead of a freshly built one; it is not disposed by this instance.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="LariException">Category <see cref="LariErrorCategory.InvalidRequest"/>: the credentials are inconsistent (a lone access key or secret, a session token without a pair) or the named profile does not exist.</exception>
    public BedrockChatClient(BedrockOptions options, AmazonBedrockRuntimeClient? runtimeClient = null, AmazonBedrockClient? bedrockClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _shaper = new BedrockRequestShaper(options);
        _ownsRuntimeClient = runtimeClient is null;
        _ownsBedrockClient = bedrockClient is null;

        var region = RegionEndpoint.GetBySystemName(options.Region);

        if (runtimeClient != null)
        {
            _runtimeClient = runtimeClient;
        }
        else if (ResolveCredentials(options) is { } runtimeCredentials)
        {
            _runtimeClient = new AmazonBedrockRuntimeClient(runtimeCredentials, BuildClientConfig<AmazonBedrockRuntimeConfig>(options, region));
        }
        else
        {
            _runtimeClient = new AmazonBedrockRuntimeClient(BuildClientConfig<AmazonBedrockRuntimeConfig>(options, region));
        }

        if (bedrockClient != null)
        {
            _bedrockClient = bedrockClient;
        }
        else if (ResolveCredentials(options) is { } bedrockCredentials)
        {
            _bedrockClient = new AmazonBedrockClient(bedrockCredentials, BuildClientConfig<AmazonBedrockConfig>(options, region));
        }
        else
        {
            _bedrockClient = new AmazonBedrockClient(BuildClientConfig<AmazonBedrockConfig>(options, region));
        }
    }

    internal static TConfig BuildClientConfig<TConfig>(BedrockOptions options, RegionEndpoint region)
        where TConfig : ClientConfig, new()
    {
        var config = new TConfig { RegionEndpoint = region };
        if (options.MaxRetries is { } maxRetries)
        {
            config.MaxErrorRetry = maxRetries;
        }
        if (options.Timeout is { } timeout)
        {
            config.Timeout = timeout;
        }
        if (!string.IsNullOrEmpty(options.EndpointOverride))
        {
            config.ServiceURL = options.EndpointOverride;
        }

        // Standard retry mode backs off exponentially with jitter and treats throttling as retryable; adaptive mode also
        // slows the client down while it is throttled.
        config.RetryMode = options.RetryMode switch
        {
            "Adaptive" => RequestRetryMode.Adaptive,
            _ => RequestRetryMode.Standard
        };

        if (!string.IsNullOrEmpty(options.ApiKey))
        {
            // A Bedrock API key is an HTTP bearer token: no request is signed and no AWS credential is looked up.
            config.AWSTokenProvider = new StaticTokenProvider(options.ApiKey);
            config.AuthSchemePreference = ["httpBearerAuth"];
        }

        return config;
    }

    internal static AWSCredentials? ResolveCredentials(BedrockOptions options)
    {
        if (!string.IsNullOrEmpty(options.SessionToken)
            && (string.IsNullOrEmpty(options.AccessKey) || string.IsNullOrEmpty(options.SecretKey)))
        {
            throw new LariException(LariErrorCategory.InvalidRequest, "The Amazon Bedrock module configuration is invalid: SessionToken requires AccessKey and SecretKey.");
        }

        if (!string.IsNullOrEmpty(options.AccessKey) || !string.IsNullOrEmpty(options.SecretKey))
        {
            if (string.IsNullOrEmpty(options.AccessKey) || string.IsNullOrEmpty(options.SecretKey))
            {
                throw new LariException(
                    LariErrorCategory.InvalidRequest,
                    "The Amazon Bedrock module configuration is invalid: both AccessKey and SecretKey must be set when providing AWS credentials explicitly.");
            }

            return string.IsNullOrEmpty(options.SessionToken)
                ? new BasicAWSCredentials(options.AccessKey, options.SecretKey)
                : new SessionAWSCredentials(options.AccessKey, options.SecretKey, options.SessionToken);
        }

        if (!string.IsNullOrEmpty(options.ProfileName))
        {
            var chain = new CredentialProfileStoreChain();
            if (!chain.TryGetAWSCredentials(options.ProfileName, out var credentials))
            {
                throw new LariException(LariErrorCategory.InvalidRequest, $"The Amazon Bedrock module configuration is invalid: the AWS profile '{options.ProfileName}' was not found.");
            }
            return credentials;
        }

        if (!string.IsNullOrEmpty(options.ApiKey))
        {
            return new AnonymousAWSCredentials();
        }

        return null;
    }

    /// <summary>Provider name <c>amazon-bedrock</c>, the regional <c>bedrock-runtime</c> endpoint and the default model.</summary>
    public ChatClientMetadata Metadata => new(
        providerName: "amazon-bedrock",
        providerUri: new Uri($"https://bedrock-runtime.{_options.Region}.amazonaws.com"),
        defaultModelId: _options.ModelId);

    /// <inheritdoc/>
    /// <remarks>
    /// One <c>Converse</c> call; retries are those of the AWS SDK (<see cref="BedrockOptions.MaxRetries"/>, <see cref="BedrockOptions.RetryMode"/>). The resolved service tier is reported in the
    /// <c>lari.bedrock.service_tier</c> additional property. SDK failures become <see cref="LariException"/> (throttling and quota rate limited, access denied unauthorized, model not ready,
    /// timeout or service unavailable model unavailable, validation errors invalid request or context-limit exceeded, client connection failures model unavailable, others provider error).
    /// </remarks>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var shaped = _shaper.Shape(chatMessages, options);
            var request = BuildConverseRequest(shaped);
            var response = await _runtimeClient.ConverseAsync(request, cancellationToken);

            var assistantMessage = new ChatMessage(ChatRole.Assistant, "");
            if (response.Output.Message != null)
            {
                foreach (var content in response.Output.Message.Content)
                {
                    if (!string.IsNullOrEmpty(content.Text))
                    {
                        assistantMessage.Contents.Add(new TextContent(content.Text));
                    }
                    if (content.ReasoningContent is { } reasoningContent)
                    {
                        assistantMessage.Contents.Add(BuildReasoningContent(reasoningContent));
                    }
                    if (content.ToolUse != null)
                    {
                        assistantMessage.Contents.Add(new FunctionCallContent(
                            content.ToolUse.ToolUseId,
                            content.ToolUse.Name,
                            MapDocumentToArguments(content.ToolUse.Input)));
                    }
                }
            }

            var finishReason = MapStopReason(response.StopReason);
            // Only the last block can be cut by the output ceiling. A tool call there may hold partial arguments, so it is reported, never run.
            if (finishReason == ChatFinishReason.Length && assistantMessage.Contents.LastOrDefault() is FunctionCallContent cut)
            {
                assistantMessage.Contents.Remove(cut);
                shaped.Notes["lari.bedrock.truncated_tool_call"] = cut.Name;
            }
            if (response.ServiceTier?.Type is { } resolvedTier) shaped.Notes["lari.bedrock.service_tier"] = resolvedTier.Value;
            return new ChatResponse(assistantMessage)
            {
                ResponseId = response.ResponseMetadata?.RequestId,
                ModelId = shaped.ModelId,
                FinishReason = finishReason,
                Usage = MapUsage(response.Usage),
                AdditionalProperties = shaped.Notes.Count > 0 ? shaped.Notes : null
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LariException(LariErrorCategory.Cancelled, "The request to Amazon Bedrock was cancelled.");
        }
        catch (AmazonServiceException ex)
        {
            throw ClassifyServiceError(ex);
        }
        catch (AmazonClientException ex)
        {
            throw new LariException(LariErrorCategory.ModelUnavailable, $"Could not connect to Amazon Bedrock: {ex.Message}", ex);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Streams <c>ConverseStream</c>. Tool-call arguments and thinking blocks are gathered across deltas; a thinking block is handed over as one signed, framed unit when it ends.
    /// Usage and the finish reason arrive in the final updates. Errors raised before or during the stream are mapped as in <see cref="GetResponseAsync"/>; cancellation is reported as <see cref="LariErrorCategory.Cancelled"/>.
    /// </remarks>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ConverseStreamResponse response;
        BedrockShapedRequest shaped;
        try
        {
            shaped = _shaper.Shape(chatMessages, options);
            var request = BuildConverseStreamRequest(shaped);
            response = await _runtimeClient.ConverseStreamAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LariException(LariErrorCategory.Cancelled, "The streaming request to Amazon Bedrock was cancelled.");
        }
        catch (AmazonServiceException ex)
        {
            throw ClassifyServiceError(ex);
        }
        catch (AmazonClientException ex)
        {
            throw new LariException(LariErrorCategory.ModelUnavailable, $"Could not connect to Amazon Bedrock: {ex.Message}", ex);
        }

        using (response)
        {
            var toolCallBuilders = new Dictionary<int, ToolCallBuilder>();
            var reasoningBlocks = new SortedDictionary<int, ReasoningBuilder>();
            global::Amazon.BedrockRuntime.Model.TokenUsage? finalUsage = null;
            var responseId = response.ResponseMetadata?.RequestId;
            var notesPending = shaped.Notes.Count > 0;
            string? streamedTier = null;
            ChatFinishReason? finish = null;

            await using var enumerator = response.Stream.GetAsyncEnumerator(cancellationToken);

            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new LariException(LariErrorCategory.Cancelled, "The streaming request to Amazon Bedrock was cancelled.");
                }
                catch (AmazonServiceException ex)
                {
                    throw ClassifyServiceError(ex);
                }
                catch (AmazonClientException ex)
                {
                    throw new LariException(LariErrorCategory.ModelUnavailable, $"Could not connect to Amazon Bedrock: {ex.Message}", ex);
                }
                catch (BedrockRuntimeEventStreamException ex)
                {
                    if (ex.InnerException is AmazonServiceException awsEx)
                    {
                        throw ClassifyServiceError(awsEx);
                    }
                    throw new LariException(LariErrorCategory.ProviderError, $"The Amazon Bedrock event stream failed: {ex.Message}", ex);
                }

                if (!hasNext)
                {
                    break;
                }

                var @event = enumerator.Current;
                var update = NewUpdate(responseId, shaped.ModelId);

                if (@event is ContentBlockDeltaEvent delta)
                {
                    var index = delta.ContentBlockIndex ?? 0;
                    if (!string.IsNullOrEmpty(delta.Delta.Text))
                    {
                        update.Contents.Add(new TextContent(delta.Delta.Text));
                    }
                    if (delta.Delta.ReasoningContent is { } reasoningDelta)
                    {
                        // Text and signature of one thinking block stream as separate deltas, and a redacted block carries
                        // only bytes. The block is gathered here and handed over as one framed, signed unit when it ends
                        // (the runtime concatenates the protected data of a turn, so the frame keeps the blocks apart).
                        if (!reasoningBlocks.TryGetValue(index, out var builder))
                        {
                            builder = new ReasoningBuilder();
                            reasoningBlocks[index] = builder;
                        }

                        if (!string.IsNullOrEmpty(reasoningDelta.Text))
                        {
                            builder.Text.Append(reasoningDelta.Text);
                            update.Contents.Add(new TextReasoningContent(reasoningDelta.Text));
                        }
                        if (!string.IsNullOrEmpty(reasoningDelta.Signature)) builder.Signature = reasoningDelta.Signature;
                        if (reasoningDelta.RedactedContent is { } redacted && redacted.Length > 0) builder.Redacted = redacted.ToArray();
                    }
                    if (delta.Delta.ToolUse is { Input.Length: > 0 } toolUseDelta)
                    {
                        if (toolCallBuilders.TryGetValue(index, out var builder))
                        {
                            builder.Arguments.Append(toolUseDelta.Input);
                        }
                    }
                }
                else if (@event is ContentBlockStartEvent start)
                {
                    if (start.Start.ToolUse is { } toolUseStart)
                    {
                        toolCallBuilders[start.ContentBlockIndex ?? 0] = new ToolCallBuilder
                        {
                            Id = toolUseStart.ToolUseId,
                            Name = toolUseStart.Name
                        };
                    }
                }
                else if (@event is ContentBlockStopEvent stop)
                {
                    var index = stop.ContentBlockIndex ?? 0;
                    if (reasoningBlocks.Remove(index, out var finished) && finished.ToContent() is { } sealedBlock)
                    {
                        update.Contents.Add(sealedBlock);
                    }
                }
                else if (@event is MessageStopEvent messageStop)
                {
                    finish = MapStopReason(messageStop.StopReason);
                    update.FinishReason = finish;
                }
                else if (@event is ConverseStreamMetadataEvent metadata)
                {
                    finalUsage = metadata.Usage;
                    if (metadata.ServiceTier?.Type is { } resolvedTier)
                    {
                        shaped.Notes["lari.bedrock.service_tier"] = resolvedTier.Value;
                        streamedTier = resolvedTier.Value;
                    }
                }

                if (update.Contents.Count > 0 || update.FinishReason != null)
                {
                    if (notesPending)
                    {
                        update.AdditionalProperties = new AdditionalPropertiesDictionary(shaped.Notes);
                        notesPending = false;
                    }

                    yield return update;
                }
            }

            if (finish is null)
            {
                // Every complete answer says why it stopped. Without it the text and the tool calls may be half of what was meant.
                throw new LariException(LariErrorCategory.ProviderError, "The Amazon Bedrock stream ended before the message did; the response is incomplete.");
            }

            // A block whose stop event never arrived is still handed over, so its signature is not lost.
            foreach (var unfinished in reasoningBlocks.Values)
            {
                if (unfinished.ToContent() is { } leftover)
                {
                    var leftoverUpdate = NewUpdate(responseId, shaped.ModelId);
                    leftoverUpdate.Contents.Add(leftover);
                    yield return leftoverUpdate;
                }
            }

            if (toolCallBuilders.Count > 0)
            {
                var toolUpdate = NewUpdate(responseId, shaped.ModelId);
                var truncated = new List<string>();
                var cut = finish == ChatFinishReason.Length;
                foreach (var builder in toolCallBuilders.Values)
                {
                    var call = BuildFunctionCallContent(builder, out var complete);
                    if (!complete && !cut)
                    {
                        throw new LariException(LariErrorCategory.ProviderError, "Amazon Bedrock sent tool call arguments that are not a JSON object.");
                    }

                    if (!complete)
                    {
                        // A tool call cut off by the output ceiling has incomplete arguments: it is reported, never run.
                        truncated.Add(call.Name);
                        continue;
                    }

                    toolUpdate.Contents.Add(call);
                }

                if (truncated.Count > 0)
                {
                    toolUpdate.AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["lari.bedrock.truncated_tool_call"] = string.Join(",", truncated)
                    };
                }

                if (toolUpdate.Contents.Count > 0 || toolUpdate.AdditionalProperties is not null) yield return toolUpdate;
            }

            if (finalUsage is not null)
            {
                var usageUpdate = NewUpdate(responseId, shaped.ModelId);
                usageUpdate.Contents.Add(new UsageContent(MapUsage(finalUsage)!));
                // The resolved tier arrives with the stream metadata, after the first update went out, so it rides on the usage update:
                // the cost of the call is the price of the tier it was served in.
                if (streamedTier is not null) usageUpdate.AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.bedrock.service_tier"] = streamedTier };
                yield return usageUpdate;
            }
        }
    }

    private static ChatResponseUpdate NewUpdate(string? responseId, string modelId) => new()
    {
        ResponseId = responseId,
        ModelId = modelId,
        Role = ChatRole.Assistant
    };

    private ConverseRequest BuildConverseRequest(BedrockShapedRequest shaped)
    {
        var request = new ConverseRequest { ModelId = shaped.ModelId, Messages = shaped.Messages };
        if (shaped.System.Count > 0) request.System = shaped.System;
        if (shaped.Additional is { } additional) request.AdditionalModelRequestFields = additional;
        request.InferenceConfig = shaped.Inference;
        request.ToolConfig = shaped.Tools;
        request.OutputConfig = shaped.Output;
        request.ServiceTier = shaped.ServiceTier;
        request.PerformanceConfig = shaped.Performance;
        if (BuildGuardrailConfig(_options) is { } guardrail) request.GuardrailConfig = guardrail;
        return request;
    }

    private ConverseStreamRequest BuildConverseStreamRequest(BedrockShapedRequest shaped)
    {
        var request = new ConverseStreamRequest { ModelId = shaped.ModelId, Messages = shaped.Messages };
        if (shaped.System.Count > 0) request.System = shaped.System;
        if (shaped.Additional is { } additional) request.AdditionalModelRequestFields = additional;
        request.InferenceConfig = shaped.Inference;
        request.ToolConfig = shaped.Tools;
        request.OutputConfig = shaped.Output;
        request.ServiceTier = shaped.ServiceTier;
        request.PerformanceConfig = shaped.Performance;
        if (BuildGuardrailStreamConfig(_options) is { } guardrail) request.GuardrailConfig = guardrail;
        return request;
    }

    private static GuardrailConfiguration? BuildGuardrailConfig(BedrockOptions options)
    {
        if (string.IsNullOrEmpty(options.GuardrailId) || string.IsNullOrEmpty(options.GuardrailVersion))
        {
            return null;
        }

        var config = new GuardrailConfiguration
        {
            GuardrailIdentifier = options.GuardrailId,
            GuardrailVersion = options.GuardrailVersion
        };
        if (!string.IsNullOrEmpty(options.GuardrailTrace)) config.Trace = new GuardrailTrace(options.GuardrailTrace);
        return config;
    }

    private static GuardrailStreamConfiguration? BuildGuardrailStreamConfig(BedrockOptions options)
    {
        if (string.IsNullOrEmpty(options.GuardrailId) || string.IsNullOrEmpty(options.GuardrailVersion))
        {
            return null;
        }

        var config = new GuardrailStreamConfiguration
        {
            GuardrailIdentifier = options.GuardrailId,
            GuardrailVersion = options.GuardrailVersion
        };
        if (!string.IsNullOrEmpty(options.GuardrailTrace)) config.Trace = new GuardrailTrace(options.GuardrailTrace);
        if (!string.IsNullOrEmpty(options.GuardrailStreamProcessingMode)) config.StreamProcessingMode = new GuardrailStreamProcessingMode(options.GuardrailStreamProcessingMode);
        return config;
    }

    /// <summary>
    /// A JSON Schema response format becomes the Converse <c>outputConfig.textFormat</c> of type json_schema. The
    /// service enforces it for the models that support structured output and rejects the call for the others, which
    /// surfaces as the usual provider error. Converse has no plain JSON mode, so that request is refused before
    /// anything is sent. Null when the options ask for no response format.
    /// </summary>
    internal static OutputConfig? BuildOutputConfig(ChatOptions? options)
    {
        if (!StructuredOutputErrors.TryGetRequest(options, out var structured))
        {
            return null;
        }

        if (structured.Schema is not { } schema)
        {
            throw StructuredOutputErrors.Unsupported(
                "bedrock",
                "the Converse API has no plain JSON mode; give the response format a JSON Schema.");
        }

        var definition = new JsonSchemaDefinition { Name = structured.SchemaName, Schema = schema.GetRawText() };
        if (!string.IsNullOrWhiteSpace(structured.SchemaDescription))
        {
            definition.Description = structured.SchemaDescription;
        }

        return new OutputConfig
        {
            TextFormat = new OutputFormat
            {
                Type = OutputFormatType.Json_schema,
                Structure = new OutputFormatStructure { JsonSchema = definition }
            }
        };
    }

    /// <param name="options">The options of the call.</param>
    /// <param name="historyHasToolBlocks">Converse refuses a history with tool blocks without a tool configuration and has no
    /// "none" choice, so such a call keeps the tools with the default choice; the runtime drops a call made anyway.</param>
    internal static ToolConfiguration? BuildToolConfig(ChatOptions? options, bool historyHasToolBlocks = false)
    {
        if (options?.Tools is not { Count: > 0 })
        {
            return null;
        }

        if (options.ToolMode is NoneChatToolMode && !historyHasToolBlocks)
        {
            return null;
        }

        var tools = options.Tools.OfType<Microsoft.Extensions.AI.AIFunction>()
            .Select(f => new Tool
            {
                ToolSpec = new ToolSpecification
                {
                    Name = f.Name,
                    Description = f.Description,
                    InputSchema = new ToolInputSchema
                    {
                        Json = BuildInputSchema(f)
                    }
                }
            }).ToList();

        var config = new ToolConfiguration { Tools = tools };

        if (BuildToolChoice(options.ToolMode) is { } toolChoice)
        {
            config.ToolChoice = toolChoice;
        }

        return config;
    }

    internal static Document BuildInputSchema(AIFunction function)
    {
        var schema = function.JsonSchema;
        if (schema.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return Document.FromObject(new { type = "object" });
        }

        return Document.FromObject(ConvertJsonElement(schema));
    }

    /// <summary>A required tool call with a name forces that tool; without a name it means "any tool".</summary>
    internal static ToolChoice? BuildToolChoice(ChatToolMode? toolMode) => toolMode switch
    {
        RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } => new ToolChoice { Tool = new SpecificToolChoice { Name = name } },
        RequiredChatToolMode => new ToolChoice { Any = new AnyToolChoice() },
        _ => null
    };

    internal static object? ConvertJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => ConvertJsonElement(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(ConvertJsonElement).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element.ToString()
    };

    private static IDictionary<string, object?>? MapDocumentToArguments(Document? document)
    {
        if (document is not { } value || value.Type != DocumentType.Dictionary)
        {
            return null;
        }

        return value.AsDictionary()
            .ToDictionary(kv => kv.Key, kv => ConvertDocumentValue(kv.Value));
    }

    private static object? ConvertDocumentValue(Document document) => document.Type switch
    {
        DocumentType.Null => null,
        DocumentType.Bool => document.AsBool(),
        DocumentType.Double => document.AsDouble(),
        DocumentType.Int => document.AsInt(),
        DocumentType.Long => document.AsLong(),
        DocumentType.String => document.AsString(),
        DocumentType.List => document.AsList().Select(ConvertDocumentValue).ToList(),
        DocumentType.Dictionary => document.AsDictionary().ToDictionary(kv => kv.Key, kv => ConvertDocumentValue(kv.Value)),
        _ => null
    };

    private static TextReasoningContent BuildReasoningContent(ReasoningContentBlock block)
    {
        var redacted = block.RedactedContent is { Length: > 0 } stream ? stream.ToArray() : null;
        var text = block.ReasoningText?.Text;
        return new TextReasoningContent(text ?? string.Empty)
        {
            ProtectedData = BedrockReasoningEnvelope.Pack(text, block.ReasoningText?.Signature, redacted)
        };
    }

    private static FunctionCallContent BuildFunctionCallContent(ToolCallBuilder builder, out bool complete)
    {
        IDictionary<string, object?>? arguments = null;
        complete = true;
        var argsJson = builder.Arguments.ToString();
        if (!string.IsNullOrWhiteSpace(argsJson))
        {
            try
            {
                arguments = JsonSerializer.Deserialize<IDictionary<string, object?>>(argsJson, JsonOptions);
            }
            catch (JsonException)
            {
                arguments = null;
                complete = false;
            }
        }

        return new FunctionCallContent(
            builder.Id ?? Guid.NewGuid().ToString(),
            builder.Name ?? "unknown",
            arguments);
    }

    /// <summary>
    /// Maps the Converse stop reasons (<c>end_turn</c>, <c>tool_use</c>, <c>max_tokens</c>, <c>stop_sequence</c>,
    /// <c>guardrail_intervened</c>, <c>content_filtered</c>, <c>malformed_model_output</c>, <c>malformed_tool_use</c>,
    /// <c>model_context_window_exceeded</c>); a value the adapter does not know is passed through unchanged.
    /// </summary>
    internal static ChatFinishReason? MapStopReason(StopReason? reason) => reason?.Value switch
    {
        "end_turn" or "stop_sequence" => ChatFinishReason.Stop,
        "max_tokens" or "model_context_window_exceeded" => ChatFinishReason.Length,
        "tool_use" => ChatFinishReason.ToolCalls,
        "content_filtered" or "guardrail_intervened" or "refusal" => ChatFinishReason.ContentFilter,
        null or "" => null,
        { } other => new ChatFinishReason(other)
    };

    internal static UsageDetails? MapUsage(global::Amazon.BedrockRuntime.Model.TokenUsage? usage)
    {
        if (usage == null) return null;

        // Converse inputTokens already excludes cache reads and cache writes, so it is
        // reported as-is. Cache writes have no dedicated UsageDetails field, so they travel
        // in AdditionalCounts; the one-hour part (usage.cacheDetails) is priced at the one-hour write rate.
        var details = new UsageDetails
        {
            InputTokenCount = usage.InputTokens,
            OutputTokenCount = usage.OutputTokens,
            TotalTokenCount = usage.TotalTokens,
            CachedInputTokenCount = usage.CacheReadInputTokens
        };

        var counts = new AdditionalPropertiesDictionary<long>();
        if (usage.CacheWriteInputTokens is int cacheWriteTokens and > 0)
        {
            counts[CacheWriteInputTokensCountKey] = cacheWriteTokens;
        }

        var oneHour = usage.CacheDetails?
            .Where(detail => string.Equals(detail.Ttl?.Value, "1h", StringComparison.OrdinalIgnoreCase))
            .Sum(detail => (long)(detail.InputTokens ?? 0)) ?? 0;
        if (oneHour > 0)
        {
            counts[CacheWrite1hInputTokensCountKey] = oneHour;
        }

        if (counts.Count > 0) details.AdditionalCounts = counts;
        return details;
    }

    private static LariException ClassifyServiceError(AmazonServiceException ex) =>
        new(ClassifyAwsError(ex), $"Amazon Bedrock request failed: {ex.Message}", ex);

    private static LariErrorCategory ClassifyAwsError(AmazonServiceException ex)
    {
        if (ex is ThrottlingException)
            return LariErrorCategory.RateLimited;
        if (ex is AccessDeniedException)
            return LariErrorCategory.Unauthorized;
        if (ex is ModelNotReadyException)
            return LariErrorCategory.ModelUnavailable;
        if (ex is ModelTimeoutException)
            return LariErrorCategory.ModelUnavailable;
        if (ex is ResourceNotFoundException)
            return LariErrorCategory.InvalidRequest;
        if (ex is ServiceQuotaExceededException)
            return LariErrorCategory.RateLimited;
        if (ex is ServiceUnavailableException)
            return LariErrorCategory.ModelUnavailable;
        if (ex is InternalServerException)
            return LariErrorCategory.ProviderError;

        if (ex is ValidationException)
        {
            // Bedrock has one exception type for every refused request and each model family words its overflow its own way.
            return ex.StatusCode == HttpStatusCode.RequestEntityTooLarge || ContextOverflowMessage.Matches(ex.Message)
                ? LariErrorCategory.ContextLimitExceeded
                : LariErrorCategory.InvalidRequest;
        }

        if (ex is ModelStreamErrorException)
            return LariErrorCategory.ProviderError;

        return ex.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => LariErrorCategory.Unauthorized,
            HttpStatusCode.NotFound => LariErrorCategory.InvalidRequest,
            HttpStatusCode.TooManyRequests => LariErrorCategory.RateLimited,
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.InternalServerError => LariErrorCategory.ProviderError,
            _ => LariErrorCategory.ProviderError
        };
    }

    /// <inheritdoc/>
    /// <remarks>Returns the <see cref="ChatClientMetadata"/> for that type and this instance for any type it is assignable to; the key is ignored and anything else yields <see langword="null"/>.</remarks>
    public object? GetService(System.Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata)
            ? Metadata
            : serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>Disposes the runtime and control-plane clients that this instance created; clients passed to the constructor stay with their owner.</summary>
    public void Dispose()
    {
        if (_ownsRuntimeClient)
        {
            _runtimeClient.Dispose();
        }

        if (_ownsBedrockClient)
        {
            _bedrockClient.Dispose();
        }
    }

    /// <summary>Lists the chat models of the Region: foundation models and, when <see cref="BedrockOptions.IncludeInferenceProfiles"/> is set, system-defined inference profiles. A static fallback list is returned when the account cannot list foundation models.</summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
        => await BedrockModelCatalog.ListAsync(_bedrockClient, _options, cancellationToken).ConfigureAwait(false);

    /// <summary>Lists the models of one kind: <c>chat</c> (the default list), or the <c>embedding</c>, <c>image</c>, <c>video</c> and <c>speech</c> foundation models of the Region.</summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(string kind, CancellationToken cancellationToken = default)
        => kind == "chat"
            ? await ListModelsAsync(cancellationToken).ConfigureAwait(false)
            : await BedrockModelCatalog.ListByKindAsync(_bedrockClient, kind, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Lists every foundation model and modality in this AWS Region so the
    /// pricing provider can join the official AWS price list to exact Bedrock
    /// model IDs, including embedding models that are not chat options.
    /// </summary>
    public async Task<IReadOnlyList<BedrockPricingModelInfo>> ListPricingModelsAsync(
        CancellationToken cancellationToken = default)
    {
        var response = await _bedrockClient.ListFoundationModelsAsync(
            new global::Amazon.Bedrock.Model.ListFoundationModelsRequest(),
            cancellationToken).ConfigureAwait(false);

        return response.ModelSummaries
            .Select(model => new BedrockPricingModelInfo(
                model.ModelId,
                model.ModelName,
                model.OutputModalities.Contains("TEXT", StringComparer.OrdinalIgnoreCase),
                model.OutputModalities.Contains("EMBEDDING", StringComparer.OrdinalIgnoreCase)))
            .ToList();
    }

    private sealed class ToolCallBuilder
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public StringBuilder Arguments { get; } = new();
    }

    private sealed class ReasoningBuilder
    {
        public StringBuilder Text { get; } = new();
        public string? Signature { get; set; }
        public byte[]? Redacted { get; set; }

        /// <summary>The finished block with its framed signature, or null when nothing worth returning to the model was received.</summary>
        public TextReasoningContent? ToContent()
        {
            if (Redacted is null && string.IsNullOrEmpty(Signature))
            {
                // Unsigned thinking cannot be returned to Claude; the text already streamed as it arrived.
                return null;
            }

            return new TextReasoningContent(string.Empty)
            {
                ProtectedData = BedrockReasoningEnvelope.Pack(Text.ToString(), Signature, Redacted)
            };
        }
    }
}
