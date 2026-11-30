using Amazon.Bedrock;
using Amazon.Bedrock.Model;
using Amazon.Runtime;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Amazon.Configuration;

namespace Lari.AI.Providers.Amazon.Models;

/// <summary>
/// The model list offered to the admin console and the agent editor. It joins the Region's foundation models (those that
/// can be called on demand under their own id) with the system-defined inference profiles (<c>us.</c>, <c>eu.</c>,
/// <c>apac.</c>, <c>global.</c>, ...), which is the only way to call most current Claude models. A missing
/// <c>bedrock:ListInferenceProfiles</c> permission leaves the foundation models; a missing <c>bedrock:ListFoundationModels</c>
/// permission (an API key limited to inference) falls back to <see cref="Fallback"/>.
/// </summary>
internal static class BedrockModelCatalog
{
    /// <summary>
    /// The module default (<c>global.amazon.nova-2-lite-v1:0</c>, AWS model card checked 2026-11-25) and the current Claude ids as inference profiles, derived from the model id table of the AWS Bedrock prompt-caching page
    /// (https://docs.aws.amazon.com/bedrock/latest/userguide/prompt-caching.html, checked 2026-11-25) with the <c>us.</c>
    /// geography prefix. Used only when the account cannot list models; use the prefix of your Region (<c>eu.</c>,
    /// <c>apac.</c>) or <c>global.</c> when that is the one enabled in the account.
    /// </summary>
    internal static readonly string[] FallbackIds =
    [
        "global.amazon.nova-2-lite-v1:0",
        "us.anthropic.claude-opus-5-5",
        "us.anthropic.claude-sonnet-5-5",
        "us.anthropic.claude-haiku-5-5",
        "us.anthropic.claude-fable-5-2",
        "us.anthropic.claude-opus-4-8",
        "us.anthropic.claude-sonnet-4-6",
        "us.anthropic.claude-haiku-4-5-20251001-v1:0"
    ];

    public static async Task<IReadOnlyList<LariModelInfo>> ListAsync(
        AmazonBedrockClient client, BedrockOptions options, CancellationToken cancellationToken)
    {
        IReadOnlyList<FoundationModelSummary> foundation;
        try
        {
            foundation = (await client.ListFoundationModelsAsync(new ListFoundationModelsRequest(), cancellationToken).ConfigureAwait(false)).ModelSummaries;
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException)
        {
            return Fallback();
        }

        var byId = foundation.ToDictionary(model => model.ModelId, StringComparer.OrdinalIgnoreCase);
        var models = new List<LariModelInfo>();
        foreach (var model in foundation.Where(m => m.OutputModalities.Contains("TEXT", StringComparer.OrdinalIgnoreCase)))
        {
            // A model that lists only INFERENCE_PROFILE cannot be called under its bare id ("on-demand throughput isn't supported").
            if (model.InferenceTypesSupported is { Count: > 0 } types && !types.Contains("ON_DEMAND", StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            models.Add(Describe(model.ModelId, model.ModelName));
        }

        if (options.IncludeInferenceProfiles)
        {
            try
            {
                string? token = null;
                do
                {
                    var page = await client.ListInferenceProfilesAsync(new ListInferenceProfilesRequest
                    {
                        TypeEquals = InferenceProfileType.SYSTEM_DEFINED,
                        MaxResults = 1000,
                        NextToken = token
                    }, cancellationToken).ConfigureAwait(false);
                    foreach (var profile in (page?.InferenceProfileSummaries ?? []).Where(p => p.Status == InferenceProfileStatus.ACTIVE))
                    {
                        var baseId = BedrockModelRules.Normalize(profile.InferenceProfileId);
                        // A profile of an embedding or image model is not a chat option.
                        if (byId.TryGetValue(baseId, out var backing) && !backing.OutputModalities.Contains("TEXT", StringComparer.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        models.Add(Describe(profile.InferenceProfileId, profile.InferenceProfileName));
                    }

                    token = page?.NextToken;
                }
                while (!string.IsNullOrEmpty(token));
            }
            catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException)
            {
                // Without bedrock:ListInferenceProfiles the foundation models are still listed.
            }
        }

        return models.DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase).OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The foundation models of the Region that produce one kind of output: <c>embedding</c> (output modality EMBEDDING),
    /// <c>image</c> (IMAGE), <c>video</c> (VIDEO) or <c>speech</c> (SPEECH or AUDIO). Chat is <see cref="ListAsync"/>. A
    /// Region the account cannot list yields an empty list (there is no static list for these kinds).
    /// </summary>
    public static async Task<IReadOnlyList<LariModelInfo>> ListByKindAsync(
        AmazonBedrockClient client, string kind, CancellationToken cancellationToken)
    {
        string[] modalities = kind switch
        {
            "embedding" => ["EMBEDDING"],
            "image" => ["IMAGE"],
            "video" => ["VIDEO"],
            "speech" => ["SPEECH", "AUDIO"],
            _ => []
        };
        if (modalities.Length == 0)
        {
            return [];
        }

        try
        {
            var response = await client.ListFoundationModelsAsync(new ListFoundationModelsRequest(), cancellationToken).ConfigureAwait(false);
            return response.ModelSummaries
                .Where(model => model.OutputModalities.Any(modality => modalities.Contains(modality, StringComparer.OrdinalIgnoreCase)))
                .Select(model => new LariModelInfo(model.ModelId, model.ModelName, model.ProviderName is { Length: > 0 } provider ? $"By {provider}." : null, Kind: kind))
                .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException)
        {
            return [];
        }
    }

    public static IReadOnlyList<LariModelInfo> Fallback() => FallbackIds.Select(id => Describe(id, id)).ToList();

    internal static LariModelInfo Describe(string id, string name)
    {
        var profile = BedrockModelRules.For(id);
        var parameters = new List<string> { "max_tokens", "stop_sequences", "tools" };
        var flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (profile.IsClaude)
        {
            if (profile.ThinkingStyle != BedrockThinkingStyle.None)
            {
                parameters.Add("reasoning");
                flags["thinking.adaptive"] = profile.ThinkingStyle is BedrockThinkingStyle.Adaptive or BedrockThinkingStyle.BudgetOrAdaptive;
                flags["thinking.enabled"] = profile.ThinkingStyle is BedrockThinkingStyle.Budget or BedrockThinkingStyle.BudgetOrAdaptive;
                flags["thinking.disabled"] = profile.ThinkingOff == BedrockThinkingOff.Disabled;
            }

            if (profile.EffortLevels.Count > 0)
            {
                parameters.Add("reasoning_effort");
                foreach (var level in profile.EffortLevels) flags[$"effort.{level}"] = true;
            }

            flags["image_input"] = true;
            flags["pdf_input"] = true;
        }

        if (profile.SupportsCaching)
        {
            flags["prompt_caching"] = true;
            flags["prompt_caching.1h"] = profile.SupportsCacheTtl1h;
        }

        return new LariModelInfo(id, name, SupportedParameters: parameters, Capabilities: flags.Count > 0 ? flags : null);
    }
}
