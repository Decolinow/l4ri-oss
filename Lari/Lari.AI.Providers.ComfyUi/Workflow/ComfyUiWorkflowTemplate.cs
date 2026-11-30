using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;

namespace Lari.AI.Providers.ComfyUi.Workflow;

/// <summary>The values substituted into a template for one job.</summary>
public sealed record ComfyUiRenderValues(
    string Prompt,
    string Negative,
    long Seed,
    int Width,
    int Height,
    string Checkpoint,
    int Count,
    int Steps,
    double Cfg,
    string Sampler,
    string? ReferenceImage = null,
    double Denoise = 0.45);

/// <summary>
/// An operator-approved workflow in the ComfyUI API format with typed placeholders. The template is checked once, when
/// it is parsed, and every job is rendered from a clone: values replace placeholders inside the JSON tree (a text
/// placeholder becomes a string, a number placeholder becomes a number), never by editing the JSON text. A template
/// that breaks a rule fails here with a permanent error, before any request reaches the GPU.
/// <para>
/// Placeholders and the input each one may fill: <c>{{prompt}}</c> and <c>{{negative}}</c> (text inputs that are not
/// file names, embedded text allowed), <c>{{seed}}</c> (<c>seed</c>, <c>noise_seed</c>), <c>{{width}}</c> (<c>width</c>),
/// <c>{{height}}</c> (<c>height</c>), <c>{{checkpoint}}</c> (<c>ckpt_name</c>), <c>{{count}}</c> (<c>batch_size</c>),
/// <c>{{steps}}</c> (<c>steps</c>), <c>{{cfg}}</c> (<c>cfg</c>), <c>{{sampler}}</c> (<c>sampler_name</c>),
/// <c>{{denoise}}</c> (a <c>KSampler</c> denoise input) and <c>{{reference_image_1}}</c> (only the <c>image</c> input
/// of a <c>LoadImage</c> node). The number
/// and name placeholders must be the whole value of the input.
/// </para>
/// </summary>
public sealed partial class ComfyUiWorkflowTemplate
{
    /// <summary>Largest number of nodes of a template, and of a rendered workflow after the persona LoRA is added: 200.</summary>
    public const int MaxNodes = 200;
    /// <summary>Largest length of the prompt or negative prompt text, in characters: 4000.</summary>
    public const int MaxPromptCharacters = 4000;

    private const int MaxNodeIdLength = 32;
    private const int MaxNameLength = 200;
    internal const long MaxSeed = 4_503_599_627_370_495;

    private static readonly Dictionary<string, string[]> PlaceholderInputs = new(StringComparer.Ordinal)
    {
        ["seed"] = ["seed", "noise_seed"],
        ["width"] = ["width"],
        ["height"] = ["height"],
        ["checkpoint"] = ["ckpt_name"],
        ["count"] = ["batch_size"],
        ["steps"] = ["steps"],
        ["cfg"] = ["cfg"],
        ["sampler"] = ["sampler_name"],
        ["denoise"] = ["denoise"]
    };

    private static readonly HashSet<string> TextPlaceholders = new(StringComparer.Ordinal) { "prompt", "negative" };

    private static readonly HashSet<string> TypedInputKeys = new(PlaceholderInputs.Values.SelectMany(keys => keys), StringComparer.Ordinal);

    private readonly JsonObject _root;

    private ComfyUiWorkflowTemplate(JsonObject root, IReadOnlySet<string> placeholders)
    {
        _root = root;
        Placeholders = placeholders;
    }

    /// <summary>The placeholder names the template uses.</summary>
    public IReadOnlySet<string> Placeholders { get; }

    /// <summary>Whether the template uses the placeholder <paramref name="placeholder"/> (a name without braces, for example <c>seed</c>).</summary>
    /// <param name="placeholder">The placeholder name; matched case-sensitively.</param>
    public bool Uses(string placeholder) => Placeholders.Contains(placeholder);

    /// <summary>Checks <paramref name="json"/> against the host policy and returns the template, or throws a permanent error.</summary>
    public static ComfyUiWorkflowTemplate Parse(string? json, ComfyUiHostPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw Invalid("No workflow template is configured.");
        }

        if (Encoding.UTF8.GetByteCount(json) > policy.MaxTemplateBytes)
        {
            throw Invalid($"The workflow template is larger than {policy.MaxTemplateBytes} bytes.");
        }

