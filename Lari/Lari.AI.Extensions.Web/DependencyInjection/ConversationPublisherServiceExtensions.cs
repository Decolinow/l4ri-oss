using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Conversations.Publishing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the conversation publisher that host modules use to put a job result into a chat.</summary>
public static class ConversationPublisherServiceExtensions
{
    /// <summary>
    /// Registers <see cref="IConversationMessagePublisher"/> and the <see cref="SessionProgressTracker"/> (in-process, shared through the registered <see cref="ISessionProgressStore"/> when there is one), unless the host already
    /// registered its own. The session and message stores come from the host; <see cref="ISessionEventSink"/> implementations (the SignalR relay
    /// that <c>AddLariRunHub</c> adds, or a host's own) deliver the events.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddLariConversationPublisher(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<SessionProgressTracker>(provider =>
            new SessionProgressTracker(
                provider.GetService<TimeProvider>(),
                provider.GetService<ISessionProgressStore>(),
                provider.GetService<ILogger<SessionProgressTracker>>()));
        services.TryAddSingleton<IConversationMessagePublisher, ConversationMessagePublisher>();
        return services;
    }
}
