using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// Pending approvals and open background actions of the tenant. The approvals figure is the exact count of the inbox filter (a run
/// whose call was decided and not yet resumed is not counted), so it equals the inbox total unless the inbox is cut by its own cap.
/// The stores are resolved when the section is collected, so a host that registers no background action store gets this section
/// as "unavailable" instead of losing the whole status answer.
/// </summary>
public sealed class ApprovalsStatusContributor(IServiceProvider services) : ISystemStatusContributor
{
    /// <summary>The key of this contributor's section (<c>approvals</c>) in the status answer.</summary>
    public const string SectionKey = "approvals";

    /// <inheritdoc/>
    public string Key => SectionKey;

    /// <inheritdoc/>
    /// <remarks>Tenant scope: the counts are those of the requesting tenant.</remarks>
    public StatusScope Scope => StatusScope.Tenant;

    /// <inheritdoc/>
    /// <remarks>Always <c>ok</c>; the data is a <see cref="SystemStatusApprovals"/>. A store the host has not registered makes the lookup throw, which the status service turns into an "unavailable" entry.</remarks>
    public async ValueTask<StatusSection> CollectAsync(StatusContext context, CancellationToken cancellationToken)
    {
        var runs = services.GetRequiredService<IRunStore>();
        var backgroundActions = services.GetRequiredService<IBackgroundActionStore>();
        var pending = await runs.CountPendingApprovalsAsync(context.TenantId, cancellationToken);
        var backgroundPending = await backgroundActions.CountByStatusAsync(
            context.TenantId, [BackgroundActionStatus.PendingApproval], cancellationToken);
        var backgroundApproved = await backgroundActions.CountByStatusAsync(
            context.TenantId, [BackgroundActionStatus.Approved], cancellationToken);
        var backgroundRunning = await backgroundActions.CountByStatusAsync(
            context.TenantId, [BackgroundActionStatus.Running], cancellationToken);
        return new StatusSection(
            Key, StatusSeverity.Ok, null,
            new SystemStatusApprovals(pending, backgroundPending, backgroundApproved, backgroundRunning), []);
    }
}