        JsonObject root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) as JsonObject
                ?? throw Invalid("The workflow template must be a JSON object.");
        }
        catch (JsonException)
        {
            throw Invalid("The workflow template is not valid JSON.");
        }

        if (root.Count is 0 or > MaxNodes)
        {
            throw Invalid($"The workflow template must have between 1 and {MaxNodes} nodes.");
        }

        var allowedClasses = new HashSet<string>(policy.AllowedClassTypes, StringComparer.Ordinal);
        var allowedCheckpoints = new HashSet<string>(policy.AllowedCheckpoints, StringComparer.Ordinal);
        var placeholders = new HashSet<string>(StringComparer.Ordinal);
        var hasSaveImage = false;

        foreach (var (nodeId, node) in root)
        {
            if (nodeId.Length is 0 or > MaxNodeIdLength)
            {
                throw Invalid("A node id is empty or too long.");
            }

            if (node is not JsonObject nodeObject
                || nodeObject["class_type"] is not JsonValue classValue
                || !classValue.TryGetValue<string>(out var classType)
                || nodeObject["inputs"] is not JsonObject inputs)
            {
                throw Invalid($"Node '{nodeId}' needs a class_type and an inputs object.");
            }

            if (!allowedClasses.Contains(classType))
            {
                throw Invalid($"Node '{nodeId}' uses class_type '{Clip(classType)}', which is not on the allowlist.");
            }

            hasSaveImage |= classType == "SaveImage";
            foreach (var (key, value) in inputs)
            {
                ValidateInput(nodeId, classType, key, value, root, policy, allowedCheckpoints, placeholders);
            }
        }

        if (!hasSaveImage)
        {
            throw Invalid("The workflow template needs a SaveImage node.");
        }

        if (!placeholders.Contains("prompt"))
        {
            throw Invalid("The workflow template must use the {{prompt}} placeholder.");
        }

        if (placeholders.Contains("reference_image_1") != placeholders.Contains("denoise"))
        {
            throw Invalid("An img2img workflow must use both {{reference_image_1}} and {{denoise}}.");
        }

        CheckBudgets(root, policy);
        return new ComfyUiWorkflowTemplate(root, placeholders);
    }

    /// <summary>Checks the values for the placeholders the template uses and returns the graph to send as <c>prompt</c>.</summary>
    public string Render(
        ComfyUiRenderValues values,
        ComfyUiHostPolicy policy,
        IReadOnlyList<ImageModelAdapter>? modelAdapters = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(policy);
        ValidateValues(values, policy);

        var graph = (JsonObject)JsonNode.Parse(_root.ToJsonString())!;
        foreach (var (_, node) in graph)
        {
            var inputs = (JsonObject)node!["inputs"]!;
            foreach (var key in inputs.Select(pair => pair.Key).ToArray())
            {
                if (inputs[key] is JsonValue value && value.TryGetValue<string>(out var text))
                {
                    var rendered = RenderValue(text, values);
                    if (rendered is not null)
                    {
                        inputs[key] = rendered;
                    }
                }
            }
        }

        ApplyModelAdapters(graph, modelAdapters, policy);

        // The literal values of the template and the substituted ones are checked together, node by node.
        CheckBudgets(graph, policy);
        return graph.ToJsonString();
    }

    private static void ApplyModelAdapters(
        JsonObject graph,
        IReadOnlyList<ImageModelAdapter>? modelAdapters,
        ComfyUiHostPolicy policy)
    {
        if (modelAdapters is null || modelAdapters.Count == 0)
        {
            return;
        }

        if (modelAdapters.Count != 1 || modelAdapters[0] is not { } adapter)
        {
            throw Invalid("ComfyUI supports one persona LoRA adapter per image request.");
        }

        var match = PersonaLoraIdPattern().Match(adapter.ModelId ?? string.Empty);
        if (!match.Success)
        {
            throw Invalid("The persona LoRA model id is invalid.");
        }

        if (!policy.AllowedClassTypes.Contains("LoraLoader", StringComparer.Ordinal))
        {
            throw Invalid("The host policy does not allow persona LoRA adapters.");
        }

        if (!double.IsFinite(adapter.ModelStrength) || adapter.ModelStrength is < 0 or > 2
            || !double.IsFinite(adapter.ClipStrength) || adapter.ClipStrength is < 0 or > 2)
        {
            throw Invalid("Persona LoRA strengths must be between 0 and 2.");
        }

        if (graph.Any(pair => pair.Value?["class_type"]?.GetValue<string>() == "LoraLoader"))
        {
            throw Invalid("The workflow already contains a LoRA loader; automatic persona LoRA insertion would be ambiguous.");
        }

        var checkpoints = graph
            .Where(pair => pair.Value?["class_type"]?.GetValue<string>() == "CheckpointLoaderSimple")
            .ToArray();
        if (checkpoints.Length != 1)
        {
            throw Invalid("Persona LoRA requires exactly one CheckpointLoaderSimple node in the workflow.");
        }

        var checkpointId = checkpoints[0].Key;
        var adapterNodeId = NextNodeId(graph);
        var hasModelConsumer = false;
        var hasClipConsumer = false;
        foreach (var (nodeId, node) in graph)
        {
            if (nodeId == checkpointId || node?["inputs"] is not JsonObject inputs)
            {
                continue;
            }

            foreach (var key in inputs.Select(pair => pair.Key).ToArray())
            {
                if (inputs[key] is not JsonArray link || link.Count != 2
                    || link[0] is not JsonValue source || !source.TryGetValue<string>(out var sourceId)
                    || sourceId != checkpointId
                    || link[1] is not JsonValue slot || !slot.TryGetValue<int>(out var outputIndex))
                {
                    continue;
                }

                if (outputIndex == 0)
                {
                    hasModelConsumer |= key == "model";
                    inputs[key] = new JsonArray(JsonValue.Create(adapterNodeId), JsonValue.Create(0));
                }
                else if (outputIndex == 1)
                {
                    hasClipConsumer |= key == "clip";
                    inputs[key] = new JsonArray(JsonValue.Create(adapterNodeId), JsonValue.Create(1));
                }
            }
        }

        if (!hasModelConsumer || !hasClipConsumer)
        {
            throw Invalid("Persona LoRA requires the checkpoint MODEL and CLIP outputs to feed the workflow.");
        }

        graph.Add(adapterNodeId, new JsonObject
        {
            ["class_type"] = "LoraLoader",
            ["inputs"] = new JsonObject
            {
                ["model"] = new JsonArray(JsonValue.Create(checkpointId), JsonValue.Create(0)),
                ["clip"] = new JsonArray(JsonValue.Create(checkpointId), JsonValue.Create(1)),
                ["lora_name"] = $"lari/{match.Groups[1].Value.ToLowerInvariant()}.safetensors",
                ["strength_model"] = adapter.ModelStrength,
                ["strength_clip"] = adapter.ClipStrength
            }
        });

        if (graph.Count > MaxNodes)
        {
            throw Invalid($"The rendered workflow exceeds the {MaxNodes} node limit after adding the persona LoRA.");
        }
    }

    private static string NextNodeId(JsonObject graph)
    {
        long next = 1;
        foreach (var nodeId in graph.Select(pair => pair.Key))
        {
            if (long.TryParse(nodeId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId))
            {
                if (numericId == long.MaxValue)
                {
                    throw Invalid("The workflow has no available numeric node id for a persona LoRA.");
                }

                next = Math.Max(next, numericId + 1);
            }
        }

        while (graph.ContainsKey(next.ToString(CultureInfo.InvariantCulture)))
        {
            if (next == long.MaxValue)
            {
                throw Invalid("The workflow has no available numeric node id for a persona LoRA.");
            }

            next++;
        }

        return next.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Enforces the per-template limits on the numbers that are known: the count of sampler, save and latent nodes, the
    /// size of every latent node, the sum of the sampler steps and the total pixels. At parse time a value that is still a
    /// placeholder is skipped; after rendering every value is a number, so literal and substituted values are both bound.
    /// </summary>
    private static void CheckBudgets(JsonObject graph, ComfyUiHostPolicy policy)
    {
        int samplers = 0, saves = 0, latents = 0;
        long steps = 0;
        decimal pixels = 0;
        foreach (var (nodeId, node) in graph)
        {
            var inputs = (JsonObject)node!["inputs"]!;
            var classType = node["class_type"]!.GetValue<string>();
            var hasSteps = inputs.ContainsKey("steps");
            if (hasSteps || classType.Contains("Sampler", StringComparison.Ordinal))
            {
                samplers++;
                if (hasSteps && TryNumber(inputs["steps"], out var stepValue))
                {
                    steps += (long)stepValue;
                }
            }

            if (classType.StartsWith("Save", StringComparison.Ordinal))
            {
                saves++;
            }

            if (inputs.ContainsKey("width") || inputs.ContainsKey("height") || inputs.ContainsKey("batch_size"))
            {
                latents++;
                if (TryNumber(inputs["width"], out var width) && TryNumber(inputs["height"], out var height))
                {
                    ValidateSize((int)width, (int)height, policy);
                    var batch = TryNumber(inputs["batch_size"], out var batchValue) ? batchValue : 1;
                    pixels += (decimal)width * (decimal)height * (decimal)batch;
                }
            }
        }

        if (samplers > policy.MaxSamplerNodes)
        {
            throw Invalid($"The workflow has {samplers} sampler nodes; the limit is {policy.MaxSamplerNodes}.");
        }

        if (saves > policy.MaxSaveNodes)
        {
            throw Invalid($"The workflow has {saves} save nodes; the limit is {policy.MaxSaveNodes}.");
        }

        if (latents > policy.MaxLatentNodes)
        {
            throw Invalid($"The workflow has {latents} latent size nodes; the limit is {policy.MaxLatentNodes}.");
        }

        if (steps > policy.MaxTotalSteps)
        {
            throw Invalid($"The sampler steps add up to {steps}; the limit is {policy.MaxTotalSteps}.");
        }

        if (pixels > (decimal)policy.MaxPixels * policy.MaxImageCount)
        {
            throw Invalid("The latent nodes add up to more pixels than the host allows for one job.");
        }
    }

    private static bool TryNumber(JsonNode? node, out double value)
    {
        value = 0;
        return node is JsonValue json
            && json.GetValueKind() == JsonValueKind.Number
            && double.TryParse(json.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && !double.IsNaN(value)
            && !double.IsInfinity(value)
            && Math.Abs(value) < int.MaxValue;
    }

    private void ValidateValues(ComfyUiRenderValues v, ComfyUiHostPolicy policy)
    {
        ValidateText(v.Prompt, "prompt", required: true);
        ValidateText(v.Negative, "negative", required: false);
        if (v.Seed is < 0 or > MaxSeed)
        {
            throw Invalid("The seed is out of range.");
        }

        if (Uses("width") || Uses("height"))
        {
            ValidateSize(v.Width, v.Height, policy);
        }

        if (Uses("count") && (v.Count < 1 || v.Count > policy.MaxImageCount))
        {
            throw Invalid($"The image count must be between 1 and {policy.MaxImageCount}.");
        }

        if (Uses("steps") && (v.Steps < 1 || v.Steps > ComfyUiHostPolicy.MaxStepsCeiling))
        {
            throw Invalid($"Steps must be between 1 and {ComfyUiHostPolicy.MaxStepsCeiling}.");
        }

        if (Uses("cfg") && (double.IsNaN(v.Cfg) || v.Cfg < 0 || v.Cfg > ComfyUiHostPolicy.MaxCfgCeiling))
        {
            throw Invalid($"Cfg must be between 0 and {ComfyUiHostPolicy.MaxCfgCeiling.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (Uses("sampler") && !SamplerName().IsMatch(v.Sampler ?? string.Empty))
        {
            throw Invalid("The sampler name is not valid.");
        }

        if (Uses("checkpoint"))
        {
            if (string.IsNullOrWhiteSpace(v.Checkpoint) || !policy.AllowedCheckpoints.Contains(v.Checkpoint, StringComparer.Ordinal))
            {
                throw Invalid("The checkpoint is not on the host allowlist.");
            }
        }

        if (Uses("reference_image_1")
            && (string.IsNullOrWhiteSpace(v.ReferenceImage) || !IsSafeRelativeName(v.ReferenceImage)))
        {
            throw Invalid("The img2img reference name is missing or unsafe.");
        }

        if (Uses("denoise") && (double.IsNaN(v.Denoise) || double.IsInfinity(v.Denoise) || v.Denoise is < 0 or > 1))
        {
            throw Invalid("Denoise must be between 0 and 1.");
        }
    }

    internal static void ValidateSize(int width, int height, ComfyUiHostPolicy policy)
    {
        if (width % 8 != 0 || height % 8 != 0)
        {
            throw Invalid("Width and height must be multiples of 8.");
        }

        if (width < 64 || height < 64 || width > ComfyUiHostPolicy.MaxSideCeiling || height > ComfyUiHostPolicy.MaxSideCeiling)
        {
            throw Invalid($"Width and height must be between 64 and {ComfyUiHostPolicy.MaxSideCeiling}.");
        }

        if ((long)width * height > policy.MaxPixels)
        {
            throw Invalid($"The image has more than {policy.MaxPixels} pixels.");
        }
    }

    private static void ValidateText(string? text, string name, bool required)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            if (required)
            {
                throw Invalid($"The {name} text must not be blank.");
            }

            return;
        }

        if (text.Length > MaxPromptCharacters || text.Any(c => c < 0x20 && c is not ('\t' or '\n' or '\r')))
        {
            throw Invalid($"The {name} text is too long or has control characters.");
        }
    }

    private static JsonNode? RenderValue(string text, ComfyUiRenderValues v)
    {
        var matches = PlaceholderPattern().Matches(text);
        if (matches.Count == 0)
        {
            return null;
        }

        if (matches.Count == 1 && matches[0].Value.Length == text.Trim().Length && !TextPlaceholders.Contains(matches[0].Groups[1].Value))
        {
            return matches[0].Groups[1].Value switch
            {
                "seed" => JsonValue.Create(v.Seed),
                "width" => JsonValue.Create(v.Width),
                "height" => JsonValue.Create(v.Height),
                "checkpoint" => JsonValue.Create(v.Checkpoint),
                "count" => JsonValue.Create(v.Count),
                "steps" => JsonValue.Create(v.Steps),
                "cfg" => JsonValue.Create(v.Cfg),
                "sampler" => JsonValue.Create(v.Sampler),
                "denoise" => JsonValue.Create(v.Denoise),
                "reference_image_1" => JsonValue.Create(v.ReferenceImage),
                _ => null
            };
        }

        // Text placeholders only. A single pass, so a prompt that contains "{{...}}" is never substituted again.
        return JsonValue.Create(PlaceholderPattern().Replace(
            text,
            match => match.Groups[1].Value == "negative" ? v.Negative ?? string.Empty : v.Prompt));
    }

    private static void ValidateInput(
        string nodeId,
        string classType,
        string key,
        JsonNode? value,
        JsonObject root,
        ComfyUiHostPolicy policy,
        HashSet<string> allowedCheckpoints,
        HashSet<string> placeholders)
    {
        switch (value)
        {
            case null:
                return;
            case JsonArray link:
                if (link.Count != 2
                    || link[0] is not JsonValue from || !from.TryGetValue<string>(out var target) || !root.ContainsKey(target)
                    || link[1] is not JsonValue slot || !slot.TryGetValue<int>(out var index) || index < 0)
                {
                    throw Invalid($"Input '{key}' of node '{nodeId}' is not a valid link.");
                }

                return;
            case JsonObject:
                throw Invalid($"Input '{key}' of node '{nodeId}' must not be an object.");
        }

        var element = ((JsonValue)value).GetValue<JsonElement>();
        switch (element.ValueKind)
        {
            case JsonValueKind.True or JsonValueKind.False:
                return;
            case JsonValueKind.Number:
                ValidateNumber(nodeId, key, element, policy);
                return;
            case JsonValueKind.String:
                ValidateString(nodeId, classType, key, element.GetString()!, policy, allowedCheckpoints, placeholders);
                return;
            default:
                throw Invalid($"Input '{key}' of node '{nodeId}' has an unsupported value.");
        }
    }

    private static void ValidateNumber(string nodeId, string key, JsonElement number, ComfyUiHostPolicy policy)
    {
        var ok = key switch
        {
            "steps" => number.TryGetInt32(out var steps) && steps is >= 1 and <= ComfyUiHostPolicy.MaxStepsCeiling,
            "cfg" => number.TryGetDouble(out var cfg) && cfg is >= 0 and <= ComfyUiHostPolicy.MaxCfgCeiling,
            "denoise" => number.TryGetDouble(out var denoise) && denoise is >= 0 and <= 1,
            "batch_size" => number.TryGetInt32(out var batch) && batch >= 1 && batch <= policy.MaxImageCount,
            "width" or "height" => number.TryGetInt32(out var side) && side % 8 == 0 && side >= 64 && side <= ComfyUiHostPolicy.MaxSideCeiling,
            "seed" or "noise_seed" => number.TryGetInt64(out var seed) && seed is >= 0 and <= MaxSeed,
            _ => true
        };
        if (!ok)
        {
            throw Invalid($"Input '{key}' of node '{nodeId}' is out of range.");
        }
    }

    private static void ValidateString(
        string nodeId,
        string classType,
        string key,
        string text,
        ComfyUiHostPolicy policy,
        HashSet<string> allowedCheckpoints,
        HashSet<string> placeholders)
    {
        var matches = PlaceholderPattern().Matches(text);
        var rest = PlaceholderPattern().Replace(text, string.Empty);
        if (rest.Contains("{{", StringComparison.Ordinal) || rest.Contains("}}", StringComparison.Ordinal))
        {
            throw Invalid($"Input '{key}' of node '{nodeId}' has a malformed placeholder.");
        }

        foreach (Match match in matches)
        {
            var name = match.Groups[1].Value;
            if (name == "reference_image_1")
            {
                if (classType != "LoadImage" || key != "image" || match.Value.Length != text.Trim().Length || matches.Count != 1)
                {
                    throw Invalid("The {{reference_image_1}} placeholder is allowed only as the whole image input of a LoadImage node.");
                }

                if (!placeholders.Add(name))
                {
                    throw Invalid("The workflow may use {{reference_image_1}} only once.");
                }
            }
            else if (name == "denoise" && (classType != "KSampler" || key != "denoise" || match.Value.Length != text.Trim().Length))
            {
                throw Invalid("The {{denoise}} placeholder is allowed only as the whole denoise input of a KSampler node.");
            }
            else if (TextPlaceholders.Contains(name))
            {
                if (IsPathLike(key) || TypedInputKeys.Contains(key))
                {
                    throw Invalid($"The {{{{{name}}}}} placeholder cannot fill the file or typed input '{key}' of node '{nodeId}'.");
                }
            }
            else if (!PlaceholderInputs.TryGetValue(name, out var inputs))
            {
                throw Invalid($"Node '{nodeId}' uses the unknown placeholder '{Clip(name)}'.");
            }
            else if (!inputs.Contains(key, StringComparer.Ordinal) || match.Value.Length != text.Trim().Length)
            {
                throw Invalid($"The {{{{{name}}}}} placeholder must be the whole value of input {string.Join(" or ", inputs)} (found in '{key}' of node '{nodeId}').");
            }

            placeholders.Add(name);
        }

        if (matches.Count > 0)
        {
            return;
        }

        if (IsPathLike(key))
        {
            if (!IsSafeRelativeName(text))
            {
                throw Invalid($"Input '{key}' of node '{nodeId}' is not a safe relative name.");
            }

            if (key == "ckpt_name" && !allowedCheckpoints.Contains(text))
            {
                throw Invalid($"Node '{nodeId}' uses a checkpoint that is not on the host allowlist.");
            }
        }
    }

    private static bool IsPathLike(string key)
        => key.EndsWith("_name", StringComparison.Ordinal) || key.EndsWith("_path", StringComparison.Ordinal)
            || key is "filename_prefix" or "filename" or "image" or "file" or "path" or "subfolder";

    private static bool IsSafeRelativeName(string value)
        => value.Length <= MaxNameLength
            && !value.StartsWith('/')
            && !value.Contains('\\')
            && !value.Contains(':')
            && !value.Contains("..", StringComparison.Ordinal)
            && !value.Any(char.IsControl);

    private static string Clip(string value) => value.Length <= 60 ? value : value[..60];

    private static ComfyUiException Invalid(string message) => new(message, ComfyUiErrorCategory.InvalidWorkflow);

    [GeneratedRegex(@"\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_+.\-]{1,40}$")]
    private static partial Regex SamplerName();

    [GeneratedRegex(@"^lora:([0-9a-fA-F]{64})$", RegexOptions.IgnoreCase)]
    private static partial Regex PersonaLoraIdPattern();
}
