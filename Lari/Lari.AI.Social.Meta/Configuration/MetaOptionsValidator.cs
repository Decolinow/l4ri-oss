using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Meta.Configuration;

/// <summary>Range-checks the tuning keys of <see cref="MetaOptions"/>; a message names the key and never a credential.</summary>
internal sealed class MetaOptionsValidator : IValidateOptions<MetaOptions>
{
    public ValidateOptionsResult Validate(string? name, MetaOptions options)
    {
        var failures = new List<string>();
        OptionValues.CheckRange(failures, "Modules:meta:RequestTimeoutSeconds", options.RequestTimeoutSeconds, 1, 3600);
        OptionValues.CheckRange(failures, "Modules:meta:ReelUploadTimeoutSeconds", options.ReelUploadTimeoutSeconds, 1, 3600);
        OptionValues.CheckRange(failures, "Modules:meta:PhotoUploadTimeoutSeconds", options.PhotoUploadTimeoutSeconds, 1, 3600);
        OptionValues.CheckRange(failures, "Modules:meta:MaxPhotoUploadBytes", options.MaxPhotoUploadBytes, 1, 1024L * 1024 * 1024);
        OptionValues.CheckRange(failures, "Modules:meta:VideoUploadTimeoutSeconds", options.VideoUploadTimeoutSeconds, 1, 3600);
        OptionValues.CheckRange(failures, "Modules:meta:MaxVideoUploadBytes", options.MaxVideoUploadBytes, 1, 1024L * 1024 * 1024);
        if (!Enum.IsDefined(options.PhotoUploadMode))
        {
            failures.Add("Modules:meta:PhotoUploadMode must be Auto, Url or Binary.");
        }

        OptionValues.CheckRange(failures, "Modules:meta:ReelSessionLifetimeHours", options.ReelSessionLifetimeHours, 1, 168);
        OptionValues.CheckRange(failures, "Modules:meta:ReelPollAttempts", options.ReelPollAttempts, 1, 1000);
        OptionValues.CheckRange(failures, "Modules:meta:ReelPollIntervalSeconds", options.ReelPollIntervalSeconds, 0, 3600);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>Range-checks the tuning keys of <see cref="InstagramOptions"/>; a message names the key and never a credential.</summary>
internal sealed class InstagramOptionsValidator : IValidateOptions<InstagramOptions>
{
    public ValidateOptionsResult Validate(string? name, InstagramOptions options)
    {
        var failures = new List<string>();
        OptionValues.CheckRange(failures, "Modules:instagram:RequestTimeoutSeconds", options.RequestTimeoutSeconds, 1, 3600);
        OptionValues.CheckRange(failures, "Modules:instagram:ContainerPollAttempts", options.ContainerPollAttempts, 1, 1000);
        OptionValues.CheckRange(failures, "Modules:instagram:ContainerPollIntervalSeconds", options.ContainerPollIntervalSeconds, 0, 3600);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
