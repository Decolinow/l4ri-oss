using Google.Api.Gax.Grpc;
using Google.Cloud.AIPlatform.V1;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProtobufValue = Google.Protobuf.WellKnownTypes.Value;

namespace Lari.AI.Providers.Google.Chat;

/// <summary>
/// <see cref="IChatClient"/> over the Vertex AI Prediction gRPC API (<c>GenerateContent</c> and <c>StreamGenerateContent</c>) with application
/// default credentials. Handles text, reasoning ("thought") parts with their signatures, tool calls, safety settings and cached content. Failures are
/// thrown as <see cref="LariException"/> (mapped from the gRPC status). Models are listed through the Vertex Model Service.
/// </summary>
public sealed class VertexAIChatClient : IChatClient, ILariModelProvider
{
    private readonly VertexAIOptions _options;
    private readonly PredictionServiceClient _client;
    private readonly ModelServiceClient _modelClient;

    /// <summary>Creates the client. Without explicit clients it builds a prediction and a model-service client for <see cref="VertexAIOptions.ApiEndpoint"/>, or for <c>{Location}-aiplatform.googleapis.com</c> when none is set.</summary>
    /// <param name="options">Project, location, model and request settings. Must not be <see langword="null"/>.</param>
    /// <param name="client">Prediction client to use instead of a freshly built one (tests, custom channels).</param>
    /// <param name="modelClient">Model-service client to use instead of a freshly built one.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public VertexAIChatClient(VertexAIOptions options, PredictionServiceClient? client = null, ModelServiceClient? modelClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        var endpoint = options.ApiEndpoint ?? $"{options.Location}-aiplatform.googleapis.com";

        _client = client ?? new PredictionServiceClientBuilder
        {
            Endpoint = endpoint
        }.Build();

