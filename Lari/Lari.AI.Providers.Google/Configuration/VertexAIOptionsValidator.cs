using Google.Cloud.AIPlatform.V1;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Google.Configuration;

/// <summary>Validates <see cref="VertexAIOptions"/>: a project, a location, a model id or model path, and safety settings that name valid <c>HarmCategory</c> and <c>HarmBlockThreshold</c> values (case-insensitive).</summary>
public sealed class VertexAIOptionsValidator : IValidateOptions<VertexAIOptions>
{
    /// <summary>Collects every violation and returns them joined in one failure message, or success when there is none.</summary>
    /// <param name="name">Options instance name (unused).</param>
    /// <param name="options">Options to validate.</param>
    /// <returns>The validation result.</returns>
    public ValidateOptionsResult Validate(string? name, VertexAIOptions options)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ProjectId))
        {
            errors.Add("ProjectId is required.");
        }

        if (string.IsNullOrWhiteSpace(options.Location))
        {
            errors.Add("Location is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ModelId) && string.IsNullOrWhiteSpace(options.ModelPath))
        {
            errors.Add("Either ModelId or ModelPath is required.");
        }

        if (options.SafetySettings is not null)
        {
            foreach (var setting in options.SafetySettings)
            {
                if (!Enum.TryParse<HarmCategory>(setting.Category, ignoreCase: true, out _))
                {
                    errors.Add($"SafetySettings category '{setting.Category}' is not a valid HarmCategory.");
                }

                if (!Enum.TryParse<SafetySetting.Types.HarmBlockThreshold>(setting.Threshold, ignoreCase: true, out _))
                {
                    errors.Add($"SafetySettings threshold '{setting.Threshold}' is not a valid HarmBlockThreshold.");
                }
            }
        }

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(string.Join(" ", errors));
    }
}