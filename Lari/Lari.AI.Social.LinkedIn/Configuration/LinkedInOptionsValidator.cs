using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.LinkedIn.Configuration;

/// <summary>Range-checks the tuning keys of <see cref="LinkedInOptions"/>; a message names the key and never a credential.</summary>
internal sealed class LinkedInOptionsValidator : IValidateOptions<LinkedInOptions>
{
    public ValidateOptionsResult Validate(string? name, LinkedInOptions options)
    {
        var failures = new List<string>();
        OptionValues.CheckRange(failures, "Modules:linkedin:RequestTimeoutSeconds", options.RequestTimeoutSeconds, 1, 3600);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
