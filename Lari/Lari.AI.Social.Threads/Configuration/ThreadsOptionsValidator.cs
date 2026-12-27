using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Threads.Configuration;

/// <summary>Range-checks the tuning keys of <see cref="ThreadsOptions"/>; a message names the key and never a credential.</summary>
internal sealed class ThreadsOptionsValidator : IValidateOptions<ThreadsOptions>
{
    public ValidateOptionsResult Validate(string? name, ThreadsOptions options)
    {
        var failures = new List<string>();
        OptionValues.CheckRange(failures, "Modules:threads:RequestTimeoutSeconds", options.RequestTimeoutSeconds, 1, 3600);
        OptionValues.CheckRange(failures, "Modules:threads:ContainerPollAttempts", options.ContainerPollAttempts, 1, 100);
        OptionValues.CheckRange(failures, "Modules:threads:ContainerPollIntervalSeconds", options.ContainerPollIntervalSeconds, 0, 60);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
