using Lari.AI.Core.Shared.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Email.Configuration;

/// <summary>Range-checks the tuning keys of <see cref="EmailOptions"/>; a message names the key and never a credential.</summary>
internal sealed class EmailOptionsValidator : IValidateOptions<EmailOptions>
{
    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        var failures = new List<string>();
        OptionValues.CheckRange(failures, "Modules:email:MaxMessageCharacters", options.MaxMessageCharacters, 1, 100_000);
        OptionValues.CheckRange(failures, "Modules:email:RequestTimeoutSeconds", options.RequestTimeoutSeconds, 1, 3600);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
