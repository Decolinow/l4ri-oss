using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;

namespace Lari.AI.Providers.ComfyUi.Workflow;

/// <summary>The workflows and settings one request runs with: the options of the client, or those with a named profile on top.</summary>
internal sealed record ComfyUiProfile(
    ComfyUiWorkflowTemplate Template,
    string TemplateId,
    ComfyUiWorkflowTemplate? ImageToImage,
    string? ImageToImageId,
    string Checkpoint,
    int Width,
    int Height,
    IReadOnlyDictionary<string, (int Width, int Height)> AspectRatioSizes,
    int Steps,
    double Cfg,
    string Sampler,
    double Denoise)
{
    /// <summary>Reads the options into the default profile; templates are checked against the host policy.</summary>
    public static ComfyUiProfile Default(ComfyUiOptions options, ComfyUiHostPolicy policy)
    {
        var template = TextToImage(options.WorkflowTemplate, policy);
        var imageToImage = string.IsNullOrWhiteSpace(options.ImageToImageWorkflowTemplate)
            ? null
            : OneReference(options.ImageToImageWorkflowTemplate, policy);
        var id = string.IsNullOrWhiteSpace(options.WorkflowTemplateId) ? null : options.WorkflowTemplateId.Trim();
        return new ComfyUiProfile(
            template,
            id ?? ComfyUiGenerationParameters.FingerprintOf(options.WorkflowTemplate),
            imageToImage,
            imageToImage is null ? null : id is null ? ComfyUiGenerationParameters.FingerprintOf(options.ImageToImageWorkflowTemplate) : id + ":img2img",
            options.Checkpoint,
            options.Width,
            options.Height,
            options.AspectRatioSizes,
            options.Steps,
            options.Cfg,
            options.Sampler,
            options.ImageToImageDenoise);
    }

    /// <summary>Reads <see cref="ComfyUiOptions.Profiles"/>; an unknown setting is an error, so a typo never runs as the default.</summary>
    public static IReadOnlyDictionary<string, ComfyUiProfile> Named(ComfyUiOptions options, ComfyUiHostPolicy policy, ComfyUiProfile defaults)
    {
        var profiles = new Dictionary<string, ComfyUiProfile>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(options.Profiles))
        {
            return profiles;
        }

        JsonObject root;
        try
        {
            root = JsonNode.Parse(options.Profiles) as JsonObject ?? throw Invalid("Profiles must be a JSON object.");
        }
        catch (JsonException)
        {
            throw Invalid("Profiles is not valid JSON.");
        }

        foreach (var (name, node) in root)
        {
            if (string.IsNullOrWhiteSpace(name) || node is not JsonObject settings)
            {
                throw Invalid("Each profile needs a name and an object of settings.");
            }

            var profile = defaults;
            foreach (var (key, value) in settings)
            {
                profile = key switch
                {
                    "workflowTemplate" => profile with
                    {
                        Template = TextToImage(Json(value), policy),
                        TemplateId = ComfyUiGenerationParameters.FingerprintOf(Json(value))
                    },
                    "imageToImageWorkflowTemplate" => profile with
                    {
                        ImageToImage = OneReference(Json(value), policy),
                        ImageToImageId = ComfyUiGenerationParameters.FingerprintOf(Json(value))
                    },
                    "checkpoint" => profile with { Checkpoint = Read<string>(value, key) },
                    "width" => profile with { Width = Read<int>(value, key) },
                    "height" => profile with { Height = Read<int>(value, key) },
                    "aspectRatioSizes" => profile with { AspectRatioSizes = ComfyUiAspectRatios.Parse(Read<string>(value, key)) },
                    "steps" => profile with { Steps = Read<int>(value, key) },
                    "cfg" => profile with { Cfg = Read<double>(value, key) },
                    "sampler" => profile with { Sampler = Read<string>(value, key) },
                    "denoise" => profile with { Denoise = Read<double>(value, key) },
                    _ => throw Invalid($"Profile '{name}' has the unknown setting '{key}'.")
                };
            }

            profiles[name] = profile;
        }

        return profiles;
    }

    private static ComfyUiWorkflowTemplate TextToImage(string json, ComfyUiHostPolicy policy)
    {
        var template = ComfyUiWorkflowTemplate.Parse(json, policy);
        return template.ReferenceCount == 0
            ? template
            : throw Invalid("Configure img2img in ImageToImageWorkflowTemplate; WorkflowTemplate is for text-to-image requests.");
    }

    private static ComfyUiWorkflowTemplate OneReference(string json, ComfyUiHostPolicy policy)
    {
        var template = ComfyUiWorkflowTemplate.Parse(json, policy);
        return template.ReferenceCount == 1 && !template.Uses("mask_image")
            ? template
            : throw Invalid("ImageToImageWorkflowTemplate must use {{reference_image_1}} and {{denoise}}.");
    }

    private static string Json(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString() ?? string.Empty;

    private static T Read<T>(JsonNode? node, string key)
        => node is JsonValue value && value.TryGetValue<T>(out var result) ? result : throw Invalid($"The profile setting '{key}' has the wrong type.");

    private static ComfyUiException Invalid(string message) => new(message, ComfyUiErrorCategory.InvalidWorkflow);
}
