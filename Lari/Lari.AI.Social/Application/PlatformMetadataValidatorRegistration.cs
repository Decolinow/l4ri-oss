using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Social.Application;

/// <summary>Registration helpers of the per-network platform metadata validators. Every helper is safe to call twice.</summary>
public static class PlatformMetadataValidatorRegistration
{
    /// <summary>Adds the <see cref="PlatformMetadataValidatorRegistry"/> once.</summary>
    public static IServiceCollection AddPlatformMetadataValidation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<PlatformMetadataValidatorRegistry>();
        return services;
    }

    /// <summary>
    /// Adds <typeparamref name="TValidator"/> as one more <see cref="IPlatformMetadataValidator"/>. Calling this again
    /// for the same validator type is a no-op.
    /// </summary>
    /// <remarks>
    /// <c>TryAddEnumerable</c> cannot be used with a factory descriptor: it compares implementation types and refuses
    /// a factory registered for the service type itself as indistinguishable (the same rule as
    /// <see cref="ContentPublishingStatusAdapterRegistration.AddContentPublishingStatusAdapter{TAdapter}"/>).
    /// </remarks>
    public static IServiceCollection AddPlatformMetadataValidator<TValidator>(this IServiceCollection services)
        where TValidator : class, IPlatformMetadataValidator
    {
        ArgumentNullException.ThrowIfNull(services);

        if (services.Any(descriptor => descriptor.ServiceType == typeof(ValidatorRegistered<TValidator>)))
        {
            return services;
        }

        services.AddSingleton<ValidatorRegistered<TValidator>>();
        services.TryAddSingleton<TValidator>();
        services.AddSingleton<IPlatformMetadataValidator>(provider => provider.GetRequiredService<TValidator>());
        return services;
    }

    private sealed class ValidatorRegistered<TValidator>
    {
    }
}
