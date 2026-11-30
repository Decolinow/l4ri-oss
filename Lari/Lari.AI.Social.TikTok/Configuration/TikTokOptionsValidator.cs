using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.TikTok.Configuration;

/// <summary>Range-checks the tuning keys of <see cref="TikTokOptions"/>; a message names the key and never a credential.</summary>
internal sealed class TikTokOptionsValidator : IValidateOptions<TikTokOptions>
{
    public ValidateOptionsResult Validate(string? name, TikTokOptions options)
    {
        var failures = new List<string>();
        OptionValues.CheckRange(failures, "Modules:tiktok:ChunkSizeBytes", options.ChunkSizeBytes, 5L * 1024 * 1024, 64L * 1024 * 1024);
        OptionValues.CheckRange(failures, "Modules:tiktok:RequestTimeoutSeconds", options.RequestTimeoutSeconds, 1, 3600);
        OptionValues.CheckRange(failures, "Modules:tiktok:UploadTimeoutSeconds", options.UploadTimeoutSeconds, 1, 3600);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
