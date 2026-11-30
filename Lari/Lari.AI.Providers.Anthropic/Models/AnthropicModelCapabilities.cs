using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;

namespace Lari.AI.Providers.Anthropic.Models;

/// <summary>
/// What a model accepts, from the Models API (<c>capabilities</c>, <c>lifecycle</c>, <c>max_tokens</c>)
/// completed by <see cref="AnthropicModelRules"/>. A null value means unknown: the adapter then sends what
/// the caller asked for and lets the API answer.
/// </summary>
public sealed record AnthropicModelCapabilities
{
    /// <summary>Whether adaptive thinking is supported; null when unknown.</summary>
    public bool? ThinkingAdaptive { get; init; }
    /// <summary>Whether thinking with an explicit budget is supported; null when unknown.</summary>
    public bool? ThinkingEnabled { get; init; }
    /// <summary>Whether thinking can be switched off explicitly; null when unknown.</summary>
    public bool? ThinkingDisabled { get; init; }
    /// <summary>Whether thinking between tool calls (interleaved) is supported; null when unknown.</summary>
    public bool? ThinkingBetweenTools { get; init; }
    /// <summary>Reasoning effort levels the model accepts (<c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>); empty when none or unknown.</summary>
    public IReadOnlySet<string> EffortLevels { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    /// <summary>Whether a tool call can be forced; null when unknown. Not read from the Models API item.</summary>
    public bool? ForcedToolChoice { get; init; }
    /// <summary>Whether image input is supported; null when unknown.</summary>
    public bool? ImageInput { get; init; }
    /// <summary>Whether PDF input is supported; null when unknown.</summary>
    public bool? PdfInput { get; init; }
    /// <summary>Whether structured outputs are supported; null when unknown.</summary>
    public bool? StructuredOutputs { get; init; }
    /// <summary>Maximum output tokens of the model; null when unknown.</summary>
    public long? MaxOutputTokens { get; init; }
    /// <summary>Lifecycle state as reported by the API; null when absent.</summary>
    public string? Lifecycle { get; init; }
    /// <summary>Deprecation date; null when absent or unparsable.</summary>
    public DateTimeOffset? DeprecatedAt { get; init; }
    /// <summary>Retirement date; null when absent or unparsable.</summary>
    public DateTimeOffset? RetiresAt { get; init; }

    private static readonly string[] EffortNames = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>All capabilities unknown.</summary>
    public static AnthropicModelCapabilities Unknown { get; } = new();

    /// <summary>Reads one item of the <c>GET /v1/models</c> response.</summary>
    public static AnthropicModelCapabilities FromModelItem(JsonElement item)
    {
        var caps = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Object
            ? c
            : default;
        var effort = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in EffortNames)
            if (Supported(caps, "effort", name) == true) effort.Add(name);
        return new AnthropicModelCapabilities
        {
            ThinkingAdaptive = Supported(caps, "thinking", "types", "adaptive"),
            ThinkingEnabled = Supported(caps, "thinking", "types", "enabled"),
            ThinkingDisabled = Supported(caps, "thinking", "types", "disabled"),
            ThinkingBetweenTools = Supported(caps, "thinking", "types", "between_tools"),
            EffortLevels = effort,
            ImageInput = Supported(caps, "image_input"),
            PdfInput = Supported(caps, "pdf_input"),
            StructuredOutputs = Supported(caps, "structured_outputs"),
            MaxOutputTokens = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("max_tokens", out var max) && max.ValueKind == JsonValueKind.Number ? max.GetInt64() : null,
            Lifecycle = Text(item, "lifecycle"),
            DeprecatedAt = Date(item, "deprecated_at"),
            RetiresAt = Date(item, "retires_at")
        };
    }

    /// <summary>The value of this instance wins; <paramref name="fallback"/> fills the nulls.</summary>
    public AnthropicModelCapabilities FillFrom(AnthropicModelCapabilities fallback) => this with
    {
        ThinkingAdaptive = ThinkingAdaptive ?? fallback.ThinkingAdaptive,
        ThinkingEnabled = ThinkingEnabled ?? fallback.ThinkingEnabled,
        ThinkingDisabled = ThinkingDisabled ?? fallback.ThinkingDisabled,
        ThinkingBetweenTools = ThinkingBetweenTools ?? fallback.ThinkingBetweenTools,
        EffortLevels = EffortLevels.Count > 0 ? EffortLevels : fallback.EffortLevels,
        ForcedToolChoice = ForcedToolChoice ?? fallback.ForcedToolChoice,
        ImageInput = ImageInput ?? fallback.ImageInput,
        PdfInput = PdfInput ?? fallback.PdfInput,
        StructuredOutputs = StructuredOutputs ?? fallback.StructuredOutputs,
        MaxOutputTokens = MaxOutputTokens ?? fallback.MaxOutputTokens,
        Lifecycle = Lifecycle ?? fallback.Lifecycle,
        DeprecatedAt = DeprecatedAt ?? fallback.DeprecatedAt,
        RetiresAt = RetiresAt ?? fallback.RetiresAt
    };

    /// <summary>The <see cref="LariModelInfo.SupportedParameters"/> derived from these capabilities.</summary>
    public IReadOnlyList<string> ToSupportedParameters()
    {
        var parameters = new List<string> { "max_tokens", "stop_sequences", "tools" };
        if (ForcedToolChoice != false) parameters.Add("tool_choice");
        if (ThinkingAdaptive == true || ThinkingEnabled == true || ThinkingDisabled == true || ThinkingBetweenTools == true || EffortLevels.Count > 0)
            parameters.Add("reasoning");
        if (EffortLevels.Count > 0) parameters.Add("reasoning_effort");
        return parameters;
    }

    /// <summary>Flags for <see cref="LariModelInfo.Capabilities"/>; unknown values are omitted.</summary>
    public IReadOnlyDictionary<string, bool> ToFlags()
    {
        var flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        void Add(string key, bool? value) { if (value is { } v) flags[key] = v; }
        Add("thinking.adaptive", ThinkingAdaptive);
        Add("thinking.enabled", ThinkingEnabled);
        Add("thinking.disabled", ThinkingDisabled);
        Add("thinking.between_tools", ThinkingBetweenTools);
        Add("forced_tool_choice", ForcedToolChoice);
        Add("image_input", ImageInput);
        Add("pdf_input", PdfInput);
        Add("structured_outputs", StructuredOutputs);
        // One flag per reasoning effort level the model accepts, so a catalog consumer can offer exactly those.
        foreach (var level in EffortNames)
            if (EffortLevels.Contains(level)) flags[$"effort.{level}"] = true;
        return flags;
    }

    private static bool? Supported(JsonElement root, params string[] path)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var current = root;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current)) return null;
        }
        if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty("supported", out var supported)
            && supported.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return supported.GetBoolean();
        return null;
    }

    private static string? Text(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static DateTimeOffset? Date(JsonElement item, string name)
        => Text(item, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