        _modelClient = modelClient ?? new ModelServiceClientBuilder
        {
            Endpoint = endpoint
        }.Build();
    }

    /// <summary>Provider name <c>vertex-ai</c>, the endpoint (<see cref="VertexAIOptions.ApiEndpoint"/> when set, otherwise the regional host derived from <see cref="VertexAIOptions.Location"/>) and the default model.</summary>
    public ChatClientMetadata Metadata => new(
        providerName: "vertex-ai",
        providerUri: _options.ResolveProviderUri(),
        defaultModelId: _options.ModelId);

    /// <inheritdoc/>
    /// <remarks>
    /// One <c>GenerateContent</c> call; the client adds no retry or timeout of its own (the gRPC client defaults apply). The model is
    /// <see cref="ChatOptions.ModelId"/> or <see cref="VertexAIOptions.ModelId"/>, addressed as <c>projects/{project}/locations/{location}/publishers/{publisher}/models/{model}</c>
    /// unless <see cref="VertexAIOptions.ModelPath"/> is set. A prompt refused by the service (no candidate and a block reason) finishes with <see cref="ChatFinishReason.ContentFilter"/>.
    /// gRPC failures become <see cref="LariException"/> (unauthenticated/permission denied unauthorized, resource exhausted rate limited, unavailable or deadline exceeded model unavailable,
    /// invalid argument or not found invalid request, or context-limit exceeded when the detail mentions the context or token limit).
    /// </remarks>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var request = BuildRequest(chatMessages, options);
            var response = await _client.GenerateContentAsync(request, cancellationToken);
            return MapResponse(response, ResolveModel(options));
        }
        catch (RpcException ex)
        {
            throw NormalizeError(ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LariException(LariErrorCategory.Cancelled, "The request to Google Vertex AI was cancelled.");
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Streams <c>StreamGenerateContent</c>. Content updates are yielded as they arrive; the usage of the last chunk that reported it is emitted once, as a final
    /// <see cref="UsageContent"/> update. Cancellation is reported as <see cref="LariErrorCategory.Cancelled"/>.
    /// </remarks>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(chatMessages, options);
        using var stream = _client.StreamGenerateContent(request, CallSettings.FromCancellationToken(cancellationToken));
        await foreach (var update in GetStreamingResponseAsync(stream.GetResponseStream(), cancellationToken, ResolveModel(options)))
        {
            yield return update;
        }
    }

    internal async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IAsyncEnumerable<GenerateContentResponse> responses,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        string? requestModel = null)
    {
        // The model the caller asked for (an agent may override the module default), not modelVersion: pricing is by exact id.
        var modelId = string.IsNullOrWhiteSpace(requestModel) ? _options.ModelId : requestModel;
        await using var enumerator = responses.GetAsyncEnumerator(cancellationToken);

        GenerateContentResponse.Types.UsageMetadata? finalUsage = null;
        var callOrdinals = new Dictionary<string, int>(StringComparer.Ordinal);
        var stopped = false;

        while (true)
        {
            var hasNext = false;
            LariException? failure = null;
            try
            {
                hasNext = await enumerator.MoveNextAsync();
            }
            catch (RpcException ex)
            {
                failure = NormalizeError(ex);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                failure = new LariException(LariErrorCategory.Cancelled, "The streaming request to Google Vertex AI was cancelled.");
            }

            if (failure is not null)
            {
                // The tokens reported so far are billed even though the answer is lost.
                if (finalUsage is not null)
                {
                    yield return UsageUpdate(finalUsage, modelId, partial: true);
                }

                throw failure;
            }

            if (!hasNext)
            {
                break;
            }

            var response = enumerator.Current;
            var update = new ChatResponseUpdate
            {
                ResponseId = response.ResponseId,
                ModelId = modelId,
                Role = ChatRole.Assistant
            };

            var firstCandidate = response.Candidates.FirstOrDefault();
            if (firstCandidate != null)
            {
                ReadParts(firstCandidate, update.Contents, callOrdinals);
                update.FinishReason = MapFinishReason(firstCandidate.FinishReason);
            }
            else if (BlockedFinishReason(response) is { } blocked)
            {
                update.FinishReason = blocked;
            }

            stopped |= update.FinishReason is not null;
            if (response.UsageMetadata != null)
            {
                finalUsage = response.UsageMetadata;
            }

            if (update.Contents.Count > 0 || update.FinishReason != null)
            {
                yield return update;
            }
        }

        if (!stopped)
        {
            throw new LariException(LariErrorCategory.ProviderError, "The Google Vertex AI stream ended without a stop reason; the response is incomplete.");
        }

        if (finalUsage is not null)
        {
            yield return UsageUpdate(finalUsage, modelId, partial: false);
        }
    }

    private static ChatResponseUpdate UsageUpdate(GenerateContentResponse.Types.UsageMetadata usage, string modelId, bool partial)
    {
        var update = new ChatResponseUpdate
        {
            ModelId = modelId,
            Role = ChatRole.Assistant
        };
        update.Contents.Add(new UsageContent(MapUsage(usage)!));
        if (partial)
        {
            update.AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.usage.partial"] = true };
        }

        return update;
    }

    // Every Gemini generation model reads images; the model list does not say so.
    private static IReadOnlyDictionary<string, bool>? ImageInputOf(string id)
        => id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) && !id.Contains("embedding", StringComparison.OrdinalIgnoreCase)
            ? new Dictionary<string, bool> { ["image_input"] = true }
            : null;

    private ChatResponse MapResponse(GenerateContentResponse response, string modelId)
    {
        var assistantMessage = new ChatMessage(ChatRole.Assistant, "");
        var firstCandidate = response.Candidates.FirstOrDefault();
        ChatFinishReason? finish;

        if (firstCandidate != null)
        {
            ReadParts(firstCandidate, assistantMessage.Contents, new Dictionary<string, int>(StringComparer.Ordinal));
            finish = MapFinishReason(firstCandidate.FinishReason);
        }
        else
        {
            // No candidate and a block reason: the prompt was refused. It is a content filter finish, never an empty success.
            finish = BlockedFinishReason(response);
        }

        return new ChatResponse(assistantMessage)
        {
            ResponseId = response.ResponseId,
            ModelId = modelId,
            FinishReason = finish,
            Usage = MapUsage(response.UsageMetadata)
        };
    }

    /// <summary>
    /// Maps the parts of a candidate. A thought part is reasoning, never answer text. The signature a function call part
    /// carries (Gemini 3 and later require it back with the call) travels in a separate empty reasoning content, whose
    /// value is self-delimiting because the runtime concatenates the blobs of a streamed answer. The signature of a
    /// thought part keeps its original form (the base64 value).
    /// </summary>
    private static void ReadParts(Candidate candidate, IList<AIContent> contents, Dictionary<string, int> callOrdinals)
    {
        if (candidate.Content is null)
        {
            return;
        }

        // One counter for the whole answer: a streamed answer reaches this method once per chunk.
        const string CounterKey = "\0calls";
        var callIndex = callOrdinals.GetValueOrDefault(CounterKey);
        foreach (var part in candidate.Content.Parts)
        {
            if (part.FunctionCall != null)
            {
                if (!part.ThoughtSignature.IsEmpty)
                {
                    contents.Add(new TextReasoningContent(string.Empty)
                    {
                        ProtectedData = CallSignature.Pack(callIndex, Convert.ToBase64String(part.ThoughtSignature.ToByteArray()))
                    });
                }

                contents.Add(BuildFunctionCallContent(part.FunctionCall, callOrdinals));
                callIndex++;
                callOrdinals[CounterKey] = callIndex;
            }
            else if (part.Thought)
            {
                // A "thought" part is Gemini's extended-thinking content, distinct from the answer text. The signature is
                // an opaque, provider-signed blob that must be replayed verbatim on a later turn.
                if (!string.IsNullOrEmpty(part.Text) || !part.ThoughtSignature.IsEmpty)
                {
                    contents.Add(new TextReasoningContent(part.Text ?? string.Empty)
                    {
                        ProtectedData = part.ThoughtSignature.IsEmpty ? null : Convert.ToBase64String(part.ThoughtSignature.ToByteArray())
                    });
                }
            }
            else if (!string.IsNullOrEmpty(part.Text))
            {
                contents.Add(new TextContent(part.Text));
            }
        }
    }

    /// <summary>A prompt the service refused (no candidate, a block reason) is a content filter finish.</summary>
    private static ChatFinishReason? BlockedFinishReason(GenerateContentResponse response)
        => response.PromptFeedback is { } feedback
            && feedback.BlockReason != GenerateContentResponse.Types.PromptFeedback.Types.BlockedReason.Unspecified
                ? ChatFinishReason.ContentFilter
                : null;

    private string ResolveModel(ChatOptions? options) => string.IsNullOrWhiteSpace(options?.ModelId) ? _options.ModelId : options!.ModelId!;

    private GenerateContentRequest BuildRequest(IEnumerable<ChatMessage> chatMessages, ChatOptions? options)
    {
        var request = new GenerateContentRequest
        {
            Model = _options.ModelPath
                ?? $"projects/{_options.ProjectId}/locations/{_options.Location}/publishers/{_options.ModelPublisher}/models/{ResolveModel(options)}"
        };

        if (!string.IsNullOrEmpty(_options.CachedContent))
        {
            request.CachedContent = _options.CachedContent;
        }

        if (_options.SafetySettings.Count > 0)
        {
            foreach (var setting in _options.SafetySettings)
            {
                if (System.Enum.TryParse<HarmCategory>(setting.Category, ignoreCase: true, out var category)
                    && System.Enum.TryParse<SafetySetting.Types.HarmBlockThreshold>(setting.Threshold, ignoreCase: true, out var threshold))
                {
                    request.SafetySettings.Add(new SafetySetting
                    {
                        Category = category,
                        Threshold = threshold
                    });
                }
            }
        }

        var systemPrompts = MapSystemPrompts(chatMessages);
        if (systemPrompts.Count > 0)
        {
            request.SystemInstruction = new Content { Role = "user", Parts = { systemPrompts } };
        }

        ApplyGenerationConfig(request, options, _options.ModelPath ?? ResolveModel(options), DefaultEffort(_options.DefaultThinkingLevel));
        ApplyTools(request, options);

        // Gemini correlates FunctionResponse by function name; map our call ids back to names
        // so tool results from previous turns land on the right function.
        var callIdToName = new Dictionary<string, string>();
        foreach (var msg in chatMessages)
        {
            foreach (var item in msg.Contents)
            {
                if (item is FunctionCallContent fcc && !string.IsNullOrEmpty(fcc.CallId))
                {
                    callIdToName[fcc.CallId] = fcc.Name;
                }
            }
        }

        foreach (var msg in chatMessages)
        {
            if (msg.Role == ChatRole.System)
            {
                continue;
            }

            var content = new Content
            {
                Role = msg.Role == ChatRole.User || msg.Role == ChatRole.Tool ? "user" : "model"
            };
            var callSignatures = msg.Contents.OfType<TextReasoningContent>()
                .SelectMany(reasoning => CallSignature.Unpack(reasoning.ProtectedData))
                .ToList();
            var callIndex = 0;

            foreach (var item in msg.Contents)
            {
                switch (item)
                {
                    case TextContent tc:
                        content.Parts.Add(new Part { Text = tc.Text });
                        break;

                    case TextReasoningContent trc:
                        // Round-tripped back to the provider verbatim: Gemini
                        // requires a prior thought's signature present when a
                        // later turn in the same message includes a function
                        // call, to validate the thinking that led to it. A blob
                        // that holds only function call signatures has no thought.
                        var thoughtSignature = CallSignature.ThoughtSignature(trc.ProtectedData);
                        if (thoughtSignature is not null || !string.IsNullOrEmpty(trc.Text))
                        {
                            content.Parts.Add(new Part
                            {
                                Text = trc.Text,
                                Thought = true,
                                ThoughtSignature = thoughtSignature is not null
                                    ? global::Google.Protobuf.ByteString.FromBase64(thoughtSignature)
                                    : global::Google.Protobuf.ByteString.Empty
                            });
                        }
                        break;

                    case FunctionCallContent fcc:
                    {
                        var callPart = new Part
                        {
                            FunctionCall = new FunctionCall
                            {
                                Name = fcc.Name,
                                Args = ToProtobufStruct(fcc.Arguments)
                            }
                        };
                        // Gemini 3 and later reject a call without the signature it was returned with.
                        if (callSignatures.FirstOrDefault(sig => sig.Index == callIndex) is { Value: not null } callSignature)
                        {
                            callPart.ThoughtSignature = global::Google.Protobuf.ByteString.FromBase64(callSignature.Value);
                        }

                        content.Parts.Add(callPart);
                        callIndex++;
                        break;
                    }

                    case DataContent data when !string.IsNullOrWhiteSpace(data.MediaType):
                        content.Parts.Add(new Part
                        {
                            InlineData = new Blob { MimeType = data.MediaType, Data = global::Google.Protobuf.ByteString.CopyFrom(data.Data.Span) }
                        });
                        break;

                    case UriContent uri:
                        content.Parts.Add(new Part { FileData = new FileData { MimeType = uri.MediaType, FileUri = uri.Uri.OriginalString } });
                        break;

                    case FunctionResultContent frc:
                        content.Parts.Add(new Part
                        {
                            FunctionResponse = new FunctionResponse
                            {
                                Name = callIdToName.TryGetValue(frc.CallId ?? string.Empty, out var name)
                                    ? name
                                    : frc.CallId ?? "unknown",
                                Response = ToProtobufStruct(frc.Exception is { } failure
                                    ? new Dictionary<string, object?> { ["error"] = string.IsNullOrWhiteSpace(failure.Message) ? "the tool failed." : failure.Message }
                                    : MapResult(frc.Result))
                            }
                        });
                        break;
                }
            }

            // Consecutive turns of one role are one turn: the answers to parallel calls must share a single user turn.
            if (request.Contents.Count > 0 && request.Contents[^1].Role == content.Role && content.Parts.Count > 0)
            {
                request.Contents[^1].Parts.Add(content.Parts);
            }
            else if (content.Parts.Count > 0)
            {
                request.Contents.Add(content);
            }
        }

        return request;
    }

    private static List<Part> MapSystemPrompts(IEnumerable<ChatMessage> chatMessages)
    {
        return chatMessages
            .Where(m => m.Role == ChatRole.System)
            .SelectMany(m => m.Contents.OfType<TextContent>())
            .Select(t => t.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => new Part { Text = t! })
            .ToList();
    }

    /// <summary>
    /// The reasoning effort of the module's <c>DefaultThinkingLevel</c> (<c>minimal</c>, <c>low</c>, <c>medium</c>,
    /// <c>high</c>), or null when none is set. It applies only when the caller sets no reasoning effort of its own.
    /// </summary>
    internal static ReasoningEffort? DefaultEffort(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "minimal" => ReasoningEffort.None,
        "low" => ReasoningEffort.Low,
        "medium" => ReasoningEffort.Medium,
        "high" => ReasoningEffort.High,
        _ => null
    };

    internal static void ApplyGenerationConfig(
        GenerateContentRequest request, ChatOptions? options, string model, ReasoningEffort? defaultEffort = null)
    {
        if (options is null)
        {
            if (defaultEffort is null)
            {
                return;
            }

            options = new ChatOptions();
        }

        var config = new GenerationConfig();
        var set = false;

        if (options.Temperature is { } temperature) { config.Temperature = temperature; set = true; }
        if (options.TopP is { } topP) { config.TopP = topP; set = true; }
        if (options.TopK is { } topK) { config.TopK = topK; set = true; }
        if (options.MaxOutputTokens is { } maxTokens) { config.MaxOutputTokens = maxTokens; set = true; }
        if (options.StopSequences is { Count: > 0 } stopSequences) { config.StopSequences.AddRange(stopSequences); set = true; }
        if (options.Seed is { } seed) { config.Seed = (int)seed; set = true; }
        if (options.PresencePenalty is { } presencePenalty) { config.PresencePenalty = presencePenalty; set = true; }
        if (options.FrequencyPenalty is { } frequencyPenalty) { config.FrequencyPenalty = frequencyPenalty; set = true; }

        // A JSON response format becomes controlled generation: application/json plus, when a schema is given, the
        // standard JSON Schema form of the parameter (response_json_schema) rather than the OpenAPI subset.
        if (StructuredOutputErrors.TryGetRequest(options, out var structured))
        {
            config.ResponseMimeType = "application/json";
            if (structured.Schema is { } responseSchema)
            {
                config.ResponseJsonSchema = global::Google.Protobuf.WellKnownTypes.Value.Parser.ParseJson(responseSchema.GetRawText());
            }

            set = true;
        }

        var effectiveReasoning = options.Reasoning?.Effort is null && defaultEffort is { } fallbackEffort
            ? new ReasoningOptions { Effort = fallbackEffort, Output = options.Reasoning?.Output }
            : options.Reasoning;
        if (effectiveReasoning is { } reasoning && (reasoning.Effort is not null || reasoning.Output is not null))
        {
            // Thought summaries only when asked for (Summary or Full); an effort alone must not return them.
            var thinking = new GenerationConfig.Types.ThinkingConfig
            {
                IncludeThoughts = reasoning.Output is ReasoningOutput.Summary or ReasoningOutput.Full
            };
            if (reasoning.Effort is { } effort)
            {
                if (model.Contains("gemini-2.5", StringComparison.OrdinalIgnoreCase))
                {
                    // Gemini 2.5 takes a token budget, not a level (https://ai.google.dev/gemini-api/docs/thinking).
                    thinking.ThinkingBudget = MapThinkingBudget(effort, model.Contains("pro", StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    thinking.ThinkingLevel = MapThinkingLevel(effort);
                }
            }

            config.ThinkingConfig = thinking;
            set = true;
        }

        if (set)
        {
            request.GenerationConfig = config;
        }
    }

    private static void ApplyTools(GenerateContentRequest request, ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 })
        {
            return;
        }

        var tool = new Tool();
        foreach (var t in options.Tools)
        {
            if (t is Microsoft.Extensions.AI.AIFunction func)
            {
                var declaration = new FunctionDeclaration
                {
                    Name = func.Name,
                    Description = func.Description
                };
                if (BuildParametersJsonSchema(func) is { } parameters)
                {
                    declaration.ParametersJsonSchema = parameters;
                }

                tool.FunctionDeclarations.Add(declaration);
            }
        }

        if (tool.FunctionDeclarations.Count > 0)
        {
            request.Tools.Add(tool);
        }

        ApplyToolConfig(request, options);
    }

    /// <summary>
    /// The function's JSON Schema sent as <c>parametersJsonSchema</c>, unchanged: nullable types (<c>["string","null"]</c>),
    /// <c>$ref</c>/<c>$defs</c>, <c>oneOf</c>, <c>const</c> and nested objects all survive, which the OpenAPI <c>parameters</c>
    /// form cannot carry. Null for a function without parameters (the field stays unset).
    /// </summary>
    internal static ProtobufValue? BuildParametersJsonSchema(AIFunction function)
    {
        var schema = function.JsonSchema;
        if (schema.ValueKind != JsonValueKind.Object
            || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object
            || !properties.EnumerateObject().Any())
        {
            return null;
        }

        return ProtobufValue.Parser.ParseJson(schema.GetRawText());
    }

    internal static void ApplyToolConfig(GenerateContentRequest request, ChatOptions? options)
    {
        if (options?.ToolMode is not { } toolMode)
        {
            return;
        }

        var config = new FunctionCallingConfig();
        switch (toolMode)
        {
            case RequiredChatToolMode required:
                config.Mode = FunctionCallingConfig.Types.Mode.Any;
                if (!string.IsNullOrEmpty(required.RequiredFunctionName))
                {
                    config.AllowedFunctionNames.Add(required.RequiredFunctionName);
                }
                break;
            case NoneChatToolMode:
                config.Mode = FunctionCallingConfig.Types.Mode.None;
                break;
            default:
                return;
        }

        request.ToolConfig = new ToolConfig { FunctionCallingConfig = config };
    }

    private static Struct ToProtobufStruct(IDictionary<string, object?>? arguments)
    {
        var result = new Struct();
        if (arguments is not null)
        {
            foreach (var argument in arguments)
            {
                result.Fields[argument.Key] = ToProtobufValue(argument.Value);
            }
        }

        return result;
    }

    private static IDictionary<string, object?> MapResult(object? result) => result switch
    {
        IDictionary<string, object?> dictionary => dictionary,
        null => new Dictionary<string, object?>(),
        _ => new Dictionary<string, object?> { ["result"] = result }
    };

    private static FunctionCallContent BuildFunctionCallContent(FunctionCall call, Dictionary<string, int> ordinals)
    {
        var arguments = call.Args is { Fields.Count: > 0 }
            ? call.Args.Fields.ToDictionary(kv => kv.Key, kv => ProtobufValueToObject(kv.Value))
            : null;

        // Two identical parallel calls would share a hash; the ordinal keeps their ids (and so their results) apart.
        var id = StableToolCallId(call.Name, arguments);
        var ordinal = ordinals.GetValueOrDefault(id);
        ordinals[id] = ordinal + 1;
        return new FunctionCallContent(ordinal == 0 ? id : $"{id}#{ordinal}", call.Name, arguments);
    }

    private static string StableToolCallId(string name, IDictionary<string, object?>? arguments)
    {
        var json = JsonSerializer.Serialize(arguments);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{name}:{json}")));
        return $"{name}:{hash[..16]}";
    }

    private static object? ProtobufValueToObject(ProtobufValue value) => value.KindCase switch
    {
        ProtobufValue.KindOneofCase.NullValue => null,
        ProtobufValue.KindOneofCase.NumberValue => value.NumberValue,
        ProtobufValue.KindOneofCase.StringValue => value.StringValue,
        ProtobufValue.KindOneofCase.BoolValue => value.BoolValue,
        ProtobufValue.KindOneofCase.StructValue => value.StructValue.Fields.ToDictionary(kv => kv.Key, kv => ProtobufValueToObject(kv.Value)),
        ProtobufValue.KindOneofCase.ListValue => value.ListValue.Values.Select(ProtobufValueToObject).ToList(),
        _ => value.ToString()
    };

    internal static ProtobufValue ToProtobufValue(object? value)
    {
        if (value == null) return ProtobufValue.ForNull();

        switch (value)
        {
            case string s: return ProtobufValue.ForString(s);
            case bool b: return ProtobufValue.ForBool(b);
            case short sh: return ProtobufValue.ForNumber(sh);
            case byte by: return ProtobufValue.ForNumber(by);
            case int i: return ProtobufValue.ForNumber(i);
            case long l: return ProtobufValue.ForNumber(l);
            case uint ui: return ProtobufValue.ForNumber(ui);
            case ulong ul: return ProtobufValue.ForNumber(ul);
            case float f: return ProtobufValue.ForNumber(f);
            case double d: return ProtobufValue.ForNumber(d);
            case decimal m: return ProtobufValue.ForNumber((double)m);
            case JsonElement je: return JsonElementToValue(je);
            case IDictionary<string, object?> dict:
            {
                var structValue = new Struct();
                foreach (var kvp in dict)
                {
                    structValue.Fields[kvp.Key] = ToProtobufValue(kvp.Value);
                }
                return ProtobufValue.ForStruct(structValue);
            }
            case IEnumerable<object?> enumerable:
            {
                var listValue = new ListValue();
                foreach (var item in enumerable)
                {
                    listValue.Values.Add(ToProtobufValue(item));
                }
                return ProtobufValue.ForList(listValue.Values.ToArray());
            }
            default:
            {
                try
                {
                    var json = JsonSerializer.Serialize(value);
                    return JsonElementToValue(JsonDocument.Parse(json).RootElement);
                }
                catch (Exception)
                {
                    return ProtobufValue.ForString(value.ToString() ?? "");
                }
            }
        }
    }

    private static ProtobufValue JsonElementToValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => ProtobufValue.ForStruct(JsonObjectToStruct(element)),
        JsonValueKind.Array => ProtobufValue.ForList(JsonArrayToList(element).Values.ToArray()),
        JsonValueKind.String => ProtobufValue.ForString(element.GetString() ?? ""),
        JsonValueKind.Number => element.TryGetInt64(out var l) ? ProtobufValue.ForNumber(l) : ProtobufValue.ForNumber(element.GetDouble()),
        JsonValueKind.True => ProtobufValue.ForBool(true),
        JsonValueKind.False => ProtobufValue.ForBool(false),
        JsonValueKind.Null => ProtobufValue.ForNull(),
        _ => ProtobufValue.ForString(element.ToString())
    };

    private static Struct JsonObjectToStruct(JsonElement element)
    {
        var structValue = new Struct();
        foreach (var prop in element.EnumerateObject())
        {
            structValue.Fields[prop.Name] = JsonElementToValue(prop.Value);
        }
        return structValue;
    }

    private static ListValue JsonArrayToList(JsonElement element)
    {
        var listValue = new ListValue();
        foreach (var item in element.EnumerateArray())
        {
            listValue.Values.Add(JsonElementToValue(item));
        }
        return listValue;
    }

    /// <summary>The budget table of the Gemini API client (2.5 Pro cannot turn thinking off, so None is its 128-token minimum).</summary>
    internal static int MapThinkingBudget(ReasoningEffort effort, bool pro) => effort switch
    {
        ReasoningEffort.None => pro ? 128 : 0,
        ReasoningEffort.Low => 1024,
        ReasoningEffort.Medium => 8192,
        ReasoningEffort.High => 24576,
        _ => pro ? 32768 : 24576
    };

    private static GenerationConfig.Types.ThinkingConfig.Types.ThinkingLevel MapThinkingLevel(ReasoningEffort? effort) => effort switch
    {
        null or ReasoningEffort.None => GenerationConfig.Types.ThinkingConfig.Types.ThinkingLevel.Unspecified,
        ReasoningEffort.Low => GenerationConfig.Types.ThinkingConfig.Types.ThinkingLevel.Low,
        ReasoningEffort.Medium => GenerationConfig.Types.ThinkingConfig.Types.ThinkingLevel.Medium,
        // High and ExtraHigh both map to Gemini's highest available level.
        _ => GenerationConfig.Types.ThinkingConfig.Types.ThinkingLevel.High
    };

    private static ChatFinishReason? MapFinishReason(Candidate.Types.FinishReason? reason) => reason switch
    {
        Candidate.Types.FinishReason.Stop => ChatFinishReason.Stop,
        Candidate.Types.FinishReason.MaxTokens => ChatFinishReason.Length,
        Candidate.Types.FinishReason.Safety
            or Candidate.Types.FinishReason.Recitation
            or Candidate.Types.FinishReason.Blocklist
            or Candidate.Types.FinishReason.ProhibitedContent
            or Candidate.Types.FinishReason.Spii
            or Candidate.Types.FinishReason.ModelArmor => ChatFinishReason.ContentFilter,
        // A call the model could not form is a failure of the model, not a tool call to run.
        Candidate.Types.FinishReason.MalformedFunctionCall => new ChatFinishReason("malformed_function_call"),
        null or Candidate.Types.FinishReason.Unspecified => null,
        // Any other reason, also one added after this build, is not a normal stop.
        { } other => new ChatFinishReason(other.ToString().ToLowerInvariant())
    };

    private static UsageDetails? MapUsage(GenerateContentResponse.Types.UsageMetadata? usage)
    {
        if (usage == null) return null;

        // Gemini's promptTokenCount includes cachedContentTokenCount. Report only the uncached
        // input as InputTokenCount so the cached part is not billed twice. candidatesTokenCount excludes the
        // thinking tokens, which are billed as output, so the output adds them; the tool prompt counts as input.
        var cachedTokens = Math.Min(usage.CachedContentTokenCount, usage.PromptTokenCount);
        var thoughts = usage.ThoughtsTokenCount;
        return new UsageDetails
        {
            InputTokenCount = Math.Max(0, usage.PromptTokenCount - cachedTokens),
            OutputTokenCount = usage.CandidatesTokenCount + thoughts,
            TotalTokenCount = usage.TotalTokenCount,
            CachedInputTokenCount = cachedTokens,
            ReasoningTokenCount = thoughts > 0 ? thoughts : null
        };
    }

    private static LariException NormalizeError(RpcException ex)
    {
        var message = $"Vertex AI request failed: {ex.Status.Detail}";

        if (ex.Status.StatusCode == Grpc.Core.StatusCode.InvalidArgument && ContextOverflowMessage.Matches(ex.Status.Detail))
        {
            return new LariException(LariErrorCategory.ContextLimitExceeded, message, ex);
        }

        var category = ex.Status.StatusCode switch
        {
            Grpc.Core.StatusCode.Cancelled => LariErrorCategory.Cancelled,
            Grpc.Core.StatusCode.Unauthenticated or Grpc.Core.StatusCode.PermissionDenied => LariErrorCategory.Unauthorized,
            Grpc.Core.StatusCode.InvalidArgument
                or Grpc.Core.StatusCode.NotFound
                or Grpc.Core.StatusCode.Unimplemented
                or Grpc.Core.StatusCode.FailedPrecondition
                or Grpc.Core.StatusCode.OutOfRange => LariErrorCategory.InvalidRequest,
            Grpc.Core.StatusCode.ResourceExhausted => LariErrorCategory.RateLimited,
            Grpc.Core.StatusCode.DeadlineExceeded or Grpc.Core.StatusCode.Unavailable => LariErrorCategory.ModelUnavailable,
            _ => LariErrorCategory.ProviderError
        };

        return new LariException(category, message, ex);
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see cref="Metadata"/> for <see cref="ChatClientMetadata"/> and, when no service key is given, this instance for a type it is assignable to.</remarks>
    public object? GetService(System.Type serviceType, object? serviceKey = null)
        => serviceType == typeof(ChatClientMetadata)
            ? Metadata
            : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>Does nothing: the gRPC clients are not owned or released by this instance.</summary>
    public void Dispose()
    {
    }

    /// <summary>
    /// Lists the Gemini models of the project (Model Service, filter <c>displayName:gemini</c>, up to 100) plus the generally available Gemini ids this package knows,
    /// because the project listing does not include Google's publisher models. gRPC failures are thrown as <see cref="LariException"/>.
    /// </summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var request = new ListModelsRequest
            {
                Parent = $"projects/{_options.ProjectId}/locations/{_options.Location}",
                Filter = "displayName:gemini",
                PageSize = 100
            };

            var models = new List<LariModelInfo>();
            await foreach (var model in _modelClient.ListModelsAsync(
                request,
                CallSettings.FromCancellationToken(cancellationToken)))
            {
                var modelId = ModelName.TryParse(model.Name, out var parsed)
                    ? parsed.ModelId
                    : model.Name.Split('/').Last();
                models.Add(new LariModelInfo(
                    modelId,
                    string.IsNullOrEmpty(model.DisplayName) ? model.Name : model.DisplayName,
                    model.Description,
                    Capabilities: ImageInputOf(modelId)));
            }

            // ListModels on a project lists only the models the project uploaded, never the publisher Gemini models, so the
            // list would be empty for most projects. The GA ids of Google's model-versions page (read 2026-11-25) are added.
            foreach (var id in CurrentModels)
            {
                if (models.All(model => !model.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                {
                    models.Add(new LariModelInfo(
                        id, id, "Generally available Gemini model on Vertex AI.", Capabilities: ImageInputOf(id)));
                }
            }

            return models;
        }
        catch (RpcException ex)
        {
            throw NormalizeError(ex);
        }
    }

    /// <summary>Gemini models Google lists as generally available on Vertex AI with a retirement date of mid 2027 or later.</summary>
    internal static readonly IReadOnlyList<string> CurrentModels =
        ["gemini-3.5-flash-lite", "gemini-3.1-flash-lite", "gemini-3.5-flash", "gemini-3.8-flash", "gemini-4-argon"];

    /// <summary>
    /// The signature of a <c>functionCall</c> part, packed so that the concatenation of several blobs (what the runtime
    /// makes of a streamed answer) can still be read: <c>vertex-call-signature:v1:{index}:{base64};</c>. A blob that
    /// starts with plain base64 (the signature of a thought part) keeps working as before.
    /// </summary>
    internal static class CallSignature
    {
        private const string Prefix = "vertex-call-signature:v1:";

        public static string Pack(int index, string base64) => $"{Prefix}{index}:{base64};";

        public static IReadOnlyList<(int Index, string Value)> Unpack(string? blob)
        {
            var result = new List<(int, string)>();
            if (string.IsNullOrEmpty(blob))
            {
                return result;
            }

            foreach (var segment in blob.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var start = segment.IndexOf(Prefix, StringComparison.Ordinal);
                if (start < 0)
                {
                    continue;
                }

                var body = segment[(start + Prefix.Length)..];
                var colon = body.IndexOf(':');
                if (colon > 0 && int.TryParse(body[..colon], out var index) && IsBase64(body[(colon + 1)..]))
                {
                    result.Add((index, body[(colon + 1)..]));
                }
            }

            return result;
        }

        /// <summary>The thought signature of a blob: the plain base64 value before any call signature segment, or null.</summary>
        public static string? ThoughtSignature(string? blob)
        {
            if (string.IsNullOrEmpty(blob))
            {
                return null;
            }

            var end = blob.IndexOf(Prefix, StringComparison.Ordinal);
            var plain = end < 0 ? blob : blob[..end];
            return plain.Length > 0 && IsBase64(plain) ? plain : null;
        }

        private static bool IsBase64(string value)
        {
            Span<byte> buffer = new byte[value.Length];
            return Convert.TryFromBase64String(value, buffer, out _);
        }
    }
}
