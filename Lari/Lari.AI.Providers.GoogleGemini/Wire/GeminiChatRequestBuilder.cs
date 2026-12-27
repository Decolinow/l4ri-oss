using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Media;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.GoogleGemini.Wire;

/// <summary>A <c>generateContent</c> request ready to send.</summary>
internal sealed record GeminiChatRequest(string Model, byte[] Body, AdditionalPropertiesDictionary Notes);

/// <summary>
/// Builds the body of <c>models/{model}:generateContent</c> and <c>:streamGenerateContent</c> from MEAI messages and options.
/// Everything the service documents for these calls lives here (and in <see cref="GeminiChatResponseReader"/>), so a live
/// check that finds a different spelling is a one-file change.
/// </summary>
internal static class GeminiChatRequestBuilder
{
    /// <summary>Prefix of the call ids this adapter makes up when the service sends no id. Such an id is never echoed back.</summary>
    public const string GeneratedCallIdPrefix = "gemini-call-";

    public static GeminiChatRequest Build(
        GeminiOptions settings, IEnumerable<ChatMessage> chatMessages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);
        var model = ResolveModel(options?.ModelId, settings.ChatModel);
        var notes = new AdditionalPropertiesDictionary();
        var messages = chatMessages.ToList();

        var body = new Dictionary<string, object?>();
        var system = messages
            .Where(message => message.Role == ChatRole.System)
            .SelectMany(message => message.Contents.OfType<TextContent>())
            .Select(text => text.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => (object)new Dictionary<string, object?> { ["text"] = text })
            .ToList();
        if (system.Count > 0)
        {
            body["systemInstruction"] = new Dictionary<string, object?> { ["parts"] = system };
        }

        body["contents"] = BuildContents(messages, model);

        var generation = BuildGenerationConfig(options, model, notes, DefaultEffort(settings.ChatThinkingLevel));
        if (generation.Count > 0)
        {
            body["generationConfig"] = generation;
        }

        var tools = BuildTools(options);
        if (tools.Count > 0)
        {
            body["tools"] = new[] { new Dictionary<string, object?> { ["functionDeclarations"] = tools } };
            if (BuildToolConfig(options?.ToolMode) is { } toolConfig)
            {
                body["toolConfig"] = toolConfig;
            }
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        if (bytes.Length > settings.MaxRequestBytes)
        {
            throw new LariException(
                LariErrorCategory.ContextLimitExceeded,
                $"The Gemini request is {bytes.Length} bytes, above the configured cap of {settings.MaxRequestBytes} bytes.");
        }

        return new GeminiChatRequest(model, bytes, notes);
    }

    /// <summary>The model id to call: the per-request id, else the module default. A <c>models/</c> prefix is accepted.</summary>
    public static string ResolveModel(string? requested, string fallback)
    {
        var model = string.IsNullOrWhiteSpace(requested) ? fallback : requested.Trim();
        if (model.StartsWith("models/", StringComparison.Ordinal))
        {
            model = model["models/".Length..];
        }

        return GeminiRules.IsModelId(model)
            ? model
            : throw new LariException(LariErrorCategory.InvalidRequest, "The Gemini model id must be letters, digits, dot, underscore and hyphen.");
    }

    private static List<object> BuildContents(List<ChatMessage> messages, string model)
    {
        var contents = new List<(string Role, List<object> Parts)>();
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var call in messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>())
        {
            if (!string.IsNullOrEmpty(call.CallId))
            {
                callNames[call.CallId] = call.Name;
            }
        }

