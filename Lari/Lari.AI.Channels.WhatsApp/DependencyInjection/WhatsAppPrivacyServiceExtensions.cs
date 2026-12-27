using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.Privacy;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the privacy participant of the WhatsApp channel; <c>AddWhatsApp</c> calls it.</summary>
public static class WhatsAppPrivacyServiceExtensions
{
    /// <summary>Adds the participant that exports and erases the WhatsApp data of a user.</summary>
    public static IServiceCollection AddWhatsAppPrivacy(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDataSubjectParticipant, WhatsAppPrivacyParticipant>());
        return services;
    }
}
