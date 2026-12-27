using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Providers.ComfyUi.Workflow;

/// <summary>
/// Reads how a job was generated from the rendered workflow graph that was submitted, so the values are the ones that ran (a value the
/// template fixes itself shows as it is, not as the request or the options had it).
/// </summary>
internal static class ComfyUiGenerationParameters
{
    /// <summary>The SHA-256 of the graph text as it was submitted, as lower-case hex.</summary>
    public static string HashOf(string graph)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(graph))).ToLowerInvariant();

    /// <summary>A short fingerprint of a template, used as its id when the operator named none.</summary>
    public static string FingerprintOf(string template)
        => "sha256-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(template)), 0, 8).ToLowerInvariant();

    /// <summary>Describes the rendered <paramref name="graph"/>.</summary>
    /// <param name="graph">The graph that was submitted.</param>
    /// <param name="negative">The negative prompt that was substituted; blank when none.</param>
    /// <param name="templateHasNegative">Whether the template has a <c>{{negative}}</c> placeholder, the only place a negative prompt can go.</param>
    /// <param name="templateId">The id of the template.</param>
    public static ImageGenerationParameters Describe(string graph, string? negative, bool templateHasNegative, string templateId)
    {
        var root = JsonNode.Parse(graph) as JsonObject ?? [];
        int? steps = null;
        double? cfg = null;
        string? sampler = null;
        string? scheduler = null;
        string? schedulerNode = null;
        var guidance = new List<double>();
        var adapters = new List<AppliedImageAdapter>();
        foreach (var (_, node) in root)
        {
            if (node is not JsonObject { } nodeObject || nodeObject["inputs"] is not JsonObject inputs)
            {
                continue;
            }

            var classType = nodeObject["class_type"]?.GetValue<string>() ?? string.Empty;
            steps ??= Number(inputs["steps"]) is { } stepValue ? (int)stepValue : null;
            if (Number(inputs["cfg"]) is { } cfgValue)
            {
                cfg ??= cfgValue;
                guidance.Add(cfgValue);
            }

            sampler ??= Text(inputs["sampler_name"]);
            scheduler ??= Text(inputs["scheduler"]);
            if (classType.EndsWith("Scheduler", StringComparison.Ordinal))
            {
                schedulerNode ??= classType;
            }

            if (classType is "LoraLoader" or "LoraLoaderModelOnly" && Text(inputs["lora_name"]) is { } name)
            {
                adapters.Add(new AppliedImageAdapter(name, Number(inputs["strength_model"]) ?? 1.0, Number(inputs["strength_clip"])));
            }
        }

        var sent = string.IsNullOrWhiteSpace(negative) ? null : negative;
        // A workflow whose only guidance is at 1 or below has no negative branch: a distilled model reads the positive prompt only.
        var guidanceOff = guidance.Count > 0 && guidance.All(value => value <= 1.0);
        return new ImageGenerationParameters
        {
            Steps = steps,
            Cfg = cfg,
            Sampler = sampler,
            Scheduler = scheduler ?? schedulerNode,
            WorkflowTemplateId = templateId,
            WorkflowSha256 = HashOf(graph),
            Adapters = adapters,
            NegativePrompt = sent,
            NegativePromptApplied = sent is not null && templateHasNegative && !guidanceOff
        };
    }

    private static double? Number(JsonNode? node)
        => node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
            && double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;

    private static string? Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
