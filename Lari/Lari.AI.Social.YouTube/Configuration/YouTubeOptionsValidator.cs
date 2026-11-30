using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.YouTube.Configuration;

/// <summary>Range-checks the tuning keys of <see cref="YouTubeOptions"/>; a message names the key and never a credential.</summary>
internal sealed class YouTubeOptionsValidator : IValidateOptions<YouTubeOptions>
{
    public ValidateOptionsResult Validate(string? name, YouTubeOptions options)
    {
        var failures = new List<string>();
        OptionValues.CheckRange(failures, "Modules:youtube:RequestTimeoutSeconds", options.RequestTimeoutSeconds, 1, 3600);
        OptionValues.CheckRange(failures, "Modules:youtube:UploadTimeoutSeconds", options.UploadTimeoutSeconds, 1, 3600);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