        var requiresSignature = RequiresFunctionCallSignature(model);
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                continue;
            }

            var role = message.Role == ChatRole.Assistant ? "model" : "user";
            var parts = message.Role == ChatRole.Assistant
                ? AssistantParts(message, requiresSignature)
                : UserParts(message, callNames);
            if (parts.Count == 0)
            {
                continue;
            }

            // Consecutive turns of one role are one turn: the answers to parallel calls must share a single user turn.
            if (contents.Count > 0 && contents[^1].Role == role)
            {
                contents[^1].Parts.AddRange(parts);
            }
            else
            {
                contents.Add((role, parts));
            }
        }

        return contents.Select(turn => (object)new Dictionary<string, object?> { ["role"] = turn.Role, ["parts"] = turn.Parts }).ToList();
    }

    /// <summary>Gemini 3 and later reject a first <c>functionCall</c> of a step that has no signature; 2.x does not require it.</summary>
    private static bool RequiresFunctionCallSignature(string model)
        => !model.StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase)
            && !model.StartsWith("gemma", StringComparison.OrdinalIgnoreCase)
            && (model.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase) || model.StartsWith("gemini-4", StringComparison.OrdinalIgnoreCase));

    private static List<object> AssistantParts(ChatMessage message, bool requiresSignature)
    {
        var signatures = message.Contents
            .OfType<TextReasoningContent>()
            .SelectMany(reasoning => GeminiSignatureEnvelope.Unpack(reasoning.ProtectedData))
            .ToList();
        var textSignature = signatures.LastOrDefault(signature => signature.Kind == GeminiSignature.Text)?.Signature;
        var lastTextIndex = message.Contents.ToList().FindLastIndex(content => content is TextContent { Text.Length: > 0 });

        var parts = new List<object>();
        var callIndex = 0;
        for (var index = 0; index < message.Contents.Count; index++)
        {
            switch (message.Contents[index])
            {
                case TextContent { Text.Length: > 0 } text:
                {
                    var part = new Dictionary<string, object?> { ["text"] = text.Text };
                    if (index == lastTextIndex && textSignature is not null)
                    {
                        part["thoughtSignature"] = textSignature;
                        textSignature = null;
                    }

                    parts.Add(part);
                    break;
                }
                case FunctionCallContent call:
                {
                    var functionCall = new Dictionary<string, object?>
                    {
                        ["name"] = call.Name,
                        ["args"] = (object?)call.Arguments ?? new Dictionary<string, object?>()
                    };
                    if (!string.IsNullOrEmpty(call.CallId) && !call.CallId.StartsWith(GeneratedCallIdPrefix, StringComparison.Ordinal))
                    {
                        functionCall["id"] = call.CallId;
                    }

                    var part = new Dictionary<string, object?> { ["functionCall"] = functionCall };
                    var signature = signatures.FirstOrDefault(s => s.Kind == GeminiSignature.FunctionCall && s.Index == callIndex)?.Signature;
                    if (signature is null && callIndex == 0 && requiresSignature)
                    {
                        // History that was not produced by the model (another provider, an edited turn) has no signature.
                        signature = GeminiSignatureEnvelope.SkipValidator;
                    }

                    if (signature is not null)
                    {
                        part["thoughtSignature"] = signature;
                    }

                    parts.Add(part);
                    callIndex++;
                    break;
                }
            }
        }

        if (textSignature is not null)
        {
            // The service signs an empty trailing text part when the model thought but produced no text.
            parts.Add(new Dictionary<string, object?> { ["text"] = string.Empty, ["thoughtSignature"] = textSignature });
        }

        return parts;
    }

    private static List<object> UserParts(ChatMessage message, Dictionary<string, string> callNames)
    {
        var parts = new List<object>();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent { Text.Length: > 0 } text:
                    parts.Add(new Dictionary<string, object?> { ["text"] = text.Text });
                    break;
                case DataContent data when !string.IsNullOrWhiteSpace(data.MediaType):
                    parts.Add(new Dictionary<string, object?>
                    {
                        ["inlineData"] = new Dictionary<string, object?>
                        {
                            ["mimeType"] = data.MediaType,
                            ["data"] = Convert.ToBase64String(data.Data.Span)
                        }
                    });
                    break;
                case UriContent uri when !string.IsNullOrWhiteSpace(uri.MediaType) && uri.Uri.Scheme is "https" or "http":
                    parts.Add(new Dictionary<string, object?>
                    {
                        ["fileData"] = new Dictionary<string, object?> { ["mimeType"] = uri.MediaType, ["fileUri"] = uri.Uri.ToString() }
                    });
                    break;
                case FunctionResultContent result:
                {
                    var response = new Dictionary<string, object?>
                    {
                        ["name"] = result.CallId is { Length: > 0 } id && callNames.TryGetValue(id, out var name) ? name : result.CallId ?? "unknown",
                        ["response"] = ResultObject(result)
                    };
                    if (!string.IsNullOrEmpty(result.CallId) && !result.CallId.StartsWith(GeneratedCallIdPrefix, StringComparison.Ordinal))
                    {
                        response["id"] = result.CallId;
                    }

                    parts.Add(new Dictionary<string, object?> { ["functionResponse"] = response });
                    break;
                }
            }
        }

        return parts;
    }

    private static object ResultObject(FunctionResultContent result)
    {
        if (result.Exception is not null)
        {
            return new Dictionary<string, object?> { ["error"] = result.Exception.Message };
        }

        return result.Result switch
        {
            null => new Dictionary<string, object?>(),
            JsonElement { ValueKind: JsonValueKind.Object } element => element,
            IDictionary<string, object?> dictionary => dictionary,
            var other => new Dictionary<string, object?> { ["result"] = other }
        };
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

    private static Dictionary<string, object?> BuildGenerationConfig(
        ChatOptions? options, string model, AdditionalPropertiesDictionary notes, ReasoningEffort? defaultEffort = null)
    {
        var config = new Dictionary<string, object?>();
        if (options is null)
        {
            if (defaultEffort is { } onlyEffort
                && BuildThinking(new ReasoningOptions { Effort = onlyEffort }, model, notes) is { } onlyThinking)
            {
                config["thinkingConfig"] = onlyThinking;
            }

            return config;
        }

        // Gemini 3.6 Flash and later ignore temperature, topP and topK; they are still sent, the service decides.
        if (options.Temperature is { } temperature) config["temperature"] = temperature;
        if (options.TopP is { } topP) config["topP"] = topP;
        if (options.TopK is { } topK) config["topK"] = topK;
        if (options.MaxOutputTokens is { } maxTokens) config["maxOutputTokens"] = maxTokens;
        if (options.StopSequences is { Count: > 0 } stop) config["stopSequences"] = stop;
        if (options.Seed is { } seed) config["seed"] = seed;
        if (options.PresencePenalty is { } presence) config["presencePenalty"] = presence;
        if (options.FrequencyPenalty is { } frequency) config["frequencyPenalty"] = frequency;

        if (StructuredOutputErrors.TryGetRequest(options, out var structured))
        {
            // The standard JSON Schema field; the service enforces it, so the strict flag has no counterpart.
            config["responseMimeType"] = "application/json";
            if (structured.Schema is { } schema)
            {
                // The service drops the string bounds; the caller still validates the answer against its full schema.
                config["responseJsonSchema"] = ProviderSafeSchema.Sanitize(schema, ProviderSchemaDialect.Gemini);
            }
        }

        var reasoning = options.Reasoning?.Effort is null && defaultEffort is { } fallbackEffort
            ? new ReasoningOptions { Effort = fallbackEffort, Output = options.Reasoning?.Output }
            : options.Reasoning;
        if (BuildThinking(reasoning, model, notes) is { } thinking)
        {
            config["thinkingConfig"] = thinking;
        }

        return config;
    }

    /// <summary>
    /// Maps the agent's reasoning settings. Gemini 2.5 takes a token budget, Gemini 3 and later a level; a level the model
    /// does not offer is replaced by the nearest one and the change is noted as <c>lari.gemini.thinking_adjusted</c>.
    /// Nothing is sent when the caller sets no reasoning. These tables come from Google's thinking guide of
    /// 2026-11-25 and are unverified against live calls.
    /// </summary>
    internal static Dictionary<string, object?>? BuildThinking(ReasoningOptions? reasoning, string model, AdditionalPropertiesDictionary notes)
    {
        if (reasoning is null || (reasoning.Effort is null && reasoning.Output is null))
        {
            return null;
        }

        var thinking = new Dictionary<string, object?>();
        if (reasoning.Output is ReasoningOutput.Summary or ReasoningOutput.Full)
        {
            thinking["includeThoughts"] = true;
        }

        if (reasoning.Effort is not { } effort)
        {
            return thinking.Count > 0 ? thinking : null;
        }

        var id = model.ToLowerInvariant();
        if (id.StartsWith("gemini-2.5", StringComparison.Ordinal))
        {
            var pro = id.Contains("pro", StringComparison.Ordinal);
            thinking["thinkingBudget"] = effort switch
            {
                ReasoningEffort.None => pro ? 128 : 0,
                ReasoningEffort.Low => 1024,
                ReasoningEffort.Medium => 8192,
                ReasoningEffort.High => 24576,
                _ => pro ? 32768 : 24576
            };
            if (effort == ReasoningEffort.None && pro)
            {
                notes["lari.gemini.thinking_adjusted"] = "none->budget 128 (the model cannot turn thinking off)";
            }

            return thinking;
        }

        if (id.StartsWith("gemini-3", StringComparison.Ordinal) || id.StartsWith("gemini-4", StringComparison.Ordinal))
        {
            var wanted = effort switch
            {
                ReasoningEffort.None => "minimal",
                ReasoningEffort.Low => "low",
                ReasoningEffort.Medium => "medium",
                ReasoningEffort.High => "high",
                _ => "xhigh"
            };
            var level = ClampLevel(wanted, id);
            if (level != wanted)
            {
                notes["lari.gemini.thinking_adjusted"] = $"{wanted}->{level}";
            }

            thinking["thinkingLevel"] = level.ToUpperInvariant();
            return thinking;
        }

        notes["lari.gemini.thinking_adjusted"] = "model family unknown: no thinking level or budget sent";
        return thinking.Count > 0 ? thinking : null;
    }

    private static string ClampLevel(string wanted, string model)
    {
        var minimal = model.StartsWith("gemini-3.1-flash-lite", StringComparison.Ordinal)
            || model.StartsWith("gemini-3.5-flash-lite", StringComparison.Ordinal)
            || model.StartsWith("gemini-3.6-flash", StringComparison.Ordinal)
            || model.StartsWith("gemini-3-flash", StringComparison.Ordinal);
        var xhigh = model.StartsWith("gemini-4-neon", StringComparison.Ordinal) || model.StartsWith("gemini-4-hydrogen", StringComparison.Ordinal);
        var medium = !model.StartsWith("gemini-3-pro", StringComparison.Ordinal);
        return wanted switch
        {
            "minimal" => minimal ? "minimal" : "low",
            "medium" => medium ? "medium" : "high",
            "xhigh" => xhigh ? "xhigh" : "high",
            _ => wanted
        };
    }

    private static List<object> BuildTools(ChatOptions? options)
    {
        var declarations = new List<object>();
        foreach (var tool in options?.Tools ?? [])
        {
            if (tool is not AIFunctionDeclaration function)
            {
                continue;
            }

            var declaration = new Dictionary<string, object?> { ["name"] = function.Name, ["description"] = function.Description };
            if (function.JsonSchema.ValueKind == JsonValueKind.Object && HasProperties(function.JsonSchema))
            {
                declaration["parametersJsonSchema"] = ProviderSafeSchema.Sanitize(function.JsonSchema, ProviderSchemaDialect.Gemini);
            }

            declarations.Add(declaration);
        }

        return declarations;
    }

    private static bool HasProperties(JsonElement schema)
        => schema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object
            && properties.EnumerateObject().Any();

    private static Dictionary<string, object?>? BuildToolConfig(ChatToolMode? mode)
    {
        var config = mode switch
        {
            RequiredChatToolMode required => new Dictionary<string, object?>
            {
                ["mode"] = "ANY",
                ["allowedFunctionNames"] = string.IsNullOrEmpty(required.RequiredFunctionName) ? null : new[] { required.RequiredFunctionName }
            },
            NoneChatToolMode => new Dictionary<string, object?> { ["mode"] = "NONE" },
            _ => null
        };
        if (config is null)
        {
            return null;
        }

        if (config.TryGetValue("allowedFunctionNames", out var allowed) && allowed is null)
        {
            config.Remove("allowedFunctionNames");
        }

        return new Dictionary<string, object?> { ["functionCallingConfig"] = config };
    }
}
