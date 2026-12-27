using System.Globalization;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>Writes the spend warning to the security audit trail, which the console shows.</summary>
public sealed class WhatsAppSpendAuditAlert(TimeProvider clock, ISecurityAuditStore? audit = null) : IWhatsAppSpendAlert
{
    /// <inheritdoc/>
    public async Task WarnAsync(string tenantId, WhatsAppSpendSnapshot spend, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spend);
        if (audit is null)
        {
            return;
        }

        await audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(), tenantId, null, "whatsapp-spend", SecurityAuditAction.WhatsAppSpendWarning,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Committed {spend.Committed} of {spend.Cap} {spend.Currency} this month."),
                clock.GetUtcNow()),
            cancellationToken);
    }
}
