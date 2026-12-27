using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime.Documents;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Models;
using Microsoft.Extensions.AI;
using System.Text.Json;
using ReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort;

namespace Lari.AI.Providers.Amazon.Chat;

/// <summary>Everything a Converse or ConverseStream request needs, shaped once for the model and the operator's options.</summary>
internal sealed class BedrockShapedRequest
{
    public string ModelId { get; init; } = string.Empty;
    public List<SystemContentBlock> System { get; } = [];
    public List<Message> Messages { get; init; } = [];
    public InferenceConfiguration? Inference { get; set; }
    public ToolConfiguration? Tools { get; set; }
    public OutputConfig? Output { get; set; }
    public Document? Additional { get; set; }
    public ServiceTier? ServiceTier { get; set; }
    public PerformanceConfiguration? Performance { get; set; }

    /// <summary>What the adapter changed or refused to send, surfaced on the response as <c>lari.bedrock.*</c> properties.</summary>
    public AdditionalPropertiesDictionary Notes { get; } = new();
}

/// <summary>
/// Turns the provider-neutral chat request into Converse fields: reasoning (adaptive effort or budget), prompt-cache
/// checkpoints, sampling limits that come with thinking, tool choice, messages (alternating roles, images, documents,
/// signed and redacted reasoning) and the service tier. The model rules come from <see cref="BedrockModelRules"/>;
/// an id they do not know is sent without model-specific fields.
/// </summary>
internal sealed class BedrockRequestShaper(BedrockOptions options)
{
    internal const string InterleavedBeta = "interleaved-thinking-2025-05-14";

    public BedrockShapedRequest Shape(IEnumerable<ChatMessage> chatMessages, ChatOptions? chatOptions)
    {
        var modelId = string.IsNullOrWhiteSpace(chatOptions?.ModelId) ? options.ModelId : chatOptions!.ModelId!;
        var profile = BedrockModelRules.For(modelId);
        var materialized = chatMessages as IReadOnlyList<ChatMessage> ?? chatMessages.ToList();
        var shaped = new BedrockShapedRequest { ModelId = modelId, Messages = MapMessages(materialized) };

        foreach (var text in materialized.Where(m => m.Role == ChatRole.System).SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text))
        {
            if (!string.IsNullOrWhiteSpace(text)) shaped.System.Add(new SystemContentBlock { Text = text });
        }

        var thinking = ApplyReasoning(shaped, profile, chatOptions);
        ApplySampling(shaped, profile, chatOptions, thinking.Active);
        var explicitThinking = thinking.Fields.TryGetValue("thinking", out var thinkingField)
            && thinkingField is Dictionary<string, object?> { } thinkingBody && thinkingBody.GetValueOrDefault("type") is "adaptive" or "enabled";
        var hasToolBlocks = materialized.Any(m => m.Contents.Any(c => c is FunctionCallContent or FunctionResultContent));
        ApplyTools(shaped, chatOptions, explicitThinking || profile.ForcedToolChoiceRejected, hasToolBlocks);
        ApplyStructuredOutput(shaped, profile, chatOptions);
        ApplyCaching(shaped, profile, modelId);
        ApplyTierAndLatency(shaped);

        var additional = thinking.Fields;
        if (chatOptions?.TopK is { } topK && !thinking.Active && !profile.SamplingRemoved)
        {
            // Converse has no native topK; models that take it read it from the additional fields.
            additional["top_k"] = topK;
        }

        var beta = BedrockOptionsReader.SplitBeta(options.AnthropicBeta).ToList();
        if (thinking.Interleaved && !beta.Contains(InterleavedBeta, StringComparer.Ordinal)) beta.Add(InterleavedBeta);
        if (beta.Count > 0) additional["anthropic_beta"] = beta;
        if (additional.Count > 0) shaped.Additional = Document.FromObject(additional);

