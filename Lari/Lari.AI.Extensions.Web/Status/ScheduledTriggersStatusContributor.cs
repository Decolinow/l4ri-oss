using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// The last run of each scheduled trigger of the tenant, from the trigger run store. A host that registers no store has no
/// triggers, and the section is empty.
/// </summary>
public sealed class ScheduledTriggersStatusContributor(IServiceProvider services) : ISystemStatusContributor
{
    /// <summary>The key of this contributor's section in the status answer.</summary>
    public const string SectionKey = "scheduledTriggers";

    private const int MaxErrorLength = 200;

    /// <inheritdoc/>
    public string Key => SectionKey;

    /// <inheritdoc/>
    public StatusScope Scope => StatusScope.Tenant;

    /// <inheritdoc/>
    /// <remarks>Always <c>ok</c>; the data is a list of <see cref="SystemStatusScheduledTrigger"/>, ordered by name. Errors are redacted and cut.</remarks>
    public async ValueTask<StatusSection> CollectAsync(StatusContext context, CancellationToken cancellationToken)
    {
        var store = services.GetService<IScheduledTriggerRunStore>();
        var records = store is null ? [] : await store.ListAsync(cancellationToken);
        var triggers = records
            .Where(record => string.Equals(record.TenantId, context.TenantId, StringComparison.Ordinal))
            .OrderBy(record => record.TriggerName, StringComparer.Ordinal)
            .Select(record => new SystemStatusScheduledTrigger(
                record.TriggerName,
                record.LastStartedAt,
                record.LastDuration?.TotalSeconds,
                record.LastOutcome.ToString(),
                record.LastError is null ? null : SensitiveText.RedactAndCap(record.LastError, MaxErrorLength).Text))
            .ToArray();
        return new StatusSection(Key, StatusSeverity.Ok, null, triggers, []);
    }
}
