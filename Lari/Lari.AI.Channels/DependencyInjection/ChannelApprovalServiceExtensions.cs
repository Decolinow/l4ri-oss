using Lari.AI.Channels.Application;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lari.AI.Channels.DependencyInjection;

/// <summary>Registration of approving by channel reply.</summary>
public static class ChannelApprovalServiceExtensions
{
    /// <summary>
    /// Adds proof of possession for sender links: authorizing, the confirmation code, leaving by message and ending unused links.
    /// The link store comes from the runtime; a host registers an <see cref="IChannelLinkNotifier"/> to send the notices.
    /// </summary>
    public static IServiceCollection AddLariChannelLinkVerification(this IServiceCollection services, Action<ChannelLinkOptions>? configure = null)
    {
        var options = new ChannelLinkOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<ChannelLinkVerificationService>();
        services.TryAddSingleton<IChannelLinkVerification>(provider => provider.GetRequiredService<ChannelLinkVerificationService>());
        services.AddHostedService<ChannelLinkInactivitySweeper>();
        return services;
    }

    /// <summary>
    /// Adds the coordinator, the reply handler and the observer of console decisions. It stays off until
    /// <see cref="ChannelApprovalOptions.Enabled"/>, a tenant and a tool are configured. The stores and the decision service come
    /// from the runtime.
    /// </summary>
    public static IServiceCollection AddLariChannelApprovals(this IServiceCollection services, Action<ChannelApprovalOptions>? configure = null)
    {
        var options = new ChannelApprovalOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<ChannelStepUpVerifier>();
        services.TryAddSingleton<IChannelStepUpAvailability>(provider => provider.GetRequiredService<ChannelStepUpVerifier>());
        services.TryAddSingleton<ChannelApprovalCoordinator>();
        services.TryAddSingleton<ChannelApprovalReplyHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IToolDecisionObserver, ChannelApprovalDecisionObserver>());
        services.AddLariChannelLinkVerification();
        return services;
    }
}