        return shaped;
    }

    // ---- Reasoning -------------------------------------------------------------------------------------------------

    private sealed record ThinkingPlan(Dictionary<string, object?> Fields, bool Active, bool Interleaved);

    private ThinkingPlan ApplyReasoning(BedrockShapedRequest shaped, BedrockModelProfile profile, ChatOptions? chatOptions)
    {
        var fields = new Dictionary<string, object?>();
        var style = options.ReasoningStyle switch
        {
            "Adaptive" => BedrockThinkingStyle.Adaptive,
            "Budget" => BedrockThinkingStyle.Budget,
            "None" => BedrockThinkingStyle.None,
            _ => profile.ThinkingStyle
        };
        var forced = options.ReasoningStyle is "Adaptive" or "Budget";
        var efforts = forced && profile.EffortLevels.Count == 0 && style == BedrockThinkingStyle.Adaptive
            ? new HashSet<string>(["low", "medium", "high", "xhigh", "max"], StringComparer.Ordinal)
            : profile.EffortLevels;
        var thinkingByDefault = profile.ThinkingByDefault && style != BedrockThinkingStyle.None;
        var adaptive = style is BedrockThinkingStyle.Adaptive or BedrockThinkingStyle.BudgetOrAdaptive;
        var reasoning = chatOptions?.Reasoning;

        if (profile.NovaReasoning && options.ReasoningStyle != "None")
        {
            return ApplyNovaReasoning(shaped, fields, reasoning);
        }

        if (style == BedrockThinkingStyle.None)
        {
            return new ThinkingPlan(fields, false, false);
        }

        if (reasoning?.Effort == ReasoningEffort.None)
        {
            if (!adaptive)
            {
                // Budget models think only when asked to.
                return new ThinkingPlan(fields, false, false);
            }

            var off = forced ? BedrockThinkingOff.Disabled : profile.ThinkingOff;
            switch (off)
            {
                case BedrockThinkingOff.Disabled:
                    fields["thinking"] = new Dictionary<string, object?> { ["type"] = "disabled" };
                    return new ThinkingPlan(fields, false, false);
                case BedrockThinkingOff.BetweenTools:
                    fields["thinking"] = new Dictionary<string, object?> { ["type"] = "between_tools" };
                    return new ThinkingPlan(fields, false, false);
                default:
                    shaped.Notes["lari.bedrock.thinking_disabled_unsupported"] = true;
                    return new ThinkingPlan(fields, thinkingByDefault, false);
            }
        }

        if (reasoning is not null && (reasoning.Effort is not null || reasoning.Output is not null))
        {
            if (adaptive)
            {
                var thinking = new Dictionary<string, object?> { ["type"] = "adaptive" };
                if (reasoning.Output is { } output)
                {
                    thinking["display"] = output == ReasoningOutput.None ? "omitted" : "summarized";
                }

                fields["thinking"] = thinking;
                if (reasoning.Effort is { } effort)
                {
                    SetEffort(shaped, efforts, MapEffort(effort), clampUp: effort == ReasoningEffort.ExtraHigh);
                }

                return new ThinkingPlan(fields, true, false);
            }

            // Budget style: a token budget below max_tokens (no budget_tokens is a 400).
            var budget = MapBudget(reasoning.Effort ?? ReasoningEffort.Medium);
            var maxTokens = chatOptions?.MaxOutputTokens;
            if (maxTokens is null)
            {
                maxTokens = budget + 4096;
                shaped.Notes["lari.bedrock.max_tokens_raised"] = maxTokens.Value;
            }
            else if (budget >= maxTokens)
            {
                var lowered = maxTokens.Value - 1;
                if (lowered < 1024)
                {
                    shaped.Notes["lari.bedrock.thinking_skipped"] = "max_tokens must exceed the 1024-token minimum thinking budget";
                    return new ThinkingPlan(fields, false, false);
                }

                shaped.Notes["lari.bedrock.thinking_budget_adjusted"] = $"{budget}->{lowered}";
                budget = lowered;
            }

            shaped.Inference ??= new InferenceConfiguration();
            shaped.Inference.MaxTokens = maxTokens;
            fields["thinking"] = new Dictionary<string, object?> { ["type"] = "enabled", ["budget_tokens"] = budget };
            return new ThinkingPlan(fields, true, options.InterleavedThinking);
        }

        if (reasoning is null && !string.IsNullOrEmpty(options.DefaultEffort) && efforts.Contains(options.DefaultEffort))
        {
            shaped.Output ??= new OutputConfig();
            shaped.Output.Effort = options.DefaultEffort;
        }

        return new ThinkingPlan(fields, thinkingByDefault, false);
    }

    /// <summary>
    /// Nova 2 reasoning: <c>reasoningConfig {type: enabled, maxReasoningEffort: low|medium|high}</c> in the additional fields
    /// (https://docs.aws.amazon.com/nova/latest/nova2-userguide/using-converse-api.html). Off by default, so no field is sent
    /// without a request. High effort rejects temperature, top_p and top_k, so they are dropped then (reported as active).
    /// </summary>
    private static ThinkingPlan ApplyNovaReasoning(BedrockShapedRequest shaped, Dictionary<string, object?> fields, ReasoningOptions? reasoning)
    {
        if (reasoning is null || reasoning.Effort == ReasoningEffort.None || (reasoning.Effort is null && reasoning.Output is null))
        {
            return new ThinkingPlan(fields, false, false);
        }

        var effort = reasoning.Effort switch
        {
            ReasoningEffort.Low => "low",
            ReasoningEffort.High => "high",
            ReasoningEffort.ExtraHigh => "high",
            _ => "medium"
        };
        if (reasoning.Effort == ReasoningEffort.ExtraHigh)
        {
            shaped.Notes["lari.bedrock.effort_adjusted"] = "xhigh->high";
        }

        fields["reasoningConfig"] = new Dictionary<string, object?> { ["type"] = "enabled", ["maxReasoningEffort"] = effort };
        return new ThinkingPlan(fields, effort == "high", false);
    }

    private static void SetEffort(BedrockShapedRequest shaped, IReadOnlySet<string> accepted, string wanted, bool clampUp)
    {
        var level = wanted;
        if (accepted.Count > 0 && !accepted.Contains(wanted))
        {
            string[] order = ["low", "medium", "high", "xhigh", "max"];
            var index = Array.IndexOf(order, wanted);
            // The top of the scale falls back to max (Opus 4.6 and Sonnet 4.6 have no xhigh); anything else steps down.
            var candidates = clampUp ? order.Skip(index + 1).Concat(order.Take(index).Reverse()) : order.Take(index).Reverse().Concat(order.Skip(index + 1));
            level = candidates.FirstOrDefault(accepted.Contains) ?? wanted;
            shaped.Notes["lari.bedrock.effort_adjusted"] = $"{wanted}->{level}";
        }

        shaped.Output ??= new OutputConfig();
        shaped.Output.Effort = level;
    }

    private static string MapEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => "high"
    };

    internal static int MapBudget(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => 1024,
        ReasoningEffort.Medium => 4096,
        ReasoningEffort.High => 16384,
        ReasoningEffort.ExtraHigh => 32768,
        _ => 4096
    };

    // ---- Sampling, tools, structured output ---------------------------------------------------------------------------

    private static void ApplySampling(BedrockShapedRequest shaped, BedrockModelProfile profile, ChatOptions? chatOptions, bool thinkingActive)
    {
        if (chatOptions is null)
        {
            return;
        }

        var config = shaped.Inference ?? new InferenceConfiguration();
        if (chatOptions.MaxOutputTokens is { } maxTokens && config.MaxTokens is null) config.MaxTokens = maxTokens;
        if (chatOptions.StopSequences is { Count: > 0 } stopSequences) config.StopSequences = stopSequences.ToList();

        if (profile.SamplingRemoved)
        {
            if (chatOptions.Temperature is not null || chatOptions.TopP is not null || chatOptions.TopK is not null)
            {
                shaped.Notes["lari.bedrock.sampling_dropped"] = "this model no longer accepts temperature, top_p or top_k";
            }
        }
        else if (thinkingActive)
        {
            if (chatOptions.Temperature is not null || chatOptions.TopP is not null || chatOptions.TopK is not null)
            {
                shaped.Notes["lari.bedrock.sampling_dropped"] = "thinking does not accept temperature, top_p or top_k";
            }
        }
        else
        {
            if (chatOptions.Temperature is { } temperature) config.Temperature = temperature;
            if (chatOptions.TopP is { } topP)
            {
                if (profile.SingleSamplingParameter && chatOptions.Temperature is not null)
                {
                    shaped.Notes["lari.bedrock.top_p_dropped"] = "this model accepts temperature or top_p, not both";
                }
                else
                {
                    config.TopP = topP;
                }
            }
        }

        shaped.Inference = config.MaxTokens is null && config.Temperature is null && config.TopP is null && config.StopSequences is null
            ? null
            : config;
    }

    private void ApplyTools(BedrockShapedRequest shaped, ChatOptions? chatOptions, bool forcedChoiceRejected, bool hasToolBlocks)
    {
        var tools = BedrockChatClient.BuildToolConfig(chatOptions, hasToolBlocks);
        if (tools is null)
        {
            return;
        }

        if (tools.ToolChoice is not null && forcedChoiceRejected)
        {
            if (options.ForcedToolChoicePolicy == "Fail")
            {
                var error = new LariException(LariErrorCategory.InvalidRequest,
                    "This model rejects a forced tool call (Claude does while thinking is requested, and Fable, Mythos, Opus 5.5 and Sonnet 5.5 always); use automatic tool choice, turn reasoning off, or set the ForcedToolChoicePolicy module parameter to Auto.");
                error.Data["bedrock.error_code"] = "forced_tool_choice_with_thinking";
                throw error;
            }

            tools.ToolChoice = null;
            shaped.Notes["lari.bedrock.tool_choice_downgraded"] = "required->auto";
        }

        if (chatOptions?.AllowMultipleToolCalls == false)
        {
            // Converse has no counterpart of disable_parallel_tool_use.
            shaped.Notes["lari.bedrock.parallel_tool_calls_not_restrictable"] = true;
        }

        shaped.Tools = tools;
    }

    private static void ApplyStructuredOutput(BedrockShapedRequest shaped, BedrockModelProfile profile, ChatOptions? chatOptions)
    {
        if (!profile.SupportsStructuredOutput && StructuredOutputErrors.TryGetRequest(chatOptions, out var wanted))
        {
            // No service-level structured output (Nova): degrade to an instruction that carries the schema and send no
            // textFormat. Not guaranteed by the service; the agent runtime validates the final answer against the schema.
            var instruction = "Reply with a single JSON value and nothing else (no code fence, no commentary)"
                + (wanted.Schema is { } schema
                    ? " that follows this JSON Schema"
                        + (string.IsNullOrWhiteSpace(wanted.SchemaName) ? string.Empty : $" named \"{wanted.SchemaName}\"")
                        + ":\n" + schema.GetRawText()
                    : ".");
            shaped.System.Add(new SystemContentBlock { Text = instruction });
            shaped.Notes["lari.bedrock.structured_output_degraded"] = "prompt-based JSON instruction; the service does not enforce the schema for this model";
            return;
        }

        if (BedrockChatClient.BuildOutputConfig(chatOptions) is not { } structured)
        {
            return;
        }

        shaped.Output ??= new OutputConfig();
        shaped.Output.TextFormat = structured.TextFormat;
    }

    // ---- Prompt caching ------------------------------------------------------------------------------------------------

    private void ApplyCaching(BedrockShapedRequest shaped, BedrockModelProfile profile, string modelId)
    {
        if (!options.PromptCaching)
        {
            return;
        }

        var opaque = BedrockModelRules.IsOpaqueArn(modelId);
        if (!profile.SupportsCaching && !opaque)
        {
            shaped.Notes["lari.bedrock.cache_unsupported"] = modelId;
            return;
        }

        var oneHour = options.CacheTtl == "1h";
        if (oneHour && !profile.SupportsCacheTtl1h && !opaque)
        {
            oneHour = false;
            shaped.Notes["lari.bedrock.cache_ttl_downgraded"] = "1h->5m";
        }

        CachePointBlock Point() => oneHour
            ? new CachePointBlock { Type = CachePointType.Default, Ttl = CacheTTL.ONE_HOUR }
            : new CachePointBlock { Type = CachePointType.Default };

        if (shaped.System.Count > 0) shaped.System.Add(new SystemContentBlock { CachePoint = Point() });
        if (options.CacheTools && shaped.Tools is { Tools.Count: > 0 } && (profile.SupportsCachePointInTools || opaque))
        {
            shaped.Tools.Tools.Add(new Tool { CachePoint = Point() });
        }

        if (options.CacheConversation && shaped.Messages.Count > 0 && shaped.Messages[^1].Content.Count > 0)
        {
            shaped.Messages[^1].Content.Add(new ContentBlock { CachePoint = Point() });
        }

        if (profile.MinimumCacheableTokens is { } minimum)
        {
            // An estimate (characters / 3, no tokenizer): flag a prompt that is clearly under the model's minimum.
            long characters = shaped.System.Sum(block => (long)(block.Text?.Length ?? 0));
            foreach (var message in shaped.Messages)
            {
                foreach (var block in message.Content)
                {
                    characters += (block.Text?.Length ?? 0) + (block.ToolResult?.Content?.Sum(c => c.Text?.Length ?? 0) ?? 0);
                }
            }

            if (characters / 3 < minimum / 2)
            {
                shaped.Notes["lari.bedrock.cache_below_minimum"] = minimum;
            }
        }
    }

    private void ApplyTierAndLatency(BedrockShapedRequest shaped)
    {
        if (!string.IsNullOrEmpty(options.ServiceTier))
        {
            shaped.ServiceTier = new ServiceTier { Type = new ServiceTierType(options.ServiceTier) };
        }

        if (!string.IsNullOrEmpty(options.Latency))
        {
            shaped.Performance = new PerformanceConfiguration { Latency = new PerformanceConfigLatency(options.Latency) };
        }
    }

    // ---- Messages ------------------------------------------------------------------------------------------------------

    private static List<Message> MapMessages(IReadOnlyList<ChatMessage> chatMessages)
    {
        var messages = new List<Message>();
        var documentCounter = 0;
        foreach (var message in chatMessages.Where(m => m.Role != ChatRole.System))
        {
            var role = message.Role == ChatRole.User || message.Role == ChatRole.Tool ? ConversationRole.User : ConversationRole.Assistant;
            var reasoning = new List<ContentBlock>();
            var toolResults = new List<ContentBlock>();
            var blocks = new List<ContentBlock>();
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
                        blocks.Add(new ContentBlock { Text = text.Text });
                        break;
                    case TextReasoningContent reasoningContent when role == ConversationRole.Assistant:
                        reasoning.AddRange(MapReasoning(reasoningContent));
                        break;
                    case FunctionCallContent call when role == ConversationRole.Assistant:
                        blocks.Add(new ContentBlock
                        {
                            ToolUse = new ToolUseBlock
                            {
                                ToolUseId = call.CallId ?? Guid.NewGuid().ToString("N"),
                                Name = call.Name,
                                Input = Document.FromObject(ToPlain(call.Arguments ?? new Dictionary<string, object?>()))
                            }
                        });
                        break;
                    case FunctionResultContent result:
                        toolResults.Add(MapToolResult(result));
                        break;
                    case DataContent data when role == ConversationRole.User:
                        blocks.Add(MapData(data, ref documentCounter));
                        break;
                    case UriContent uri when role == ConversationRole.User:
                        blocks.Add(MapUri(uri, ref documentCounter));
                        break;
                }
            }

            // Thinking blocks come first in an assistant turn; tool results come first in a user turn.
            var content2 = new List<ContentBlock>(reasoning.Count + toolResults.Count + blocks.Count);
            content2.AddRange(reasoning);
            content2.AddRange(toolResults);
            content2.AddRange(blocks);
            if (content2.Count == 0)
            {
                continue;
            }

            if (messages.Count > 0 && messages[^1].Role == role)
            {
                // Converse requires alternating roles: consecutive turns (a user message followed by tool results, parallel
                // tool results sent one by one) become one turn, tool results first.
                var previous = messages[^1];
                var merged = new List<ContentBlock>();
                merged.AddRange(previous.Content.Where(b => b.ToolResult is not null));
                merged.AddRange(content2.Where(b => b.ToolResult is not null));
                merged.AddRange(previous.Content.Where(b => b.ToolResult is null && b.ReasoningContent is not null));
                merged.AddRange(content2.Where(b => b.ToolResult is null && b.ReasoningContent is not null));
                merged.AddRange(previous.Content.Where(b => b.ToolResult is null && b.ReasoningContent is null));
                merged.AddRange(content2.Where(b => b.ToolResult is null && b.ReasoningContent is null));
                previous.Content = merged;
            }
            else
            {
                messages.Add(new Message { Role = role, Content = content2 });
            }
        }

        return messages;
    }

    private static IEnumerable<ContentBlock> MapReasoning(TextReasoningContent content)
    {
        var framed = BedrockReasoningEnvelope.Unpack(content.ProtectedData);
        if (framed.Count > 0)
        {
            foreach (var block in framed)
            {
                yield return block.Redacted is { } redacted
                    ? new ContentBlock { ReasoningContent = new ReasoningContentBlock { RedactedContent = new MemoryStream(redacted) } }
                    : new ContentBlock
                    {
                        ReasoningContent = new ReasoningContentBlock
                        {
                            ReasoningText = new ReasoningTextBlock { Text = block.Text ?? string.Empty, Signature = block.Signature }
                        }
                    };
            }

            yield break;
        }

        // A raw signature stored by an earlier version of this adapter. Reasoning without a signature (a partial stream), and
        // the protected data of the Anthropic and OpenRouter adapters (recognisable by their format), cannot be validated by
        // Bedrock and are dropped. A Vertex thought signature is plain base64 like a Bedrock signature and cannot be told apart.
        if (!string.IsNullOrEmpty(content.ProtectedData)
            && !content.ProtectedData.StartsWith("anthropic-thinking:", StringComparison.Ordinal)
            && !content.ProtectedData.StartsWith('[') && !content.ProtectedData.StartsWith('{'))
        {
            yield return new ContentBlock
            {
                ReasoningContent = new ReasoningContentBlock
                {
                    ReasoningText = new ReasoningTextBlock { Text = content.Text ?? string.Empty, Signature = content.ProtectedData }
                }
            };
        }
    }

    private static ContentBlock MapToolResult(FunctionResultContent result)
    {
        var contents = new List<ToolResultContentBlock>();
        if (result.Exception is not null)
        {
            contents.Add(new ToolResultContentBlock { Text = "Error: " + (string.IsNullOrWhiteSpace(result.Exception.Message) ? "the tool failed." : result.Exception.Message) });
        }
        else
        {
            contents.Add(ToResultBlock(result.Result));
        }

        return new ContentBlock
        {
            ToolResult = new ToolResultBlock
            {
                ToolUseId = result.CallId,
                Content = contents,
                Status = result.Exception is null ? ToolResultStatus.Success : ToolResultStatus.Error
            }
        };
    }

    /// <summary>A JSON object goes as <c>json</c>; text and every other shape (array, number, empty) as <c>text</c>, because Converse takes only an object there.</summary>
    internal static ToolResultContentBlock ToResultBlock(object? result)
    {
        switch (result)
        {
            case null:
                return new ToolResultContentBlock { Json = Document.FromObject(new Dictionary<string, object?>()) };
            case string text:
                return new ToolResultContentBlock { Text = string.IsNullOrWhiteSpace(text) ? "(empty)" : text };
            case JsonElement element:
                return FromElement(element);
            default:
                return FromElement(JsonSerializer.SerializeToElement(result));
        }
    }

    private static ToolResultContentBlock FromElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            return new ToolResultContentBlock { Json = Document.FromObject(BedrockChatClient.ConvertJsonElement(element)) };
        }

        var raw = element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText();
        return new ToolResultContentBlock { Text = string.IsNullOrWhiteSpace(raw) ? "(empty)" : raw };
    }

    private static object? ToPlain(object? value) => value switch
    {
        JsonElement element => BedrockChatClient.ConvertJsonElement(element),
        IDictionary<string, object?> dictionary => dictionary.ToDictionary(pair => pair.Key, pair => ToPlain(pair.Value)),
        IReadOnlyDictionary<string, object?> readOnly => readOnly.ToDictionary(pair => pair.Key, pair => ToPlain(pair.Value)),
        string => value,
        System.Collections.IEnumerable sequence when value is not null => sequence.Cast<object?>().Select(ToPlain).ToList(),
        _ => value
    };

    private static ContentBlock MapData(DataContent data, ref int documentCounter)
    {
        var mediaType = data.MediaType?.ToLowerInvariant() ?? string.Empty;
        if (ImageFormatOf(mediaType) is { } image)
        {
            return new ContentBlock { Image = new ImageBlock { Format = image, Source = new ImageSource { Bytes = new MemoryStream(data.Data.ToArray()) } } };
        }

        if (DocumentFormatOf(mediaType) is { } document)
        {
            documentCounter++;
            return new ContentBlock
            {
                Document = new DocumentBlock
                {
                    Format = document,
                    Name = DocumentName(data.Name, documentCounter),
                    Source = new DocumentSource { Bytes = new MemoryStream(data.Data.ToArray()) }
                }
            };
        }

        throw new NotSupportedException($"Amazon Bedrock Converse does not support the attached media type '{data.MediaType}'.");
    }

    private static ContentBlock MapUri(UriContent uri, ref int documentCounter)
    {
        var mediaType = uri.MediaType?.ToLowerInvariant() ?? string.Empty;
        if (!uri.Uri.Scheme.Equals("s3", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("Amazon Bedrock Converse reads images and documents from bytes or an s3:// URI, not from an http(s) URL; attach the bytes instead.");
        }

        var location = new S3Location { Uri = uri.Uri.ToString() };
        if (ImageFormatOf(mediaType) is { } image)
        {
            return new ContentBlock { Image = new ImageBlock { Format = image, Source = new ImageSource { S3Location = location } } };
        }

        if (DocumentFormatOf(mediaType) is { } document)
        {
            documentCounter++;
            return new ContentBlock
            {
                Document = new DocumentBlock
                {
                    Format = document,
                    Name = DocumentName(null, documentCounter),
                    Source = new DocumentSource { S3Location = location }
                }
            };
        }

        throw new NotSupportedException($"Amazon Bedrock Converse does not support the attached media type '{uri.MediaType}'.");
    }

    private static ImageFormat? ImageFormatOf(string mediaType) => mediaType switch
    {
        "image/png" => ImageFormat.Png,
        "image/jpeg" or "image/jpg" => ImageFormat.Jpeg,
        "image/gif" => ImageFormat.Gif,
        "image/webp" => ImageFormat.Webp,
        _ => null
    };

    private static DocumentFormat? DocumentFormatOf(string mediaType) => mediaType switch
    {
        "application/pdf" => DocumentFormat.Pdf,
        "text/csv" => DocumentFormat.Csv,
        "text/plain" => DocumentFormat.Txt,
        "text/markdown" => DocumentFormat.Md,
        "text/html" => DocumentFormat.Html,
        "application/msword" => DocumentFormat.Doc,
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => DocumentFormat.Docx,
        "application/vnd.ms-excel" => DocumentFormat.Xls,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => DocumentFormat.Xlsx,
        _ => null
    };

    /// <summary>Converse accepts letters, digits, single spaces, hyphens, parentheses and square brackets in a document name, and the name is read by the model, so it is kept free of the file extension.</summary>
    internal static string DocumentName(string? name, int ordinal)
    {
        var stem = string.IsNullOrWhiteSpace(name) ? string.Empty : Path.GetFileNameWithoutExtension(name);
        var cleaned = new string(stem.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '(' or ')' or '[' or ']' ? c : ' ').ToArray());
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, " {2,}", " ").Trim();
        return cleaned.Length == 0 ? $"document {ordinal}" : $"{cleaned} {ordinal}";
    }
}
