using Microsoft.Extensions.Configuration;
using Lari.AI.Core.Observability.Ports;
using Lari.AI.Observability.Logging.Redaction;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Hosting;

/// <summary>
/// Redacts the prompt and response text that model-call spans carry when <c>Lari:Observability:CaptureContent</c> is true, with the
/// same rules as the log pipeline (<c>Lari:Observability:Redaction:*</c>): secrets, tokens, e-mail addresses and the other patterns
/// are masked before text reaches a span. Registered always; it is only used when content capture is on.
/// </summary>
public sealed class ApiModelCallContentScrubber(LogRedactor redactor) : IModelCallContentScrubber
{
    /// <inheritdoc />
    public string Scrub(string text) => redactor.Scrub(text);

    /// <summary>Registers the scrubber, built from <c>Lari:Observability:Redaction:*</c>.</summary>
    public static IServiceCollection AddLariApiModelCallContentScrubber(IServiceCollection services, IConfiguration configuration)
    {
        var redactor = new LogRedactor(RedactionOptions.FromConfiguration(configuration));
        services.AddSingleton<IModelCallContentScrubber>(new ApiModelCallContentScrubber(redactor));
        return services;
    }
}
