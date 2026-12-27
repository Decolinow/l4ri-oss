using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Providers.LocalGuard;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the local injection classifier.</summary>
public static class LocalInjectionClassifierServiceExtensions
{
    /// <summary>
    /// Adds the classifier of <c>Lari:Guardrails:LocalClassifier</c>. It is asked only when both configured files exist and a policy
    /// checks the text, unless <c>Lari:Guardrails:Classifier:Enabled</c> is false. It is a signal only.
    /// </summary>
    public static IServiceCollection AddLariLocalInjectionClassifier(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new LocalInjectionClassifierOptions();
        configuration.GetSection(LocalInjectionClassifierOptions.Section).Bind(options);
        services.TryAddSingleton<IInjectionClassifier>(provider =>
            new LocalInjectionClassifier(options, provider.GetService<ILogger<LocalInjectionClassifier>>()));
        return services;
    }
}
